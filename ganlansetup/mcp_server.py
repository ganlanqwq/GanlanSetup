"""MCP server for GanlanSetup (stdio). Tools mirror the CLI and return the same JSON as `--json`.

Run:  ganlan-setup-mcp        (or: python -m ganlansetup.mcp_server)
Needs the optional dependency:  pip install "ganlansetup[mcp]"
"""
from __future__ import annotations

import base64
import json
import os
from pathlib import Path
from typing import Any

from . import __version__

try:
    import anyio
    from mcp.types import ImageContent, TextContent
    try:
        from mcp.server.mcpserver import MCPServer                 # mcp 2.x
    except ImportError:
        from mcp.server.fastmcp import FastMCP as MCPServer        # mcp 1.x
except ImportError as e:   # pragma: no cover
    raise SystemExit('the MCP server needs the "mcp" package: pip install "ganlansetup[mcp]"') from e

_INSTRUCTIONS = dict(
        instructions=(
        'Build Windows installers from a setup.json. Typical flow: init_config (once) → edit setup.json → '
        'build_installer → test_installer (sandboxed install/upgrade/uninstall, changes nothing on the PC) → '
        'preview_ui to look at the installer window. Every tool returns {"ok": bool, ...}; on failure '
        '"error" has "type" (config | usage | damaged-installer | missing-prerequisite | error) and "message"; '
        'config errors list every problem in "error.details" as {path, message}. '
        'Relative paths are resolved against the server\'s working directory; prefer absolute paths.'
    ),
)
try:
    mcp = MCPServer('ganlan-setup', version=__version__, **_INSTRUCTIONS)   # mcp 2.x
except TypeError:
    mcp = MCPServer('ganlan-setup', **_INSTRUCTIONS)                         # mcp 1.x


def _call(fn, *args, **kwargs) -> dict:
    """Run a command function the way the CLI does, but collect the log instead of printing it."""
    from .cli import _classify
    lines: list[str] = []
    try:
        result = fn(*args, log=lines.append, **kwargs)
    except Exception as e:   # noqa: BLE001
        _code, kind = _classify(e)
        result = {'ok': False, 'error': {'type': kind, 'message': str(e)}}
        if getattr(e, 'errors', None):
            result['error']['details'] = e.errors
    if lines:
        result['log'] = lines[-60:]
    return result


def _path(p: str | None, default: str | None = None) -> str | None:
    if p is None:
        return default
    return str(Path(os.path.expandvars(os.path.expanduser(p))))


@mcp.tool()
async def init_config(directory: str, source: str | None = None, exe: str | None = None, name: str | None = None,
                      app_id: str | None = None, publisher: str = '', version: str | None = None,
                      force: bool = False) -> dict:
    """Write a starter setup.json into `directory`.

    source: folder with the built app, relative to directory (default "app").
    exe: main exe relative to source (default: the only .exe there). version default: read from the exe, else 1.0.0.
    Refuses to overwrite an existing setup.json unless force=True.
    """
    from argparse import Namespace

    from .cli import cmd_init
    a = Namespace(dir=_path(directory), source=source, exe=exe, name=name, app_id=app_id, publisher=publisher,
                  app_version=version, force=force)
    return _call(lambda log: cmd_init(a, log))


@mcp.tool()
async def build_installer(config_path: str, out: str | None = None, version: str | None = None,
                          rebuild_stub: bool = False) -> dict:
    """Build the installer exe described by setup.json (`config_path` = the file or its folder).

    out: output path (default: "output" in setup.json). version: override app.version.
    rebuild_stub: compile the C# stub from source first (needs the .NET SDK).
    Returns output path, size, sha256, file count, compression ratio and timing.
    """
    from . import build
    return await anyio.to_thread.run_sync(lambda: _call(
        build.build, _path(config_path), out=_path(out), version=version, rebuild_stub=rebuild_stub))


@mcp.tool()
async def verify_installer(installer_path: str, deep: bool = False) -> dict:
    """Check an installer (or Uninstall.exe): trailer, APP section hash, payload header hash, every block hash.

    deep=True also decompresses every block. Returns the embedded app info, file count and sizes.
    """
    from . import build

    def run(log):
        return build.verify(_path(installer_path), deep=deep)
    return await anyio.to_thread.run_sync(lambda: _call(run))


@mcp.tool()
async def test_installer(config_path: str | None = None, installer_path: str | None = None,
                         skip: list[str] | None = None, keep: bool = False, timeout: int = 300) -> dict:
    """Run the real installer silently in a sandbox and report each check.

    Give config_path (builds a fresh installer) or installer_path (tests that exe).
    Checks: verify, install, upgrade (stale files removed, userData kept, running app closed),
    locked (file-in-use handling), corrupt (damaged installer exits 2 and touches nothing),
    uninstall (keeps userData), uninstall-remove-data. Registry, shortcuts and the install folder all
    live in a temp sandbox; nothing on the PC changes. skip: names of checks to skip. keep: keep the sandbox.
    """
    from . import sandbox
    if not config_path and not installer_path:
        return {'ok': False, 'error': {'type': 'usage', 'message': 'give config_path or installer_path'}}
    return await anyio.to_thread.run_sync(lambda: _call(
        sandbox.run, _path(config_path), installer=_path(installer_path), keep=keep,
        skip=set(skip or []), timeout=timeout))


@mcp.tool()
async def preview_ui(config_path: str, out_dir: str | None = None, steps: list[str] | None = None,
                     lang: str | None = None, theme: str | None = None, preset: str | None = None,
                     return_images: bool = True) -> list[Any]:
    """Screenshot the installer UI (headless Edge, demo mode: no window opens, nothing is installed).

    steps: any of welcome, license, location, install, finish, error, confirm, uninstall, uninstalled
    (default: welcome, location, install, finish). lang: e.g. "en", "zh-CN". theme: "light" | "dark".
    preset: green | blue | violet | rose | amber | slate. Returns the JSON result and, unless
    return_images=False, the PNGs as images so you can look at them.
    """
    from . import preview
    cfg = _path(config_path)
    out = _path(out_dir) or str(Path(cfg if Path(cfg).is_dir() else Path(cfg).parent) / 'preview')
    result = await anyio.to_thread.run_sync(lambda: _call(
        preview.screenshots, cfg, Path(out), steps=steps or ['welcome', 'location', 'install', 'finish'],
        lang=lang, theme=theme, preset=preset))
    content: list[Any] = [TextContent.model_validate({'type': 'text', 'text': json.dumps(result, ensure_ascii=False, indent=1)})]
    if return_images and result.get('ok'):
        for shot in result['screenshots']:
            data = base64.b64encode(Path(shot['path']).read_bytes()).decode('ascii')
            content.append(ImageContent.model_validate({'type': 'image', 'data': data, 'mimeType': 'image/png'}))
    return content


@mcp.tool()
async def config_schema() -> dict:
    """The JSON Schema of setup.json (every option, its default and meaning)."""
    from .cli import SCHEMA_PATH
    return json.loads(SCHEMA_PATH.read_text(encoding='utf-8'))


def main():
    mcp.run()


if __name__ == '__main__':
    main()

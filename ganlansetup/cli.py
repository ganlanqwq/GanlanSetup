"""Command line: ganlan-setup <init|build|verify|test|preview|schema|stub> [--json]

Non-interactive. Progress goes to stderr; with --json, stdout is exactly one JSON object.
Exit codes: 0 ok · 1 the operation failed (build error, damaged installer, a test check failed)
            2 bad usage or bad setup.json · 3 a prerequisite is missing (Windows, .NET SDK, Edge)
"""
from __future__ import annotations

import argparse
import json
import re
import sys
import traceback
from pathlib import Path

from . import __version__

EXIT_OK, EXIT_FAILED, EXIT_USAGE, EXIT_MISSING = 0, 1, 2, 3
SCHEMA_PATH = Path(__file__).resolve().parent / 'schema' / 'setup.schema.json'


class UsageError(Exception):
    pass


class MissingPrerequisite(Exception):
    pass


class _Parser(argparse.ArgumentParser):
    def error(self, message):
        raise UsageError(f'{self.prog}: {message}')


def _common(p: argparse.ArgumentParser):
    p.add_argument('--json', action='store_true', help='print one JSON object on stdout (logs stay on stderr)')
    p.add_argument('--quiet', '-q', action='store_true', help='no progress output on stderr')


def make_parser() -> argparse.ArgumentParser:
    parser = _Parser(prog='ganlan-setup', description='Build modern Windows installers from one setup.json.')
    parser.add_argument('--version', action='version', version=f'ganlan-setup {__version__}')
    _common(parser)
    sub = parser.add_subparsers(dest='command', metavar='<command>', parser_class=_Parser)

    p = sub.add_parser('init', help='write a setup.json template')
    _common(p)
    p.add_argument('dir', nargs='?', default='.', help='folder to write setup.json into (default: current folder)')
    p.add_argument('--source', help='folder with the built app (default: ./app)')
    p.add_argument('--exe', help='main exe, relative to --source (default: the only .exe found there)')
    p.add_argument('--name', help='display name (default: from the exe name)')
    p.add_argument('--id', dest='app_id', help='registry id (default: from the name)')
    p.add_argument('--publisher', default='')
    p.add_argument('--app-version', dest='app_version', help='version string (default: from the exe, else 1.0.0)')
    p.add_argument('--force', action='store_true', help='overwrite an existing setup.json')

    p = sub.add_parser('build', help='build the installer')
    _common(p)
    p.add_argument('config', nargs='?', default='setup.json', help='setup.json or the folder holding it')
    p.add_argument('--out', help='output .exe (default: "output" in setup.json)')
    p.add_argument('--app-version', dest='app_version', help='override app.version')
    p.add_argument('--stub', help='use this stub exe instead of the bundled one')
    p.add_argument('--rebuild-stub', action='store_true', help='compile the stub from source first (needs the .NET SDK)')
    p.add_argument('--block-size', type=int, default=64, metavar='MB', help='compression block size in MiB (default 64)')

    p = sub.add_parser('verify', help='check an installer (all checksums; --deep also decompresses)')
    _common(p)
    p.add_argument('installer')
    p.add_argument('--deep', action='store_true', help='decompress every block too')
    p.add_argument('--extract-to', metavar='DIR', help='with --deep: write the files here')

    p = sub.add_parser('test', help='install, upgrade and uninstall silently in a sandbox and report')
    _common(p)
    p.add_argument('config', nargs='?', default='setup.json')
    p.add_argument('--installer', help='test this exe instead of building one')
    p.add_argument('--keep', action='store_true', help='keep the sandbox folder for inspection')
    p.add_argument('--skip', default='', help='comma-separated checks to skip (see AGENTS.md)')
    p.add_argument('--timeout', type=int, default=300, help='seconds per installer run (default 300)')

    p = sub.add_parser('preview', help='render UI screenshots in headless Edge (no window, nothing installed)')
    _common(p)
    p.add_argument('config', nargs='?', default='setup.json')
    p.add_argument('--out', default='preview', help='folder for the PNGs (default ./preview)')
    p.add_argument('--steps', default='welcome,license,location,install,finish,confirm',
                   help='comma-separated: welcome,license,location,install,finish,confirm,error')
    p.add_argument('--lang', help='UI language (default: ui.defaultLanguage)')
    p.add_argument('--theme', choices=['light', 'dark'], help='override ui.theme.mode')
    p.add_argument('--preset', help='override ui.theme.preset')
    p.add_argument('--scale', type=float, default=1.0, help='device scale factor (2 = sharper images)')
    p.add_argument('--serve', action='store_true', help='just serve the UI on localhost and print the URL (Ctrl+C to stop)')
    p.add_argument('--real', action='store_true',
                   help='let the real stub render its welcome and uninstall pages off-screen (no window is shown)')
    p.add_argument('--installer', help='with --real: use this exe instead of building one')
    p.add_argument('--port', type=int, default=0)

    p = sub.add_parser('schema', help='print the JSON Schema of setup.json')
    _common(p)

    p = sub.add_parser('stub', help='show the stub in use, or compile it from source')
    _common(p)
    p.add_argument('--rebuild', action='store_true', help='compile with dotnet')
    p.add_argument('--out', help='copy the compiled stub here')
    return parser


# ---------------------------------------------------------------- commands

def cmd_init(a, log) -> dict:
    from . import config as cfg
    folder = Path(a.dir).resolve()
    folder.mkdir(parents=True, exist_ok=True)
    target = folder / 'setup.json'
    if target.exists() and not a.force:
        raise UsageError(f'{target} already exists (use --force to overwrite)')
    source_rel = a.source or 'app'
    source = (folder / source_rel) if not Path(source_rel).is_absolute() else Path(source_rel)
    exe = a.exe
    notes = []
    if not exe and source.is_dir():
        exes = sorted(p.name for p in source.glob('*.exe'))
        if len(exes) == 1:
            exe = exes[0]
        elif exes:
            notes.append(f'several .exe files in {source_rel}: {", ".join(exes)}; set app.exe')
            exe = exes[0]
    exe = exe or 'MyApp.exe'
    stem = Path(exe).stem
    name = a.name or re.sub(r'(?<=[a-z0-9])(?=[A-Z])', ' ', stem).replace('_', ' ').replace('-', ' ').strip() or 'My App'
    version = a.app_version
    if not version and (source / exe).is_file():
        version = cfg.exe_version(source / exe)
        if version:
            version = {'fromExe': True}
    data = cfg.template(name=name, exe=exe, source=Path(source_rel).as_posix(), app_id=a.app_id,
                        publisher=a.publisher, version=version or '1.0.0')
    target.write_text(json.dumps(data, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    if not source.is_dir():
        notes.append(f'source folder {source_rel} does not exist yet: put your built app there or edit "source"')
    log(f'wrote {target}')
    for n in notes:
        log('note: ' + n)
    return {'ok': True, 'path': str(target), 'config': data, 'notes': notes,
            'next': [f'ganlan-setup build "{target}"', f'ganlan-setup test "{target}"']}


def cmd_build(a, log) -> dict:
    from . import build
    if a.block_size < 1 or a.block_size > 512:
        raise UsageError('--block-size must be 1..512 MiB')
    return build.build(a.config, out=a.out, version=a.app_version, stub=a.stub, rebuild_stub=a.rebuild_stub,
                       block_size=a.block_size * 1024 * 1024, log=log)


def cmd_verify(a, log) -> dict:
    from . import build
    if not Path(a.installer).is_file():
        raise UsageError(f'file not found: {a.installer}')
    result = build.verify(a.installer, deep=a.deep or bool(a.extract_to), extract_to=a.extract_to)
    log(('OK: ' if result['ok'] else 'FAILED: ') + f"{result['app']['name']} {result['app'].get('version') or ''} ({result['kind']})")
    return result


def cmd_test(a, log) -> dict:
    from . import sandbox
    skip = {s.strip() for s in a.skip.split(',') if s.strip()}
    return sandbox.run(a.config if not a.installer else None, installer=a.installer, keep=a.keep, skip=skip,
                       timeout=a.timeout, log=log)


def cmd_preview(a, log) -> dict:
    from . import preview
    steps = [s.strip() for s in a.steps.split(',') if s.strip()]
    if a.real:
        from . import sandbox
        return sandbox.real_screenshots(a.config if not a.installer else None, Path(a.out), installer=a.installer,
                                        lang=a.lang, log=log)
    if a.serve:
        preview.serve(a.config, port=a.port, log=log)
        return {'ok': True}
    return preview.screenshots(a.config, Path(a.out), steps=steps, lang=a.lang, theme=a.theme, preset=a.preset,
                               scale=a.scale, log=log)


def cmd_schema(a, log) -> dict:
    return {'ok': True, 'schema': json.loads(SCHEMA_PATH.read_text(encoding='utf-8'))}


def cmd_stub(a, log) -> dict:
    from . import stub
    path = stub.compile_stub(out=a.out, log=log) if a.rebuild else stub.find_stub(log=log)
    return {'ok': True, 'stub': str(path), 'size': path.stat().st_size, 'prebuilt': path == stub.PREBUILT,
            'source_hash': stub.source_hash()}


COMMANDS = {'init': cmd_init, 'build': cmd_build, 'verify': cmd_verify, 'test': cmd_test,
            'preview': cmd_preview, 'schema': cmd_schema, 'stub': cmd_stub}


def _classify(e: BaseException) -> tuple[int, str]:
    from .config import ConfigError
    from .pack import PackageError
    from .stub import StubError
    if isinstance(e, (UsageError, ConfigError)):
        return EXIT_USAGE, 'usage' if isinstance(e, UsageError) else 'config'
    if isinstance(e, (MissingPrerequisite, StubError)) and 'dotnet' in str(e) and 'needed' in str(e):
        return EXIT_MISSING, 'missing-prerequisite'
    if isinstance(e, MissingPrerequisite):
        return EXIT_MISSING, 'missing-prerequisite'
    if isinstance(e, PackageError):
        return EXIT_FAILED, 'damaged-installer'
    if isinstance(e, StubError):
        return EXIT_FAILED, 'stub'
    return EXIT_FAILED, 'error'


def main(argv=None) -> int:
    argv = list(sys.argv[1:] if argv is None else argv)
    want_json = '--json' in argv
    quiet = '--quiet' in argv or '-q' in argv
    try:
        sys.stderr.reconfigure(encoding='utf-8', errors='replace')
        sys.stdout.reconfigure(encoding='utf-8', errors='replace')
    except (AttributeError, ValueError):
        pass

    def log(message: str):
        if not quiet:
            print(message, file=sys.stderr, flush=True)

    command = None
    try:
        parser = make_parser()
        a = parser.parse_args(argv)
        command = a.command
        if not command:
            parser.print_help(sys.stderr)
            raise UsageError('no command given')
        if sys.platform != 'win32' and command in ('build', 'test', 'preview'):
            raise MissingPrerequisite(f'"{command}" needs Windows')
        result = COMMANDS[command](a, log)
        code = EXIT_OK if result.get('ok') else EXIT_FAILED
    except SystemExit as e:   # --version / --help
        return int(e.code or 0)
    except KeyboardInterrupt:
        return 130
    except BaseException as e:   # noqa: BLE001 - every failure becomes a structured result
        code, kind = _classify(e)
        result = {'ok': False, 'error': {'type': kind, 'message': str(e)}}
        errors = getattr(e, 'errors', None)
        if errors:
            result['error']['details'] = errors
        if kind == 'error':
            result['error']['traceback'] = traceback.format_exc(limit=6)
        if not want_json:
            print(f'error: {e}', file=sys.stderr)
            for d in errors or []:
                print(f"  {d['path'] or '(root)'}: {d['message']}", file=sys.stderr)
    if want_json:
        result = {'command': command, **result, 'exit_code': code}
        print(json.dumps(result, ensure_ascii=False, indent=2))
    elif command == 'schema' and result.get('ok'):
        print(json.dumps(result['schema'], ensure_ascii=False, indent=2))
    elif 'error' not in result or command == 'test':
        # short human summary on stdout (the result itself)
        if command == 'test':
            for c in result.get('checks', []):
                print(f"{'PASS' if c['ok'] else 'FAIL'}  {c['name']}: {c.get('detail', '')}")
            print('all checks passed' if result.get('ok') else 'some checks FAILED')
        elif command == 'build':
            print(result['output'])
        elif command == 'preview':
            for shot in result.get('screenshots', []):
                print(shot['path'])
        elif command in ('init', 'stub'):
            print(result.get('path') or result.get('stub'))
        elif command == 'verify':
            print('OK' if result['ok'] else f"FAILED: {result.get('error')}")
    return code


if __name__ == '__main__':
    sys.exit(main())

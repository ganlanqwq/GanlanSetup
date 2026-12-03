# AGENTS.md — using GanlanSetup from a coding agent

GanlanSetup turns a folder (your built app) plus one `setup.json` into a single Windows installer exe.
Everything is non-interactive, every command can print one JSON object, and exit codes mean something.
This file is for agents (Claude Code, Cursor, Codex, …) and for humans who script it.

## Install

```
pip install "ganlansetup[mcp] @ git+https://github.com/ganlanqwq/GanlanSetup"
```

Needs Windows 10 1709+ and Python 3.10+. Building needs nothing else (the stub is prebuilt; LZMS comes with
Windows). `preview` needs Microsoft Edge or Chrome. `--rebuild-stub` needs the .NET SDK.

## The loop

```
ganlan-setup init <project-dir> --source <built-app-dir> --json   # once: writes setup.json
ganlan-setup build <setup.json> --json                            # → installer exe
ganlan-setup test <setup.json> --json                             # sandboxed install / upgrade / uninstall
ganlan-setup preview <setup.json> --out preview --json            # PNG screenshots of every page (demo mode)
ganlan-setup preview <setup.json> --real --json                   # the real stub's pages, rendered off-screen
ganlan-setup verify <installer.exe> --json                        # checksums (add --deep to decompress)
```

- `--json`: stdout is exactly one JSON object; progress goes to stderr (`--quiet` silences it).
- Every result has `ok` (bool) and `exit_code`. Failures have `error.type` and `error.message`;
  config errors list **every** problem in `error.details` as `{path, message}` (e.g. `{"path": "app.exe",
  "message": "MyApp.exe is not in the source folder"}`), so fix them all in one edit.
- `ganlan-setup schema` prints the JSON Schema of setup.json with every option, default and description.

### Exit codes of `ganlan-setup`

| code | meaning |
|---|---|
| 0 | ok |
| 1 | the operation failed: build error, damaged installer, or at least one `test` check failed |
| 2 | bad usage or invalid setup.json (`error.details` says what to fix) |
| 3 | a prerequisite is missing (not Windows, no Edge for `preview`, no .NET SDK for `--rebuild-stub`) |

## setup.json in 20 lines

```jsonc
{
  "app": {
    "id": "MyApp",                         // registry key; never change it after release
    "name": "My App",                      // or {"en": "My App", "zh-CN": "我的应用"}
    "version": {"fromExe": true},          // or "1.2.3" or {"file": "src/version.py", "regex": "..."}
    "publisher": "Me",
    "exe": "MyApp.exe"                     // relative to source
  },
  "source": "dist/MyApp",                  // the folder that gets installed
  "install": { "scope": "user" },          // "machine" = Program Files + admin prompt
  "userData": ["settings.json", "plugins"],// survive upgrades and (by default) uninstall
  "close": { "quitUrl": "" },              // optional graceful quit before replacing files
  "ui": {
    "icon": "assets/icon.png",             // UI icon (and exe icon if .png/.ico)
    "animation": "assets/installing.gif",  // gif/apng/webp/svg/png or mp4/webm
    "license": "LICENSE.txt",              // adds the license page
    "theme": { "mode": "light", "preset": "green", "colors": {"accent": "#0F766E"} }
  }
}
```

Relative paths are relative to setup.json. `--app-version` and `--out` on `build` override the file.

## What `test` checks

`ganlan-setup test` builds the installer (or takes `--installer x.exe`) and runs the **real** exe with `/S`
in a sandbox (`GANLANSETUP_SANDBOX`): registry keys, shortcuts and the install folder all live in a temp
folder, nothing is elevated, no quit URL / quit command / hook is run, the app is never launched.
Nothing on the machine changes; the sandbox is deleted afterwards (`--keep` keeps it).

| check | passes when |
|---|---|
| `verify` | every checksum is right and the payload decompresses (Python twin of the stub's reader) |
| `install` | exit 0; every file byte-identical; Uninstall.exe, manifest, registry values, shortcuts, `createFolders` present |
| `window` | the real stub renders the installer's welcome page and the uninstaller's confirm page **off-screen** (no window is shown, focus is never taken) and saves them as PNG (`images` in the result; kept with `--keep`). Skipped when the WebView2 Runtime is missing |
| `upgrade` | a file from the old manifest is deleted, planted `userData` is untouched, a program running from the install folder is closed |
| `locked` | a file held open without write sharing is still replaced (rename trick); a file that cannot even be renamed makes the installer exit 1 and name the holding process |
| `corrupt` | a damaged payload block and a damaged APP section both exit 2 and change no file anywhere |
| `uninstall` | exit 0; program files, registry and shortcuts gone; `userData` kept |
| `uninstall-remove-data` | `--remove-data` removes the whole folder |

Skip checks with `--skip locked,corrupt,window`. The result lists each check as `{name, ok, detail, seconds}`.

## The installer exe itself

```
MyApp-Setup.exe [/S] [/D=<dir>] [--no-desktop] [--no-startmenu] [--lang zh-CN] [--log <file>]
Uninstall.exe   [/S] [--remove-data] [--log <file>]
```

`/D=` must be last (it may contain spaces). Exit codes: 0 ok · 1 failed · 2 damaged installer (nothing
touched) · 3 cancelled / UAC denied · 4 nothing to uninstall · 5 bad arguments or folder · 6 not a built installer.
Silent `Uninstall.exe /S` waits for the real uninstall and returns its code; `Uninstall.exe` itself and the
empty folder disappear up to ~3 s later.

**Do not run a built installer outside the sandbox on a developer's machine** unless asked: it closes running
copies of the app and writes to the real install folder. Use `ganlan-setup test`, or set
`GANLANSETUP_SANDBOX=<empty temp folder>` yourself.

In Git Bash, `export MSYS_NO_PATHCONV=1` first, or `/S` and `/D=` are rewritten into paths and the installer
opens its window instead of running silently.

## MCP server

`ganlan-setup-mcp` (stdio) exposes the same operations as tools: `init_config`, `build_installer`,
`verify_installer`, `test_installer`, `preview_ui` (returns the screenshots as images), `config_schema`.
They return the same JSON as `--json`, plus the last log lines under `log`.

```
claude mcp add ganlan-setup -- ganlan-setup-mcp
```

Cursor (`.cursor/mcp.json`) and other clients:

```json
{ "mcpServers": { "ganlan-setup": { "command": "ganlan-setup-mcp" } } }
```

## Working on GanlanSetup itself

| path | what |
|---|---|
| `ganlansetup/cli.py` | command line (`--json`, exit codes) |
| `ganlansetup/config.py` | setup.json → normalized runtime config (all defaults live here) |
| `ganlansetup/pack.py` | file format: write / read / verify / extract (docs/format.md) |
| `ganlansetup/build.py` | build + verify; merges strings, UI files and images |
| `ganlansetup/resources.py` | exe icon + version info (UpdateResource) |
| `ganlansetup/sandbox.py` | `test` |
| `ganlansetup/preview.py` | `preview` (demo mode + headless Edge) |
| `ganlansetup/mcp_server.py` | MCP tools |
| `ganlansetup/stub/src/*.cs` | the C# stub (.NET Framework 4.7.1, WPF + WebView2) |
| `ganlansetup/ui/` | the web UI; `ganlansetup/i18n/` its strings |
| `docs/format.md` | binary format, runtime config, UI ⇄ stub messages, sandbox |

- Tests: `python -m pytest` (fast, no installer is run) and `ganlan-setup test examples/hello-app --json` (end to end).
- After changing C#: `ganlan-setup stub --rebuild --out ganlansetup/stub/GanlanSetupStub.exe` (needs the .NET SDK and
  the .NET Framework 4.7.1 targeting pack; without the pack add `-p:AutomaticallyUseReferenceAssemblyPackages=true`
  to the dotnet command in `ganlansetup/stub.py`).
- UI work: `ganlan-setup preview examples/hello-app --serve` serves the page in demo mode
  (`?step=install&lang=zh-CN&preset=blue&theme=dark&mode=uninstall&fail=1&freeze=1`).

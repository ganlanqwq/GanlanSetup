# GanlanSetup

**Modern Windows installers from one `setup.json`.**
A web UI in a frameless WebView2 window, an LZMS-compressed payload with SHA-256 per block,
upgrades that clean up after themselves, and a CLI + MCP server built for coding agents.

![GanlanSetup installer pages](docs/screenshots/overview.png)

```
pip install "ganlansetup[mcp] @ git+https://github.com/ganlanqwq/GanlanSetup"
ganlan-setup init my-project --source dist/MyApp     # writes setup.json
ganlan-setup build my-project/setup.json             # → dist/MyApp-Setup-1.0.0.exe
ganlan-setup test  my-project/setup.json             # real install / upgrade / uninstall in a sandbox
```

GanlanSetup grew out of the installer of [Ganlan Translate](https://github.com/ganlanqwq/GanlanTranslate),
which replaced NSIS with it, and was then made generic.

## Why

- **A UI you can actually design.** The wizard is plain HTML/CSS/JS rendered by WebView2 in a frameless, rounded
  window. Change colors with one line (6 presets, light / dark / follow Windows, or any CSS color), drop in your
  icon, a welcome picture and an install animation (GIF, APNG, WebP, SVG, MP4/WebM), or replace the whole page.
- **One declarative file instead of a script.** Name, version (literal, from the exe, or regex from a source file),
  install scope, shortcuts, user data, how to close the running app, hooks, texts, theme — all in `setup.json`,
  checked against a JSON Schema, every error reported at once with its path.
- **Damaged downloads never touch the install.** The payload is cut into blocks, each compressed with Windows'
  built-in LZMS and hashed with SHA-256. Every hash is checked *before* the install folder is touched; a damaged
  installer exits with code 2 and changes nothing.
- **Upgrades that clean up.** Each install writes a manifest. The next version deletes files the old one had and
  the new one doesn't, never touches user data, and never overwrites a user's copy of a default settings file.
- **Files in use are handled, not just reported.** A file that can't be written (a DLL loaded by some other
  program, an exe still running) is swapped by renaming the old one out of the way; identical files are left alone;
  only if even renaming fails does setup stop — and then it says *which program* holds the file (Restart Manager).
- **Running copies are closed properly.** Optionally ask the app to quit (HTTP endpoint or a command) so it can
  save, wait, then close whatever still runs **from the install folder** — never by process name, so a second copy
  elsewhere is left alone.
- **Uninstall that keeps what matters.** Removes exactly the installed files plus declared generated files,
  keeps user data unless the user ticks "also delete my data", and removes the folder only when it's empty.
- **Testable.** `ganlan-setup test` runs the *real* installer silently in a sandbox — registry, shortcuts and install
  folder redirected to a temp folder, no admin prompt — and checks install, upgrade, locked files, damaged installers
  and both uninstall modes, and even renders the real installer window off-screen to a PNG. Nothing on the machine
  changes and no window ever appears, so it runs fine in CI or while someone is using the PC.
- **Built for agents.** Non-interactive CLI, `--json` everywhere, meaningful exit codes, an MCP server whose tools
  map 1:1 to the commands, and [AGENTS.md](AGENTS.md). An agent can build, test and *look at* (screenshots) an
  installer without a human clicking through it.
- **Small and dependency-free to build.** Pure-Python packer (no third-party packages), prebuilt stub; one command.

## Compared with NSIS

GanlanSetup deliberately keeps NSIS's command-line conventions (`/S`, `/D=dir` as the last argument), so build
scripts and deployment tools that drive NSIS installers keep working.

| | NSIS | GanlanSetup |
|---|---|---|
| Describe the installer | `.nsi` script language (sections, macros, plugins) | declarative `setup.json` + optional hooks |
| UI | Win32 dialogs (MUI2); modern looks need skins / plugins | HTML/CSS in WebView2; presets, dark mode, images, video, or your own page |
| Compression | zlib / bzip2 / LZMA, optionally solid | LZMS (Windows built-in), independent blocks decompressed in parallel |
| Integrity | CRC32 of the data at startup | SHA-256 per block + per header, all checked before the install folder is touched; `ganlan-setup verify` in CI |
| Files in use | Retry/Ignore dialog; `/REBOOTOK` and macros if you script them | automatic rename-and-replace, skips identical files, names the program holding a file |
| Removing files from the old version on upgrade | write `Delete` lines yourself (or a third-party log macro) | automatic, from the install manifest |
| Uninstaller | you write the uninstall section (often `RMDir /r $INSTDIR`) | generated; manifest-based; keeps declared user data by default |
| Closing the running app | `FindWindow` / plugins in script | graceful quit URL or command, then by exe location |
| Silent install / folder | `/S`, `/D=` | `/S`, `/D=` (same), plus `--log`, `--no-desktop`, `--no-startmenu` |
| Testing | none built in | `ganlan-setup test`: sandboxed install, upgrade, locked file, damaged package, uninstall |
| Machine-readable output | — | `--json`, documented exit codes, MCP server |
| Languages | 60+ language files | 4 built in (English, 简体中文, 日本語, 한국어), any string overridable, more can be added |
| Overhead in the installer | ~50 KB | ~1 MB stub (WebView2 SDK DLLs embedded) |
| Runs on | practically any Windows version, no runtime needed | Windows 10 1709+ / 11 (see requirements) |
| Builds on | Windows, Linux, macOS | Windows |

**In practice** (Ganlan Translate 1.1.4: 3,425 files, 800 MiB of PyInstaller output): `ganlan-setup build` makes a
226 MiB installer (27.6 %) in 74 s; a silent install — verify every block, extract, register, shortcuts — takes
5.5 s, of which extraction is 2.2 s. When the same app still shipped with NSIS (v1.1.0), its installer was 239 MB
against 220 MB in this format.

**Inno Setup** is the other classic: Pascal scripting, an uninstall log, Restart Manager support and a polished
wizard — a good choice if you want a scriptable classic installer. **WiX** builds real MSI packages (transactions,
repair, patches, Group Policy / Intune deployment); choose it when your users' IT departments require MSI.
GanlanSetup aims at the space between: apps distributed to end users as one exe, with an installer that looks like
your app and that an agent can build and test unattended.

## Limitations (honestly)

- **Requirements on the user's PC:** .NET Framework 4.7.1 (built into Windows 10 1709 and later) and the
  Microsoft Edge WebView2 Runtime (built into Windows 11; present on most Windows 10 PCs through Edge). Without
  WebView2 the installer offers to open Microsoft's download page or to install silently with defaults.
- **Windows only**, both for building (LZMS comes from `cabinet.dll`) and running. No ARM64-specific stub yet
  (x64; runs on ARM64 under emulation, untested).
- **Not MSI.** No repair, patching, transactions or GPO deployment.
- **Code signing:** sign the finished exe with `signtool`; the format already skips the certificate table when
  reading, but signing with a real certificate has not been tested yet.
- Fewer languages than NSIS, no plugin ecosystem; anything app-specific goes into a hook (`afterInstall`,
  `beforeUninstall`).
- The stub adds ~1 MB, which matters for tiny apps.
- Young project: per-user and per-machine installs, upgrades and uninstalls are tested in the sandbox; elevation
  (UAC) prompts and installing over a real NSIS install have been tested less.

## setup.json

A complete reference is the JSON Schema: `ganlan-setup schema` (or
[`ganlansetup/schema/setup.schema.json`](ganlansetup/schema/setup.schema.json)). A typical file:

```json
{
  "$schema": "https://raw.githubusercontent.com/ganlanqwq/GanlanSetup/main/ganlansetup/schema/setup.schema.json",
  "app": {
    "id": "HelloApp",
    "name": { "en": "Hello App", "zh-CN": "你好应用" },
    "version": { "fromExe": true },
    "publisher": "Example Inc.",
    "exe": "HelloApp.exe"
  },
  "source": "app",
  "install": { "scope": "user", "createFolders": ["plugins"] },
  "userData": ["settings.json", "plugins"],
  "close": { "quitUrl": "http://127.0.0.1:5001/api/quit", "waitSeconds": 10 },
  "ui": {
    "icon": "assets/icon.png",
    "animation": "assets/install.svg",
    "license": "LICENSE.txt",
    "theme": { "mode": "auto", "preset": "blue" }
  }
}
```

| key | what it does |
|---|---|
| `app.id` | registry key name (`Software\<id>`, `…\Uninstall\<id>`); keep it stable across versions |
| `app.version` | `"1.2.3"`, `{"fromExe": true}`, or `{"file": "...", "regex": "..."}` |
| `install.scope` | `user` (no admin, `%LOCALAPPDATA%\Programs`) or `machine` (Program Files, UAC) |
| `install.registryView` | `"32"` to take over an install made by a 32-bit NSIS installer |
| `shortcuts.*` | desktop / Start menu, default on/off, whether the user may choose, folder, name |
| `userData` | kept on upgrade and uninstall (optional labels shown on the uninstall page) |
| `generated` | runtime files that are *not* user data, removed on uninstall |
| `close` | `quitUrl` / `quitCommand`, `waitSeconds`, `kill` |
| `hooks` | `afterInstall`, `beforeUninstall`: run a program, optionally required to succeed |
| `ui.theme` | `mode` light/dark/auto · `preset` green/blue/violet/rose/amber/slate · `colors` (CSS variables) |
| `ui.icon` / `exeIcon` / `hero` / `animation` / `uninstallAnimation` | your images |
| `ui.text` | override any string per language |
| `ui.custom` / `ui.css` | your own page files / extra CSS |

### Themes

![Theme presets](docs/screenshots/themes.png)

<sub>green · blue · violet · rose · amber · slate — and two of them in dark mode.</sub>

```json
"theme": "blue"
"theme": { "mode": "dark", "preset": "violet" }
"theme": { "mode": "auto", "colors": { "accent": "#0F766E" } }
```

Only `accent` is needed for a custom color; hover, soft backgrounds and focus rings are derived from it.

## The installer on the user's PC

```
MyApp-Setup.exe [/S] [/D=<dir>] [--no-desktop] [--no-startmenu] [--lang zh-CN] [--log <file>]
Uninstall.exe   [/S] [--remove-data] [--log <file>]
```

| exit code | meaning |
|---|---|
| 0 | success |
| 1 | failed (see the log) |
| 2 | damaged installer — nothing was touched |
| 3 | cancelled, or the UAC prompt was declined |
| 4 | nothing to uninstall |
| 5 | invalid arguments or install folder |
| 6 | the stub was run without a payload |

The UI language follows the Windows display language (falling back to `ui.defaultLanguage`).

## For agents: CLI and MCP

Every command is non-interactive and takes `--json` (stdout = one JSON object, progress on stderr):

| command | does |
|---|---|
| `init [dir] --source <app>` | writes a starter `setup.json` (detects the exe and its version) |
| `build [setup.json]` | builds the installer; returns path, size, SHA-256, ratio |
| `verify <exe> [--deep]` | checks every checksum (and decompresses with `--deep`) |
| `test [setup.json]` | sandboxed install → real window (off-screen) → upgrade → locked file → damaged package → uninstall ×2 |
| `preview [setup.json]` | PNG screenshots of every page via headless Edge (no window, nothing installed) |
| `preview --real` | the real stub renders its installer and uninstaller pages off-screen and saves them |
| `schema` | JSON Schema of `setup.json` |

Exit codes: `0` ok · `1` failed · `2` bad usage / invalid config (all problems listed with their JSON path) ·
`3` missing prerequisite. Details: [AGENTS.md](AGENTS.md).

### MCP server

`ganlan-setup-mcp` exposes `init_config`, `build_installer`, `verify_installer`, `test_installer`,
`preview_ui` (returns the screenshots as images, so the agent can look at its installer) and `config_schema`.

Claude Code:

```
claude mcp add ganlan-setup -- ganlan-setup-mcp
```

Cursor — `.cursor/mcp.json` (same shape for Claude Desktop, Windsurf, VS Code):

```json
{
  "mcpServers": {
    "ganlan-setup": { "command": "ganlan-setup-mcp" }
  }
}
```

Without installing anything globally (with [uv](https://docs.astral.sh/uv/)):

```json
{
  "mcpServers": {
    "ganlan-setup": {
      "command": "uvx",
      "args": ["--from", "ganlansetup[mcp] @ git+https://github.com/ganlanqwq/GanlanSetup", "ganlan-setup-mcp"]
    }
  }
}
```

The server uses the official Python MCP SDK (`MCPServer`, formerly FastMCP; works with mcp 1.x and 2.x) because the packer is Python: the tools call the same
functions as the CLI in-process, there is no second runtime to install, and results are identical to `--json`.

## How it works

```
Setup.exe     = [stub: C# / WPF / WebView2] [APP: setup.json + strings + web UI, SHA-256] [PAYLOAD: LZMS blocks, SHA-256 each] [trailer]
Uninstall.exe = [stub] [APP] [trailer]
```

The stub reads its own file, shows the web UI from memory (no local web server), verifies every block, closes the
running app, extracts with several blocks decompressing in parallel, removes stale files, writes the uninstaller,
registry entries and shortcuts. Format, runtime config, UI ⇄ stub messages and the sandbox are specified in
[docs/format.md](docs/format.md). Writing your own UI page: same document, section 5.

## Development

```
git clone https://github.com/ganlanqwq/GanlanSetup && cd GanlanSetup
pip install -e ".[dev]"
python -m pytest                                    # fast tests, no installer is run
ganlan-setup test examples/hello-app                # end-to-end in the sandbox
ganlan-setup preview examples/hello-app --serve     # UI in a browser, demo mode
ganlan-setup stub --rebuild --out ganlansetup/stub/GanlanSetupStub.exe   # after changing C# (needs .NET SDK)
```

## License

MIT — see [LICENSE](LICENSE). The stub embeds the Microsoft Edge WebView2 SDK, distributed under its own BSD-style
license; its license and notice are shipped inside every installer and shown on the license page
(`ganlansetup/stub/third_party/`).

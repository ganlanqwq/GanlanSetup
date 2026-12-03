# GanlanSetup internals

This document is the contract between the three parts of GanlanSetup:

- the **packer** (`ganlansetup/*.py`, Python) that turns `setup.json` + a folder into one `.exe`,
- the **stub** (`ganlansetup/stub/src/*.cs`, C# / .NET Framework 4.7.1 / WPF + WebView2) that runs on the user's PC,
- the **web UI** (`ganlansetup/ui/*`, HTML/CSS/JS) shown inside the stub's WebView2 window.

You only need this if you write a custom UI, change the stub, or want to read installers yourself.

## 1. File layout of an installer

```
installer.exe = [stub PE] [APP section] [PAYLOAD section] [trailer]
Uninstall.exe = [stub PE] [APP section]                   [trailer]   (payloadOffset = 0)
```

All integers are little-endian. Strings inside binary headers are `u16 byte length + UTF-8 bytes`.

### Trailer (last 24 bytes)

| bytes | meaning |
|---|---|
| u64 | `appOffset` – file offset of the APP section (= length of the stub PE) |
| u64 | `payloadOffset` – file offset of the PAYLOAD section, `0` for an uninstaller |
| 8   | magic `GSETUP02` |

`appLength = (payloadOffset or trailerStart) - appOffset`, `payloadLength = trailerStart - payloadOffset`.

Authenticode: if the PE security directory (data directory #4) points at the end of the file,
readers treat the start of the certificate table as the end of the file and look for the trailer
in the 32 bytes before it (signtool may add up to 7 bytes of padding). When the stub writes
`Uninstall.exe` it copies `[0, appOffset + appLength)`, zeroes the security directory entry in the
PE header copy, and writes a new trailer.

### APP section

```
"GSAPP001" | u32 zipLength | zip bytes | sha256(zip bytes) (32 bytes)
```

The zip holds:

| entry | content |
|---|---|
| `setup.json` | the **runtime config** (section 2), UTF-8 JSON, already normalized by the packer |
| `strings.json` | `{ "<lang>": { "<key>": "<text>" } }` for every language in `ui.languages` (section 4) |
| `ui/…` | web UI files, served at `https://setup.ganlansetup/<path below ui/>`; entry page `ui/setup.html` |

The packer puts user images under `ui/assets/` and the license under `ui/license.txt`.
WebView2 SDK notices go to `ui/third_party/WebView2-LICENSE.txt` and `ui/third_party/WebView2-NOTICE.txt`.

### PAYLOAD section

```
"GSPKG001" | u32 headerLength | header | sha256(header) | block 0 | block 1 | …

header = str version | u64 totalSize | u32 blockSize | u32 fileCount
         | fileCount × [ str path ('/' separators), u64 size, i64 mtime (FILETIME UTC, 0 = unknown) ]
         | u32 blockCount
         | blockCount × [ u32 rawLength, u32 compressedLength, sha256(compressed block) ]
```

Files are sorted by lower-cased path and concatenated into one stream, cut into `blockSize`
pieces (default 64 MiB), and each piece is compressed on its own with Windows' built-in
**LZMS** (`cabinet.dll`, Compression API, `COMPRESS_ALGORITHM_LZMS = 5`, compressor block size set
to the piece size). Empty folders are not stored (use `install.createFolders`).

Install order is: verify every block hash first → only then touch the install folder.

## 2. Runtime config (`setup.json` inside the APP section)

The packer validates the user's `setup.json` (see `ganlansetup/schema/setup.schema.json`), fills in
every default and writes this normalized form. The stub never has to guess a default.
Paths inside the install folder use `\`.

```jsonc
{
  "formatVersion": 1,
  "app": {
    "id": "HelloApp",              // registry key name: Software\<id>, ...\Uninstall\<id>. [A-Za-z0-9._-]
    "name": "Hello App",           // display name (Apps & features, shortcuts, window title)
    "version": "1.2.0",
    "publisher": "Example Inc.",   // "" if not given
    "homepage": "https://example.com", // "" if not given
    "exe": "HelloApp.exe"          // main program, relative to the install folder
  },
  "install": {
    "scope": "user",               // "user": HKCU, no admin. "machine": HKLM, asks for admin (runas)
    "defaultDir": "{LocalAppData}\\Programs\\Hello App", // placeholders: {ProgramFiles} {ProgramFilesX86}
                                   //   {LocalAppData} {AppData} {UserProfile}
    "dirName": "Hello App",        // appended when the user browses to a non-empty folder
    "registryView": "64",          // "64" or "32" (HKLM view; ignored for HKCU)
    "allowChangeDir": true,        // false: location page shows the path read-only
    "grantUsersWrite": false,      // icacls <dir> /grant *S-1-5-32-545:(OI)(CI)M /T /Q (machine scope only)
    "createFolders": ["plugins"]   // created after extraction (before icacls)
  },
  "shortcuts": {
    "desktop": true,               // default state of the "desktop shortcut" switch (and the /S default)
    "startMenu": true,             // same for the Start menu switch
    "offerDesktop": true,          // false: no desktop switch at all, never create one
    "offerStartMenu": true,
    "name": "Hello App",           // .lnk file name (without .lnk)
    "startMenuFolder": "Hello App",// "" = put the shortcut directly in the Programs folder
    "uninstallShortcut": true,     // "Uninstall <name>" shortcut inside startMenuFolder (only if folder != "")
    "allUsers": false,             // machine scope only: Common Desktop / Common Programs
    "args": ""                     // arguments for the app shortcut
  },
  "userData": [                    // kept on upgrade and on uninstall unless "remove data" is chosen
    { "path": "settings.json", "label": { "en": "settings", "zh-CN": "设置" } },
    { "path": "plugins", "label": {} }
  ],
  "generated": ["logs"],           // created by the app at runtime but NOT user data: removed on uninstall
  "close": {                       // how running copies of the app are closed before install/uninstall
    "quitUrl": "",                 // optional: HTTP POST {} to this URL first (graceful quit). "" = off
    "quitCommand": "",             // optional: run this (relative to install dir, or absolute) to ask the app to quit
    "quitArgs": "",
    "waitSeconds": 10,             // how long to wait for a graceful exit
    "kill": true                   // then force-kill every process whose exe is inside the install folder
  },
  "hooks": {
    "afterInstall": null,          // or { "run": "tools\\register.exe", "args": "--install {installDir}",
                                   //      "wait": true, "timeoutSeconds": 60, "required": false, "inSandbox": false }
    "beforeUninstall": null
  },
  "finish": { "launch": true, "launchArgs": "" }, // "launch now" switch on the finish page (default on)
  "ui": {
    "window": { "width": 760, "height": 540 },
    "languages": ["en", "zh-CN", "ja", "ko"],   // shipped in strings.json
    "defaultLanguage": "en",                    // used when the Windows display language is not in the list
    "license": true,                            // ui/license.txt exists → license page is shown
    "theme": {
      "mode": "light",                          // "light" | "dark" | "auto" (follows Windows)
      "preset": "green",                        // "green" | "blue" | "violet" | "rose" | "amber" | "slate"
      "colors": {}                              // optional CSS overrides, e.g. {"accent": "#0F766E", "background": "#FFFFFF"}
    },
    "icon": "assets/icon.png",                  // or null. Shown on the welcome page next to the title
    "hero": null,                               // or "assets/hero.png": picture under the welcome text
    "animation": "assets/animation.gif",        // or null: shown above the progress bar while installing
    "uninstallAnimation": null                  // or "assets/uninstall-animation.gif"; null → same as animation
  }
}
```

Hook `run` / `args` and `close.quitCommand` / `quitArgs` may use `{installDir}`, `{version}`,
`{previousVersion}` (empty on a fresh install). A relative `run` path is relative to the install folder.
Hooks and quit actions are **skipped in sandbox mode** unless `inSandbox` is true (logged as skipped).

## 3. Stub command line and exit codes

```
Setup.exe     [/S] [/D=<dir>] [--no-desktop] [--no-startmenu] [--lang <code>] [--log <file>] [--devtools]
Uninstall.exe [/S] [--remove-data] [--lang <code>] [--log <file>]
```

- `/S` – silent: no window, no message boxes, defaults from the runtime config.
- `/D=<dir>` – install folder; must be the **last** argument and may contain spaces (NSIS style).
- `--log <file>` – also write the log to this file (UTF-8 with BOM).
- Internal: `--elevated`, `--from-temp`, `--dir <dir>`.

The uninstaller first copies itself to `%TEMP%` and runs that copy (so the install folder can be
deleted). With `/S` the original process **waits** for the copy and returns its exit code; the
copy deletes the original `Uninstall.exe` (and the then-empty install folder) with a short delayed
`cmd /c` after it exits, so those two may disappear up to ~3 s after the exit code is returned.

| code | meaning |
|---|---|
| 0 | success |
| 1 | failed (see log) – the install folder may be partially updated |
| 2 | corrupt package (APP section, header or any block hash wrong) – **nothing was touched** |
| 3 | cancelled (window closed before finishing, UAC denied) |
| 4 | nothing to uninstall (no install found) |
| 5 | invalid arguments or unusable install folder |
| 6 | the stub was started without an APP section (not built with `ganlan-setup build`) |

If the window is closed after a failed attempt, the exit code is that attempt's code (1 or 2), not 3.
`--lang` and the Windows display language are matched against `ui.languages` exactly first
(`zh-CN`), then by the primary subtag (`fr-FR` → `fr`); otherwise `ui.defaultLanguage` is used.
Running copies are found by exe location (inside the install folder); the folder's own
`Uninstall.exe` is never treated as a running copy of the app.

Log files: silent and windowed runs write `%TEMP%\<id>-Setup.log` / `%TEMP%\<id>-Uninstall.log`
(in sandbox mode: `<sandbox>\<id>-Setup.log`). After a successful install the log is copied to
`<installDir>\install.log`. `install.log`, `install-manifest.txt` and `Uninstall.exe` are reserved names.

`install-manifest.txt`: first line `# <name> <version>`, then one relative path (`\`) per payload file.
On upgrade, files listed in the old manifest but not in the new payload are deleted (never userData).
A payload file that falls under `userData` is only written when it does not exist yet, so a default
settings file shipped with the app never overwrites the user's copy on upgrade.
Uninstall deletes manifest files + `generated` + reserved files, then empty folders.

### Files in use

A target that cannot be opened for writing after 3 retries (sharing violation) is written next to
it as `<file>.gs-new`; if the content is identical the new copy is dropped; otherwise the old file
is renamed to `<file>.gs-old-<8 hex>` (allowed for loaded DLLs / running exes), the new file is moved
into place and the old one is deleted now or at reboot (`MoveFileEx DELAY_UNTIL_REBOOT`).
If even the rename fails, the error names the processes holding the file (Restart Manager).
Leftover `*.gs-new` / `*.gs-old-*` files are removed on the next install or uninstall.

## 4. Strings

`strings.json` = merge of `ganlansetup/i18n/<lang>.shell.json` (stub: logs, errors, message boxes),
`ganlansetup/i18n/<lang>.ui.json` (web UI) and the user's `ui.text.<lang>` overrides.
Placeholders are **named**: `{app}` (always available = app name), `{version}`, `{dir}`, `{file}`,
`{who}`, `{n}`, `{seconds}`, `{error}`, `{log}`, `{old}`, `{new}`, `{size}`, `{done}`, `{total}`, `{items}`.
Missing keys fall back to `en`, then to the key itself. Localized app names: the packer sets
`app.name` per language (from `app.name` given as an object) and the UI/stub read `{app}` from it.

## 5. Web UI ⇄ stub messages

The page talks to the stub with `window.chrome.webview.postMessage(obj)` and receives objects via
`window.chrome.webview.addEventListener('message', e => e.data)`.

Page → stub (`type`): `ready`, `browse {dir}`, `checkDir {dir}`, `install {dir, desktop, startMenu}`,
`uninstall {removeData}`, `launch`, `openFolder {dir}`, `openLog`, `copy {text}`, `openUrl {url}`,
`drag`, `minimize`, `close`.

Stub → page:

- `init` – everything the page needs:
  `mode` ("install" | "uninstall"), `lang`, `strings` (table for `lang`), `app {id, name, version, publisher, homepage}`,
  `ui` (the runtime `ui` object), `finish` (runtime `finish`), `sandbox` (bool), `sandboxDir`,
  `nativeDrag` (bool), `frame` ("system" | "region": draw the 1px rounded border yourself when "region"),
  `installedVersion`, `installedDir`, `running` (bool).
  Install mode adds: `version`, `upgrade`, `newer`, `dir`, `dirLocked`, `allowChangeDir`,
  `desktop`, `startMenu`, `offerDesktop`, `offerStartMenu`, `requiredBytes`, `freeBytes`, `dirError`, `existing`.
  Uninstall mode adds: `version`, `dir`, `keep` (localized labels of userData that exist).
- `dir {dir, dirError, requiredBytes, freeBytes, existing}` – answer to `browse` / `checkDir`.
  `dirError` ∈ `null | "empty" | "relative" | "invalid" | "root" | "system" | "file"`.
- `progress {phase, percent, done, total}` – phase ∈ `verify, close, extract, remove, hook, finish, done`.
- `log {lines: [...]}` – batched every ~80 ms.
- `done {ok, error, exitCode, logPath, dir, leftover}` – `leftover` = folder that still holds user data after uninstall.
- `closeRequest` – the user pressed Alt+F4 / taskbar close; the page decides whether to ask.

The page also dispatches `setup:start`, `setup:progress {percent, phase}`, `setup:done`, `setup:error {error}`
DOM events on `#install-animation` so custom animations can follow the progress.

Without a stub (browser preview) the page runs in demo mode: it fetches `demo-init.json` (served by
`ganlan-setup preview`, same shape as `init`) and fakes progress. Query parameters:
`step` (welcome|license|location|install|finish|confirm), `mode=uninstall`, `lang`, `upgrade=1`,
`running=1`, `fail=1`, `sandbox=1`, `preset=<name>`, `theme=light|dark`.

## 6. Sandbox mode (testing)

Environment variable `GANLANSETUP_SANDBOX=<folder>`:

- registry goes to `HKCU\Software\GanlanSetupSandbox\<key>\SOFTWARE\…` where `<key>` is the first 8 hex
  digits of SHA-256 of the UTF-8 lower-case full path of the sandbox folder (no trailing `\`);
  the stub also writes `<sandbox>\sandbox.json` = `{"registryRoot": "Software\\GanlanSetupSandbox\\<key>"}`;
- desktop / start menu → `<sandbox>\Desktop`, `<sandbox>\StartMenu`, `<sandbox>\CommonDesktop`, `<sandbox>\CommonStartMenu`;
- default install folder → `<sandbox>\Program`;
- never elevates, never runs `close.quitUrl` / `close.quitCommand` / hooks (unless `inSandbox`), never launches the app;
- processes are still closed, but only those whose exe lives inside the sandbox install folder.

`GANLANSETUP_CAPTURE=<file.png>` (honoured only together with `GANLANSETUP_SANDBOX`): the window is created
off-screen, never activated and without a taskbar button; once the page has sent `ready` and rendered, the stub
saves it with `CoreWebView2.CapturePreviewAsync` and exits with 0 (1 if it could not). Nothing is installed.
`ganlan-setup test` (check `window`) and `ganlan-setup preview --real` use it to look at the real stub + page
without ever showing a window to the person sitting at the PC.

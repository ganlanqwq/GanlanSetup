# Example: Ganlan Translate

GanlanSetup started life as the hand-written installer of [Ganlan Translate](https://github.com/ganlanqwq/GanlanTranslate)
(a PyInstaller app of about 800 MB that replaced its NSIS installer). This `setup.json` reproduces that installer
with the generic tool:

- **Takes over the old NSIS install**: `scope: machine` + `registryView: "32"` reads and writes the same
  `HKLM\SOFTWARE\WOW6432Node\GanlanTranslate` keys, so an existing install is found and upgraded in place.
- **App name that does not follow the UI language**: `"default": "甘岚翻译"` names the Apps & features entry
  and the shortcuts, while the wizard itself speaks the Windows display language.
- **Version read from the source code**: `app.version.file` + `regex` pulls `APP_VERSION` out of `ui/app.py`.
- **Graceful quit**: `close.quitUrl` asks the running app to save and quit through its local HTTP API
  before anything is replaced; whatever still runs from the install folder is then closed.
- **Users can write next to the exe** (presets, downloaded models): `grantUsersWrite: true`.
- **User data** (presets, plugins, custom words, models, VR settings, personalization) survives
  upgrades and, by default, uninstalling.
- Own animations for installing / uninstalling, and a custom welcome sentence in four languages.

To use it, put this file at `installer/setup.json` in the Ganlan Translate repository (paths are relative to it),
run PyInstaller, then:

```
ganlan-setup build installer/setup.json
ganlan-setup test installer/setup.json
```

The original one-off installer also moved data from a pre-rename "GanLan" install. That is specific to one app,
so the generic tool leaves it to a hook (`hooks.afterInstall`) instead of building it in.

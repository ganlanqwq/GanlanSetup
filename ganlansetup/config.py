"""Read the user's setup.json, check it, and turn it into the normalized runtime config
that the stub reads (docs/format.md, section 2). Every default lives here.
"""
from __future__ import annotations

import ctypes
import json
import re
import sys
from dataclasses import dataclass, field
from pathlib import Path, PureWindowsPath

SCHEMA_URL = 'https://raw.githubusercontent.com/ganlanqwq/GanlanSetup/main/ganlansetup/schema/setup.schema.json'
BUILTIN_LANGUAGES = ['en', 'zh-CN', 'ja', 'ko']
PRESETS = ['green', 'blue', 'violet', 'rose', 'amber', 'slate']
THEME_MODES = ['light', 'dark', 'auto']
IMAGE_EXTS = {'.png', '.jpg', '.jpeg', '.gif', '.webp', '.apng', '.svg', '.ico', '.avif'}
ANIMATION_EXTS = IMAGE_EXTS | {'.mp4', '.webm'}
ID_RE = re.compile(r'^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$')
RESERVED_FILES = {'uninstall.exe', 'install.log', 'install-manifest.txt'}
PLACEHOLDERS = ('{ProgramFiles}', '{ProgramFilesX86}', '{LocalAppData}', '{AppData}', '{UserProfile}')

KNOWN_KEYS = {
    '': {'$schema', 'app', 'source', 'output', 'install', 'shortcuts', 'userData', 'generated',
         'close', 'hooks', 'finish', 'ui'},
    'app': {'id', 'name', 'version', 'publisher', 'homepage', 'exe'},
    'install': {'scope', 'defaultDir', 'dirName', 'registryView', 'allowChangeDir', 'grantUsersWrite', 'createFolders'},
    'shortcuts': {'desktop', 'startMenu', 'offerDesktop', 'offerStartMenu', 'name', 'startMenuFolder',
                  'uninstallShortcut', 'allUsers', 'args'},
    'close': {'quitUrl', 'quitCommand', 'quitArgs', 'waitSeconds', 'kill'},
    'hooks': {'afterInstall', 'beforeUninstall'},
    'hook': {'run', 'args', 'wait', 'timeoutSeconds', 'required', 'inSandbox'},
    'finish': {'launch', 'launchArgs'},
    'ui': {'window', 'languages', 'defaultLanguage', 'license', 'theme', 'icon', 'exeIcon', 'hero',
           'animation', 'uninstallAnimation', 'text', 'custom', 'css'},
}


class ConfigError(Exception):
    """setup.json has problems. `errors` is a list of {"path": "app.id", "message": "..."}."""

    def __init__(self, errors: list[dict]):
        self.errors = errors
        super().__init__('; '.join(f"{e['path'] or '(root)'}: {e['message']}" for e in errors))


@dataclass
class Project:
    """A loaded setup.json: the runtime config plus the local files the packer needs."""
    config_path: Path
    base: Path
    runtime: dict
    source: Path
    output: Path
    license: Path | None
    images: dict = field(default_factory=dict)        # runtime key → local file
    exe_icon: Path | None = None
    text: dict = field(default_factory=dict)          # lang → {key: text}
    names: dict = field(default_factory=dict)         # lang → localized app name
    custom_ui: Path | None = None
    css: Path | None = None
    warnings: list = field(default_factory=list)


class _Checker:
    def __init__(self):
        self.errors: list[dict] = []
        self.warnings: list[str] = []

    def error(self, path: str, message: str):
        self.errors.append({'path': path, 'message': message})

    def obj(self, value, path: str, kind: str | None = None) -> dict:
        if value is None:
            return {}
        if not isinstance(value, dict):
            self.error(path, 'must be an object')
            return {}
        if kind is not None:
            for key in value:
                if key not in KNOWN_KEYS[kind]:
                    self.error(f'{path}.{key}' if path else key, 'unknown key (typo?)')
        return value

    def string(self, d: dict, key: str, path: str, default=None, required=False, allow_empty=True):
        if key not in d or d[key] is None:
            if required:
                self.error(f'{path}.{key}' if path else key, 'is required')
            return default
        v = d[key]
        if not isinstance(v, str) or (not allow_empty and not v.strip()):
            self.error(f'{path}.{key}' if path else key, 'must be a non-empty string' if not allow_empty else 'must be a string')
            return default
        return v

    def boolean(self, d: dict, key: str, path: str, default: bool) -> bool:
        if key not in d or d[key] is None:
            return default
        if not isinstance(d[key], bool):
            self.error(f'{path}.{key}', 'must be true or false')
            return default
        return d[key]

    def number(self, d: dict, key: str, path: str, default, lo, hi):
        if key not in d or d[key] is None:
            return default
        v = d[key]
        if isinstance(v, bool) or not isinstance(v, (int, float)) or not lo <= v <= hi:
            self.error(f'{path}.{key}', f'must be a number between {lo} and {hi}')
            return default
        return int(v)

    def choice(self, d: dict, key: str, path: str, default: str, options):
        v = self.string(d, key, path, default)
        if v not in options:
            self.error(f'{path}.{key}', f'must be one of {", ".join(map(repr, options))}')
            return default
        return v


def _relative_inside(value: str) -> bool:
    p = PureWindowsPath(value.replace('/', '\\'))
    return bool(value.strip()) and not p.is_absolute() and not p.drive and '..' not in p.parts and not value.startswith(('\\', '/'))


def _win(value: str) -> str:
    return value.replace('/', '\\').strip('\\')


def _safe_dir_name(name: str) -> str:
    cleaned = re.sub(r'[<>:"/\\|?*\x00-\x1f]', '', name).strip().rstrip('.')
    return cleaned or 'App'


def exe_version(path: Path) -> str | None:
    """FileVersion of an exe from its version resource (Windows only)."""
    if sys.platform != 'win32' or not path.is_file():
        return None
    ver = ctypes.WinDLL('version.dll')
    size = ver.GetFileVersionInfoSizeW(str(path), None)
    if not size:
        return None
    buf = ctypes.create_string_buffer(size)
    if not ver.GetFileVersionInfoW(str(path), 0, size, buf):
        return None
    ptr = ctypes.c_void_p()
    length = ctypes.c_uint()
    if not ver.VerQueryValueW(buf, '\\', ctypes.byref(ptr), ctypes.byref(length)) or length.value < 52:
        return None
    fixed = ctypes.string_at(ptr.value, 52)
    ms, ls = int.from_bytes(fixed[8:12], 'little'), int.from_bytes(fixed[12:16], 'little')
    parts = [ms >> 16, ms & 0xFFFF, ls >> 16, ls & 0xFFFF]
    while len(parts) > 3 and parts[-1] == 0:
        parts.pop()
    return '.'.join(map(str, parts))


def load(config_path: str | Path, version_override: str | None = None, output_override: str | Path | None = None) -> Project:
    """Load and check a setup.json. Raises ConfigError with every problem found (not just the first)."""
    config_path = Path(config_path).resolve()
    if config_path.is_dir():
        config_path = config_path / 'setup.json'
    if not config_path.is_file():
        raise ConfigError([{'path': '', 'message': f'config file not found: {config_path}'}])
    try:
        raw = json.loads(config_path.read_text(encoding='utf-8-sig'))
    except json.JSONDecodeError as e:
        raise ConfigError([{'path': '', 'message': f'invalid JSON: {e}'}]) from None
    return normalize(raw, config_path.parent, config_path, version_override, output_override)


def normalize(raw: dict, base: Path, config_path: Path | None = None,
              version_override: str | None = None, output_override=None) -> Project:
    c = _Checker()
    root = c.obj(raw, '', '')
    base = Path(base).resolve()

    def local(value: str | None, path: str, kind: str = 'file', exts=None) -> Path | None:
        if value is None:
            return None
        if not isinstance(value, str) or not value.strip():
            c.error(path, 'must be a path string')
            return None
        p = (base / value).resolve()
        if kind == 'file' and not p.is_file():
            c.error(path, f'file not found: {value}')
            return None
        if kind == 'dir' and not p.is_dir():
            c.error(path, f'folder not found: {value}')
            return None
        if exts and p.suffix.lower() not in exts:
            c.error(path, f'unsupported file type {p.suffix or "(none)"}; use one of {", ".join(sorted(exts))}')
            return None
        return p

    # ---- app
    app = c.obj(root.get('app'), 'app', 'app')
    if 'app' not in root:
        c.error('app', 'is required')
    app_id = c.string(app, 'id', 'app', required=True, allow_empty=False) or 'App'
    if 'id' in app and isinstance(app.get('id'), str) and not ID_RE.match(app['id']):
        c.error('app.id', 'use 1-64 characters: letters, digits, ".", "_" or "-" (it becomes a registry key name)')
    names: dict[str, str] = {}
    name_raw = app.get('name')
    if isinstance(name_raw, str) and name_raw.strip():
        default_name = name_raw.strip()
    elif isinstance(name_raw, dict) and name_raw and all(isinstance(v, str) and v.strip() for v in name_raw.values()):
        names = {k: v.strip() for k, v in name_raw.items()}
        # "default": the name for Apps & features and shortcuts when it should not follow the UI language
        default_name = names.pop('default', None)
        if not names:
            names = {}
    else:
        c.error('app.name', 'is required: a string, or an object of language → name')
        default_name = app_id
    exe = c.string(app, 'exe', 'app', required=True, allow_empty=False) or 'app.exe'
    if 'exe' in app and isinstance(app.get('exe'), str):
        if not _relative_inside(exe):
            c.error('app.exe', 'must be a path relative to the source folder')
        elif not exe.lower().endswith('.exe'):
            c.warnings.append('app.exe does not end with .exe')

    # ---- source / output
    source = local(c.string(root, 'source', '', required=True), 'source', 'dir')
    if source and not any(source.iterdir()):
        c.error('source', 'folder is empty')
    if source and isinstance(app.get('exe'), str) and _relative_inside(exe) and not (source / exe).is_file():
        c.error('app.exe', f'{exe} is not in the source folder')
    for reserved in RESERVED_FILES:
        if source and (source / reserved).exists():
            c.error('source', f'"{reserved}" is a reserved name used by the installer; rename it in your app')

    # ---- version
    version = version_override
    v_raw = app.get('version')
    if version is None:
        if isinstance(v_raw, str) and v_raw.strip():
            version = v_raw.strip()
        elif isinstance(v_raw, dict):
            if v_raw.get('fromExe'):
                if source and (source / exe).is_file():
                    version = exe_version(source / exe)
                    if not version:
                        c.error('app.version', f'{exe} has no version resource; give the version as a string')
            elif 'file' in v_raw:
                vf = local(v_raw.get('file'), 'app.version.file')
                pattern = v_raw.get('regex') or r'''version\s*[=:]\s*['"]([^'"]+)['"]'''
                if vf:
                    try:
                        m = re.search(pattern, vf.read_text(encoding='utf-8-sig', errors='replace'), re.M | re.I)
                    except re.error as e:
                        c.error('app.version.regex', f'invalid regex: {e}')
                        m = None
                    if m and m.groups():
                        version = m.group(1).strip()
                    elif m is not None or 'regex' in v_raw:
                        c.error('app.version', f'regex found no version (with one capture group) in {v_raw.get("file")}')
            else:
                c.error('app.version', 'object form must be {"file": ..., "regex": ...} or {"fromExe": true}')
        else:
            c.error('app.version', 'is required: "1.2.3", {"file": "...", "regex": "..."} or {"fromExe": true}')
    version = version or '0.0.0'
    if len(version) > 64 or not re.match(r'^[0-9A-Za-z][0-9A-Za-z.+\-_ ]*$', version):
        c.error('app.version', f'"{version}" is not a usable version string')

    # ---- ui first: languages decide the default name
    ui = c.obj(root.get('ui'), 'ui', 'ui')
    languages = ui.get('languages', BUILTIN_LANGUAGES)
    if not isinstance(languages, list) or not languages or not all(isinstance(x, str) and x for x in languages):
        c.error('ui.languages', 'must be a non-empty list of language codes such as "en", "zh-CN"')
        languages = list(BUILTIN_LANGUAGES)
    for lang in languages:
        if lang not in BUILTIN_LANGUAGES:
            c.warnings.append(f'ui.languages: "{lang}" has no built-in strings; English is used where ui.text.{lang} has no entry')
    default_language = c.string(ui, 'defaultLanguage', 'ui', 'en' if 'en' in languages else languages[0])
    if default_language not in languages:
        c.error('ui.defaultLanguage', 'must be one of ui.languages')
        default_language = languages[0]
    if names and not default_name:
        default_name = names.get(default_language) or names.get('en') or next(iter(names.values()))
    for lang in languages:
        names.setdefault(lang, default_name)

    # ---- install
    inst = c.obj(root.get('install'), 'install', 'install')
    scope = c.choice(inst, 'scope', 'install', 'user', ['user', 'machine'])
    view = c.choice(inst, 'registryView', 'install', '64', ['64', '32'])
    dir_name = c.string(inst, 'dirName', 'install', _safe_dir_name(default_name))
    if _safe_dir_name(dir_name) != dir_name:
        c.error('install.dirName', 'contains characters that cannot be used in a folder name')
    if scope == 'user':
        default_dir = '{LocalAppData}\\Programs\\' + dir_name
    else:
        default_dir = ('{ProgramFilesX86}\\' if view == '32' else '{ProgramFiles}\\') + dir_name
    default_dir = c.string(inst, 'defaultDir', 'install', default_dir)
    if 'defaultDir' in inst and isinstance(inst['defaultDir'], str):
        d = inst['defaultDir']
        if not (d.startswith(PLACEHOLDERS) or re.match(r'^[A-Za-z]:\\', d)):
            c.error('install.defaultDir', f'must start with a drive (C:\\...) or one of {", ".join(PLACEHOLDERS)}')
    create_folders = inst.get('createFolders', [])
    if not isinstance(create_folders, list) or not all(isinstance(x, str) and _relative_inside(x) for x in create_folders):
        c.error('install.createFolders', 'must be a list of folder paths relative to the install folder')
        create_folders = []
    grant = c.boolean(inst, 'grantUsersWrite', 'install', False)
    if grant and scope != 'machine':
        c.warnings.append('install.grantUsersWrite only matters for scope "machine"; ignored')
        grant = False

    # ---- shortcuts
    sc = c.obj(root.get('shortcuts'), 'shortcuts', 'shortcuts')
    shortcut_name = c.string(sc, 'name', 'shortcuts', default_name)
    if _safe_dir_name(shortcut_name) != shortcut_name:
        c.error('shortcuts.name', 'contains characters that cannot be used in a file name')
    folder = c.string(sc, 'startMenuFolder', 'shortcuts', '')
    if folder and _safe_dir_name(folder) != folder:
        c.error('shortcuts.startMenuFolder', 'contains characters that cannot be used in a folder name')
    all_users = c.boolean(sc, 'allUsers', 'shortcuts', False)
    if all_users and scope != 'machine':
        c.warnings.append('shortcuts.allUsers needs scope "machine"; ignored')
        all_users = False

    # ---- user data / generated
    user_data = []
    ud_raw = root.get('userData', [])
    if not isinstance(ud_raw, list):
        c.error('userData', 'must be a list')
        ud_raw = []
    for i, item in enumerate(ud_raw):
        if isinstance(item, str):
            item = {'path': item}
        if not isinstance(item, dict) or not isinstance(item.get('path'), str) or not _relative_inside(item['path']):
            c.error(f'userData[{i}]', 'must be a relative path, or {"path": ..., "label": {"en": ...}}')
            continue
        label = item.get('label', {})
        if isinstance(label, str):
            label = {lang: label for lang in languages}
        if not isinstance(label, dict):
            c.error(f'userData[{i}].label', 'must be a string or an object of language → text')
            label = {}
        user_data.append({'path': _win(item['path']), 'label': label})
    generated = root.get('generated', [])
    if not isinstance(generated, list) or not all(isinstance(x, str) and _relative_inside(x) for x in generated):
        c.error('generated', 'must be a list of paths relative to the install folder')
        generated = []

    # ---- close / hooks / finish
    close = c.obj(root.get('close'), 'close', 'close')
    quit_url = c.string(close, 'quitUrl', 'close', '')
    if quit_url and not re.match(r'^https?://', quit_url):
        c.error('close.quitUrl', 'must be an http:// or https:// URL')

    hooks_raw = c.obj(root.get('hooks'), 'hooks', 'hooks')
    hooks = {}
    for name in ('afterInstall', 'beforeUninstall'):
        h = hooks_raw.get(name)
        if h is None:
            hooks[name] = None
            continue
        if isinstance(h, str):
            h = {'run': h}
        h = c.obj(h, f'hooks.{name}', 'hook')
        run = c.string(h, 'run', f'hooks.{name}', required=True, allow_empty=False)
        hooks[name] = {
            'run': run or '',
            'args': c.string(h, 'args', f'hooks.{name}', ''),
            'wait': c.boolean(h, 'wait', f'hooks.{name}', True),
            'timeoutSeconds': c.number(h, 'timeoutSeconds', f'hooks.{name}', 60, 1, 3600),
            'required': c.boolean(h, 'required', f'hooks.{name}', False),
            'inSandbox': c.boolean(h, 'inSandbox', f'hooks.{name}', False),
        }
    finish = c.obj(root.get('finish'), 'finish', 'finish')

    # ---- ui
    window = c.obj(ui.get('window'), 'ui.window')
    theme_raw = ui.get('theme', {})
    if isinstance(theme_raw, str):
        theme_raw = {'mode': theme_raw} if theme_raw in THEME_MODES else {'preset': theme_raw}
    theme_raw = c.obj(theme_raw, 'ui.theme')
    colors = theme_raw.get('colors', {})
    if not isinstance(colors, dict) or not all(isinstance(k, str) and isinstance(v, str) for k, v in colors.items()):
        c.error('ui.theme.colors', 'must be an object of CSS variable name → color, e.g. {"accent": "#0F766E"}')
        colors = {}
    colors = {k.lstrip('-'): v for k, v in colors.items()}
    for k, v in colors.items():
        if not re.match(r'^[a-z0-9-]+$', k) or re.search(r'[;{}<>]', v):
            c.error(f'ui.theme.colors.{k}', 'invalid name or value')

    license_path = None
    lic = ui.get('license')
    if lic:
        license_path = local(lic, 'ui.license')
    images = {}
    for key, exts in (('icon', IMAGE_EXTS), ('hero', IMAGE_EXTS), ('animation', ANIMATION_EXTS), ('uninstallAnimation', ANIMATION_EXTS)):
        p = local(ui.get(key), f'ui.{key}', exts=exts) if ui.get(key) is not None else None
        if p:
            images[key] = p
    exe_icon = None
    if ui.get('exeIcon') is not None:
        exe_icon = local(ui.get('exeIcon'), 'ui.exeIcon', exts={'.ico', '.png'})
    elif images.get('icon') and images['icon'].suffix.lower() in ('.ico', '.png'):
        exe_icon = images['icon']

    text = ui.get('text', {})
    if not isinstance(text, dict) or not all(isinstance(t, dict) and all(isinstance(v, str) for v in t.values()) for t in text.values()):
        c.error('ui.text', 'must be an object of language → {key: text}')
        text = {}
    custom_ui = local(ui.get('custom'), 'ui.custom', 'dir') if ui.get('custom') is not None else None
    css = local(ui.get('css'), 'ui.css', exts={'.css'}) if ui.get('css') is not None else None

    # ---- output
    out_template = output_override or root.get('output') or 'dist/{id}-Setup-{version}.exe'
    if not isinstance(out_template, (str, Path)):
        c.error('output', 'must be a path string')
        out_template = 'dist/{id}-Setup-{version}.exe'
    out_name = str(out_template).replace('{id}', app_id).replace('{version}', version)
    output = (Path.cwd() / out_name).resolve() if output_override else (base / out_name).resolve()
    if output.suffix.lower() != '.exe':
        c.error('output', 'must end with .exe')

    if c.errors:
        raise ConfigError(c.errors)

    runtime = {
        'formatVersion': 1,
        'app': {
            'id': app_id,
            'name': default_name,
            'version': version,
            'publisher': c.string(app, 'publisher', 'app', ''),
            'homepage': c.string(app, 'homepage', 'app', ''),
            'exe': _win(exe),
        },
        'install': {
            'scope': scope,
            'defaultDir': default_dir,
            'dirName': dir_name,
            'registryView': view,
            'allowChangeDir': c.boolean(inst, 'allowChangeDir', 'install', True),
            'grantUsersWrite': grant,
            'createFolders': [_win(x) for x in create_folders],
        },
        'shortcuts': {
            'desktop': c.boolean(sc, 'desktop', 'shortcuts', True),
            'startMenu': c.boolean(sc, 'startMenu', 'shortcuts', True),
            'offerDesktop': c.boolean(sc, 'offerDesktop', 'shortcuts', True),
            'offerStartMenu': c.boolean(sc, 'offerStartMenu', 'shortcuts', True),
            'name': shortcut_name,
            'startMenuFolder': folder,
            'uninstallShortcut': c.boolean(sc, 'uninstallShortcut', 'shortcuts', True),
            'allUsers': all_users,
            'args': c.string(sc, 'args', 'shortcuts', ''),
        },
        'userData': user_data,
        'generated': [_win(x) for x in generated],
        'close': {
            'quitUrl': quit_url,
            'quitCommand': c.string(close, 'quitCommand', 'close', ''),
            'quitArgs': c.string(close, 'quitArgs', 'close', ''),
            'waitSeconds': c.number(close, 'waitSeconds', 'close', 10, 0, 300),
            'kill': c.boolean(close, 'kill', 'close', True),
        },
        'hooks': hooks,
        'finish': {
            'launch': c.boolean(finish, 'launch', 'finish', True),
            'launchArgs': c.string(finish, 'launchArgs', 'finish', ''),
        },
        'ui': {
            'window': {
                'width': c.number(window, 'width', 'ui.window', 760, 480, 1600),
                'height': c.number(window, 'height', 'ui.window', 540, 360, 1200),
            },
            'languages': languages,
            'defaultLanguage': default_language,
            'license': license_path is not None,
            'theme': {
                'mode': c.choice(theme_raw, 'mode', 'ui.theme', 'light', THEME_MODES),
                'preset': c.choice(theme_raw, 'preset', 'ui.theme', 'green', PRESETS),
                'colors': colors,
            },
            'icon': None,
            'hero': None,
            'animation': None,
            'uninstallAnimation': None,
        },
    }
    if c.errors:   # choice() / number() above may add errors
        raise ConfigError(c.errors)
    for key, p in images.items():
        runtime['ui'][key] = f'assets/{_asset_name(key)}{p.suffix.lower()}'

    return Project(
        config_path=config_path or base / 'setup.json', base=base, runtime=runtime, source=source,
        output=output, license=license_path, images=images, exe_icon=exe_icon, text=text,
        names=names, custom_ui=custom_ui, css=css, warnings=c.warnings,
    )


def _asset_name(key: str) -> str:
    return {'uninstallAnimation': 'uninstall-animation'}.get(key, key)


def template(name: str = 'My App', exe: str = 'MyApp.exe', source: str = 'app', app_id: str | None = None,
             publisher: str = '', version: str | dict = '1.0.0') -> dict:
    """The setup.json that `ganlan-setup init` writes: only what most apps need."""
    app_id = app_id or (re.sub(r'[^A-Za-z0-9._-]', '', name.title().replace(' ', '')) or 'MyApp')
    return {
        '$schema': SCHEMA_URL,
        'app': {
            'id': app_id,
            'name': name,
            'version': version,
            'publisher': publisher,
            'homepage': '',
            'exe': exe,
        },
        'source': source,
        'output': 'dist/{id}-Setup-{version}.exe',
        'install': {'scope': 'user'},
        'shortcuts': {'desktop': True, 'startMenu': True},
        'userData': [],
        'ui': {
            'icon': None,
            'animation': None,
            'license': None,
            'theme': {'mode': 'light', 'preset': 'green'},
        },
    }

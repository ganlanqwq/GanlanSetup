"""`ganlan-setup preview`: serve the installer UI in demo mode and take screenshots with headless Edge.

No installer window is opened and nothing is installed: the page runs without the stub and fakes
progress. A throwaway Edge profile is used, so the user's browser profile is never touched.
"""
from __future__ import annotations

import json
import mimetypes
import os
import shutil
import subprocess
import tempfile
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import unquote, urlsplit

from . import build, config as config_mod

# made-up folders, so screenshots never show the real user name
DISPLAY_FOLDERS = {
    '{ProgramFiles}': r'C:\Program Files',
    '{ProgramFilesX86}': r'C:\Program Files (x86)',
    '{LocalAppData}': r'C:\Users\you\AppData\Local',
    '{AppData}': r'C:\Users\you\AppData\Roaming',
    '{UserProfile}': r'C:\Users\you',
}
STEPS = {
    'welcome': 'step=welcome',
    'license': 'step=license',
    'location': 'step=location',
    'install': 'step=install&freeze=1',
    'finish': 'step=finish',
    'error': 'step=install&fail=1&freeze=1',
    'confirm': 'mode=uninstall&step=confirm',
    'uninstall': 'mode=uninstall&step=install&freeze=1',
    'uninstalled': 'mode=uninstall&step=finish',
}


def display_dir(template: str) -> str:
    for k, v in DISPLAY_FOLDERS.items():
        template = template.replace(k, v)
    return template


def demo_init(project: config_mod.Project, lang: str | None = None) -> dict:
    """What the stub would send in its `init` message, for a fresh install on a made-up PC."""
    rt = project.runtime
    strings = build.strings_for(project)
    lang = lang if lang in strings else rt['ui']['defaultLanguage']
    required = sum(p.stat().st_size for p in project.source.rglob('*') if p.is_file())
    keep = []
    for item in rt['userData']:
        label = item['label'].get(lang) or item['label'].get('en') or item['path']
        keep.append(label)
    sc = rt['shortcuts']
    return {
        'type': 'init',
        'mode': 'install',
        'lang': lang,
        'strings': strings[lang],
        'allStrings': strings,
        'app': {k: rt['app'][k] for k in ('id', 'name', 'version', 'publisher', 'homepage')},
        'ui': rt['ui'],
        'finish': rt['finish'],
        'sandbox': False,
        'sandboxDir': None,
        'nativeDrag': True,
        'frame': 'system',
        'installedVersion': None,
        'installedDir': None,
        'running': False,
        'version': rt['app']['version'],
        'upgrade': False,
        'newer': False,
        'dir': display_dir(rt['install']['defaultDir']),
        'dirLocked': not rt['install']['allowChangeDir'],
        'allowChangeDir': rt['install']['allowChangeDir'],
        'desktop': sc['desktop'],
        'startMenu': sc['startMenu'],
        'offerDesktop': sc['offerDesktop'],
        'offerStartMenu': sc['offerStartMenu'],
        'requiredBytes': required,
        'freeBytes': 182 * 1024 ** 3,
        'dirError': None,
        'existing': False,
        'keep': keep,
    }


class _Site:
    def __init__(self, config_path, lang=None):
        self.config_path = config_path
        self.lang = lang

    def files(self):
        project = config_mod.load(self.config_path)   # reloaded on every request: edits show up on refresh
        files = build.ui_files(project)
        files['demo-init.json'] = json.dumps(demo_init(project, self.lang), ensure_ascii=False).encode('utf-8')
        return files


def _server(site: _Site, port: int = 0) -> ThreadingHTTPServer:
    class Handler(BaseHTTPRequestHandler):
        def do_GET(self):
            path = unquote(urlsplit(self.path).path).lstrip('/') or 'setup.html'
            try:
                src = site.files().get(path)
            except config_mod.ConfigError as e:
                body = str(e).encode('utf-8')
                self.send_response(500)
                self.send_header('Content-Type', 'text/plain; charset=utf-8')
                self.end_headers()
                self.wfile.write(body)
                return
            if src is None:
                self.send_error(404)
                return
            data = src.read_bytes() if isinstance(src, Path) else src
            mime = mimetypes.guess_type(path)[0] or 'application/octet-stream'
            if mime.startswith('text/') or mime in ('application/javascript', 'application/json'):
                mime += '; charset=utf-8'
            self.send_response(200)
            self.send_header('Content-Type', mime)
            self.send_header('Content-Length', str(len(data)))
            self.send_header('Cache-Control', 'no-store')
            self.end_headers()
            self.wfile.write(data)

        def log_message(self, fmt, *args):
            pass

    return ThreadingHTTPServer(('127.0.0.1', port), Handler)


def serve(config_path, port: int = 0, lang: str | None = None, log=print):
    config_mod.load(config_path)   # fail early on a bad config
    server = _server(_Site(config_path, lang), port)
    url = f'http://127.0.0.1:{server.server_address[1]}/setup.html'
    log(f'serving the installer UI (demo mode): {url}')
    log('query parameters: ' + ', '.join(sorted({p for v in STEPS.values() for p in v.split('&')})) + ', lang=, preset=, theme=dark')
    print(url, flush=True)
    try:
        server.serve_forever()
    finally:
        server.server_close()


def find_browser() -> Path | None:
    candidates = []
    # MCP clients often start servers with a minimal environment (no %ProgramFiles%): ask the registry too
    try:
        import winreg
        for hive in (winreg.HKEY_LOCAL_MACHINE, winreg.HKEY_CURRENT_USER):
            for exe in ('msedge.exe', 'chrome.exe'):
                try:
                    with winreg.OpenKey(hive, rf'SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exe}') as k:
                        candidates.append(Path(winreg.QueryValue(k, None)))
                except OSError:
                    pass
    except ImportError:
        pass
    drive = os.environ.get('SystemDrive', 'C:') + '\\'
    bases = [os.environ.get(e) for e in ('ProgramFiles(x86)', 'ProgramFiles', 'LOCALAPPDATA')]
    bases += [drive + 'Program Files (x86)', drive + 'Program Files']
    for base in filter(None, bases):
        candidates += [Path(base) / 'Microsoft' / 'Edge' / 'Application' / 'msedge.exe',
                       Path(base) / 'Google' / 'Chrome' / 'Application' / 'chrome.exe']
    for c in candidates:
        if c.is_file():
            return c
    found = shutil.which('msedge') or shutil.which('chrome')
    return Path(found) if found else None


def screenshots(config_path, out: Path, steps: list[str], lang: str | None = None, theme: str | None = None,
                preset: str | None = None, scale: float = 1.0, log=print) -> dict:
    from .cli import MissingPrerequisite, UsageError
    project = config_mod.load(config_path)
    unknown = [s for s in steps if s not in STEPS]
    if unknown:
        raise UsageError(f'unknown step(s): {", ".join(unknown)}; known: {", ".join(STEPS)}')
    if lang and lang not in project.runtime['ui']['languages']:
        raise UsageError(f'--lang {lang} is not in ui.languages {project.runtime["ui"]["languages"]}')
    if preset and preset not in config_mod.PRESETS:
        raise UsageError(f'--preset must be one of {", ".join(config_mod.PRESETS)}')
    browser = find_browser()
    if not browser:
        raise MissingPrerequisite('Microsoft Edge or Google Chrome is needed for screenshots (or use --serve)')
    notes = []
    if 'license' in steps and not project.runtime['ui']['license']:
        steps = [s for s in steps if s != 'license']
        notes.append('license step skipped: ui.license is not set')
    width, height = project.runtime['ui']['window']['width'], project.runtime['ui']['window']['height']
    out = Path(out).resolve()
    out.mkdir(parents=True, exist_ok=True)
    server = _server(_Site(config_path, lang))
    port = server.server_address[1]
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    shots = []
    profile = Path(tempfile.mkdtemp(prefix='ganlansetup-edge-'))
    try:
        for step in steps:
            query = STEPS[step] + '&noanim=1'
            if lang:
                query += f'&lang={lang}'
            if theme:
                query += f'&theme={theme}'
            if preset:
                query += f'&preset={preset}'
            suffix = ''.join(f'-{x}' for x in (lang, theme, preset) if x)
            png = out / f'{step}{suffix}.png'
            png.unlink(missing_ok=True)
            url = f'http://127.0.0.1:{port}/setup.html?{query}'
            cmd = [str(browser), '--headless=new', '--disable-gpu', '--hide-scrollbars', '--mute-audio',
                   '--no-first-run', '--no-default-browser-check', '--disable-extensions',
                   f'--user-data-dir={profile}', f'--window-size={width},{height}',
                   f'--force-device-scale-factor={scale}', '--virtual-time-budget=4000',
                   f'--screenshot={png}', url]
            started = time.time()
            for _attempt in range(3):   # headless Edge occasionally exits without writing the file
                subprocess.run(cmd, capture_output=True, timeout=90,
                               creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
                if png.is_file():
                    break
                time.sleep(1)
            if not png.is_file():
                raise RuntimeError(f'{browser.name} did not write {png.name}')
            shots.append({'step': step, 'path': str(png), 'url': url.replace(f':{port}', ':<port>'),
                          'seconds': round(time.time() - started, 2)})
            log(f'  {png}')
    finally:
        server.shutdown()
        server.server_close()
        shutil.rmtree(profile, ignore_errors=True)
    return {'ok': True, 'screenshots': shots, 'size': [int(width * scale), int(height * scale)],
            'browser': browser.name, 'notes': notes}

"""`ganlan-setup test`: run the real installer silently in a sandbox and check what it did.

The stub's sandbox mode (GANLANSETUP_SANDBOX) sends registry keys, shortcuts and the default install
folder into a throwaway folder, never elevates and never runs quit hooks, so nothing on the PC changes.
"""
from __future__ import annotations

import ctypes
import hashlib
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
from ctypes import wintypes
from pathlib import Path

from . import pack

MARKER = 'ganlansetup-test-user-data\n'
CHECKS = ['verify', 'install', 'window', 'upgrade', 'locked', 'corrupt', 'uninstall', 'uninstall-remove-data']


def _sha256(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, 'rb') as f:
        while chunk := f.read(1 << 20):
            h.update(chunk)
    return h.hexdigest()


def _snapshot(folder: Path) -> dict:
    if not folder.exists():
        return {}
    return {p.relative_to(folder).as_posix(): (p.stat().st_size, _sha256(p)) for p in folder.rglob('*') if p.is_file()}


def _tail(path: Path, n: int = 15) -> str:
    try:
        return '\n'.join(path.read_text(encoding='utf-8-sig', errors='replace').splitlines()[-n:])
    except OSError:
        return ''


def webview2_installed() -> bool:
    """Is the Edge WebView2 Runtime installed (per machine or per user)?"""
    import winreg
    guid = r'{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
    for hive, path in ((winreg.HKEY_LOCAL_MACHINE, rf'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{guid}'),
                       (winreg.HKEY_LOCAL_MACHINE, rf'SOFTWARE\Microsoft\EdgeUpdate\Clients\{guid}'),
                       (winreg.HKEY_CURRENT_USER, rf'Software\Microsoft\EdgeUpdate\Clients\{guid}')):
        try:
            with winreg.OpenKey(hive, path) as k:
                if winreg.QueryValueEx(k, 'pv')[0] not in ('', '0.0.0.0'):
                    return True
        except OSError:
            pass
    return False


def png_looks_rendered(path: Path) -> bool:
    """A real page, not an empty white/black frame (checked with Pillow when available)."""
    if not path.is_file() or path.read_bytes()[:4] != bytes([0x89, 0x50, 0x4E, 0x47]):   # PNG signature
        return False
    try:
        from PIL import Image
    except ImportError:
        return path.stat().st_size > 4000
    with Image.open(path) as img:
        colors = img.convert('RGB').resize((96, 68)).getcolors(96 * 68)
    return colors is None or len(colors) > 8


def capture(exe: Path, png: Path, env: dict, args: list[str] | None = None, wait_for_file: bool = False,
            timeout: int = 60) -> tuple[int, bool]:
    """Run the stub in capture mode (window off-screen, never focused, page saved as PNG, then it quits)."""
    png.unlink(missing_ok=True)
    env = dict(env, GANLANSETUP_CAPTURE=str(png))
    p = subprocess.run([str(exe), *(args or [])], env=env, timeout=timeout,
                       creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
    if wait_for_file:   # Uninstall.exe hands over to a copy in %TEMP% and returns at once
        deadline = time.time() + timeout
        while time.time() < deadline and not png.is_file():
            time.sleep(0.25)
        time.sleep(0.5)
    return p.returncode, png_looks_rendered(png)


class _Hold:
    """Keep a file open the way another program would (no write sharing)."""

    def __init__(self, path: Path, allow_rename: bool):
        k = ctypes.WinDLL('kernel32', use_last_error=True)
        k.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
        k.CreateFileW.restype = wintypes.HANDLE
        k.CloseHandle.argtypes = [wintypes.HANDLE]
        self._k = k
        share = 0x1 | (0x4 if allow_rename else 0)   # FILE_SHARE_READ [| FILE_SHARE_DELETE]
        self.handle = k.CreateFileW(str(path), 0x80000000, share, None, 3, 0x80, None)   # GENERIC_READ, OPEN_EXISTING
        if self.handle in (None, wintypes.HANDLE(-1).value):
            raise ctypes.WinError(ctypes.get_last_error())

    def close(self):
        if self.handle:
            self._k.CloseHandle(self.handle)
            self.handle = None


class Runner:
    def __init__(self, installer: Path, root: Path, timeout: int, log):
        self.installer = installer
        self.root = root
        self.timeout = timeout
        self.log = log
        self.info = pack.read_installer(installer)
        self.cfg = self.info['config']
        self.app = self.cfg['app']
        self.install_dir = root / 'Program'
        self.env = dict(os.environ, GANLANSETUP_SANDBOX=str(root))
        self.logs_dir = root / 'logs'
        self.logs_dir.mkdir(parents=True, exist_ok=True)
        self.expected_dir = root / 'expected'
        self.expected: dict = {}
        self.n = 0
        self.checks: list[dict] = []
        self.planted: dict[str, str] = {}   # user data path → how it was planted

    # ---- helpers
    def run(self, exe: Path, args: list[str], name: str) -> tuple[int, Path]:
        self.n += 1
        log_path = self.logs_dir / f'{self.n:02d}-{name}.log'
        cmd = [str(exe), '/S', '--log', str(log_path), *args]
        self.log(f'  $ {exe.name} {" ".join(cmd[1:])}')
        try:
            p = subprocess.run(cmd, env=self.env, cwd=str(self.root), timeout=self.timeout,
                               creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
            return p.returncode, log_path
        except subprocess.TimeoutExpired:
            return -1, log_path

    def add(self, name: str, ok: bool, detail: str, started: float, **extra) -> bool:
        entry = {'name': name, 'ok': bool(ok), 'detail': detail, 'seconds': round(time.time() - started, 2), **extra}
        self.checks.append(entry)
        self.log(f"{'PASS' if ok else 'FAIL'}  {name}: {detail}")
        return ok

    def skip(self, name: str, why: str):
        self.checks.append({'name': name, 'ok': True, 'skipped': True, 'detail': why, 'seconds': 0})
        self.log(f'SKIP  {name}: {why}')

    def registry_root(self) -> str | None:
        try:
            return json.loads((self.root / 'sandbox.json').read_text(encoding='utf-8-sig'))['registryRoot']
        except (OSError, ValueError, KeyError):
            return None

    def reg_value(self, sub: str, name: str):
        import winreg
        root = self.registry_root()
        if not root:
            return None
        try:
            with winreg.OpenKey(winreg.HKEY_CURRENT_USER, rf'{root}\SOFTWARE\{sub}') as k:
                return winreg.QueryValueEx(k, name)[0]
        except OSError:
            return None

    def shortcut_paths(self) -> list[Path]:
        sc = self.cfg['shortcuts']
        desk = self.root / ('CommonDesktop' if sc.get('allUsers') else 'Desktop')
        menu = self.root / ('CommonStartMenu' if sc.get('allUsers') else 'StartMenu')
        if sc.get('startMenuFolder'):
            menu = menu / sc['startMenuFolder']
        paths = []
        if sc.get('desktop') and sc.get('offerDesktop', True):
            paths.append(desk / (sc['name'] + '.lnk'))
        if sc.get('startMenu') and sc.get('offerStartMenu', True):
            paths.append(menu / (sc['name'] + '.lnk'))
        return paths

    def payload_problems(self) -> list[str]:
        problems = []
        user_data = [u['path'].lower() for u in self.cfg.get('userData', [])]
        for rel, (size, digest) in self.expected.items():
            win = rel.replace('/', '\\').lower()
            if any(win == u or win.startswith(u + '\\') for u in user_data):
                continue   # user data may legitimately differ after the user changed it
            p = self.install_dir / rel
            if not p.is_file():
                problems.append(f'missing {rel}')
            elif p.stat().st_size != size or _sha256(p) != digest:
                problems.append(f'content differs: {rel}')
            if len(problems) >= 5:
                break
        return problems

    def plant_user_data(self):
        self.planted.clear()
        for item in self.cfg.get('userData', []):
            rel = item['path']
            target = self.install_dir / rel
            if target.is_file() or (not target.exists() and Path(rel).suffix):
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_text(MARKER, encoding='utf-8')
                self.planted[rel] = 'file'
            else:
                target.mkdir(parents=True, exist_ok=True)
                (target / '__gstest_data.txt').write_text(MARKER, encoding='utf-8')
                self.planted[rel] = 'dir'

    def user_data_problems(self) -> list[str]:
        problems = []
        for rel, kind in self.planted.items():
            p = self.install_dir / rel if kind == 'file' else self.install_dir / rel / '__gstest_data.txt'
            try:
                if p.read_text(encoding='utf-8') != MARKER:
                    problems.append(f'changed: {rel}')
            except OSError:
                problems.append(f'gone: {rel}')
        return problems

    def wait_gone(self, path: Path, seconds: float = 12) -> bool:
        deadline = time.time() + seconds
        while time.time() < deadline:
            if not path.exists():
                return True
            time.sleep(0.25)
        return not path.exists()

    # ---- checks
    def check_verify(self):
        t = time.time()
        self.expected_dir.mkdir(parents=True, exist_ok=True)
        pack.extract_payload(self.installer, self.expected_dir, self.info)
        self.expected = _snapshot(self.expected_dir)
        return self.add('verify', True, f"{len(self.expected)} files, all checksums OK, payload decompresses", t)

    def check_install(self):
        t = time.time()
        code, log = self.run(self.installer, [], 'install')
        problems = []
        if code != 0:
            return self.add('install', False, f'exit code {code}; log tail:\n{_tail(log)}', t, exit_code=code)
        if not self.install_dir.is_dir():
            return self.add('install', False, f'default sandbox folder {self.install_dir} was not created', t, exit_code=code)
        problems += self.payload_problems()
        for name in ('Uninstall.exe', 'install-manifest.txt', 'install.log'):
            if not (self.install_dir / name).is_file():
                problems.append(f'{name} missing')
        if (self.install_dir / 'Uninstall.exe').is_file():
            try:
                u = pack.read_installer(self.install_dir / 'Uninstall.exe')
                if u['kind'] != 'uninstaller' or u['config']['app']['id'] != self.app['id']:
                    problems.append('Uninstall.exe has the wrong content')
            except pack.PackageError as e:
                problems.append(f'Uninstall.exe is not readable: {e}')
        for folder in self.cfg['install'].get('createFolders', []):
            if not (self.install_dir / folder).is_dir():
                problems.append(f'createFolders: {folder} missing')
        if not self.registry_root():
            problems.append('sandbox.json missing (registry root unknown)')
        else:
            reg_dir = self.reg_value(self.app['id'], 'InstallDir')
            if not reg_dir or os.path.normcase(os.path.normpath(reg_dir)) != os.path.normcase(str(self.install_dir)):
                problems.append(f'registry InstallDir is {reg_dir!r}')
            uninstall_key = rf"Microsoft\Windows\CurrentVersion\Uninstall\{self.app['id']}"
            if self.reg_value(uninstall_key, 'DisplayVersion') != self.app['version']:
                problems.append('registry DisplayVersion missing or wrong')
            if 'Uninstall.exe' not in str(self.reg_value(uninstall_key, 'UninstallString') or ''):
                problems.append('registry UninstallString missing')
        for lnk in self.shortcut_paths():
            if not lnk.is_file():
                problems.append(f'shortcut missing: {lnk.relative_to(self.root)}')
        detail = '; '.join(problems) if problems else \
            f"{len(self.expected)} files, Uninstall.exe, manifest, registry and {len(self.shortcut_paths())} shortcut(s) in place"
        return self.add('install', not problems, detail, t, exit_code=code)

    def check_window(self):
        """The real stub window with the real page: welcome page of the installer, confirm page of the uninstaller."""
        t = time.time()
        if not webview2_installed():
            self.skip('window', 'the WebView2 Runtime is not installed on this machine')
            return True
        shots = self.root / 'window'
        problems = []
        code, ok = capture(self.installer, shots / 'installer.png', self.env, timeout=self.timeout)
        if code != 0 or not ok:
            problems.append(f'installer window: exit {code}, picture {"ok" if ok else "missing or blank"}')
        code, ok = capture(self.install_dir / 'Uninstall.exe', shots / 'uninstaller.png', self.env,
                           wait_for_file=True, timeout=self.timeout)
        if code != 0 or not ok:
            problems.append(f'uninstaller window: exit {code}, picture {"ok" if ok else "missing or blank"}')
        if self.payload_problems() or not (self.install_dir / 'Uninstall.exe').is_file():
            problems.append('showing the windows changed the installed files')
        detail = 'installer and uninstaller pages rendered by the real stub (off-screen) and saved as PNG'
        return self.add('window', not problems, '; '.join(problems) if problems else detail, t,
                        images=[str(shots / 'installer.png'), str(shots / 'uninstaller.png')])

    def check_upgrade(self):
        t = time.time()
        stale = self.install_dir / '__gstest_stale.txt'
        stale.write_text('left over from an older version\n', encoding='utf-8')
        manifest = self.install_dir / 'install-manifest.txt'
        with open(manifest, 'a', encoding='utf-8') as f:
            f.write('__gstest_stale.txt\n')
        self.plant_user_data()
        dummy = None
        proc = None
        ping = Path(os.environ.get('SystemRoot', r'C:\Windows')) / 'System32' / 'PING.EXE'
        if self.cfg['close'].get('kill', True) and ping.is_file():
            dummy = self.install_dir / '__gstest_running.exe'
            shutil.copy2(ping, dummy)
            proc = subprocess.Popen([str(dummy), '-n', '600', '127.0.0.1'], stdout=subprocess.DEVNULL,
                                    stderr=subprocess.DEVNULL, creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
            time.sleep(0.5)
        code, log = self.run(self.installer, [], 'upgrade')
        problems = []
        if code != 0:
            problems.append(f'exit code {code}; log tail:\n{_tail(log)}')
        if stale.exists():
            problems.append('stale file from the old manifest was not removed')
        problems += self.user_data_problems()
        problems += self.payload_problems()
        if proc is not None:
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                problems.append('a program running from the install folder was not closed')
                proc.kill()
            for _ in range(20):
                try:
                    dummy.unlink(missing_ok=True)
                    break
                except OSError:
                    time.sleep(0.25)
        parts = ['stale file removed', f'{len(self.planted)} user data item(s) kept' if self.planted else 'no userData configured',
                 'running program closed' if proc is not None else 'close.kill is off']
        return self.add('upgrade', not problems, '; '.join(problems) if problems else ', '.join(parts), t, exit_code=code)

    def check_locked(self):
        t = time.time()
        exe_rel = self.app['exe'].replace('\\', '/')
        target = self.install_dir / exe_rel
        if not target.is_file():
            return self.add('locked', False, f'{exe_rel} not installed', t)
        expected = self.expected.get(exe_rel)
        problems = []
        # 1) held without write sharing but renamable (like a loaded DLL): must be replaced
        with open(target, 'ab') as f:
            f.write(b'\0old')
        hold = _Hold(target, allow_rename=True)
        try:
            code, log = self.run(self.installer, [], 'locked-renamable')
        finally:
            hold.close()
        if code != 0:
            problems.append(f'renamable lock: exit code {code}; log tail:\n{_tail(log)}')
        elif expected and (target.stat().st_size, _sha256(target)) != expected:
            problems.append('renamable lock: the file was not replaced with the new content')
        # 2) held so that it cannot even be renamed: must fail with exit 1 and name the holder
        with open(target, 'ab') as f:
            f.write(b'\0old')
        hold = _Hold(target, allow_rename=False)
        try:
            code2, log2 = self.run(self.installer, [], 'locked-hard')
        finally:
            hold.close()
        holder = Path(sys.executable).name.lower()
        text = _tail(log2, 40).lower()
        if code2 != 1:
            problems.append(f'hard lock: expected exit code 1, got {code2}')
        elif holder not in text:
            problems.append(f'hard lock: the error does not name the holding process ({holder})')
        # restore
        code3, log3 = self.run(self.installer, [], 'locked-restore')
        if code3 != 0 or self.payload_problems():
            problems.append(f'reinstall after the lock test failed (exit {code3})')
        leftovers = [p.name for p in self.install_dir.rglob('*.gs-*')]
        detail = 'renamable lock: replaced; hard lock: exit 1 naming ' + holder
        if leftovers:
            detail += f'; leftovers cleaned on next run: {len(leftovers)}'
        return self.add('locked', not problems, '; '.join(problems) if problems else detail, t)

    def check_corrupt(self):
        t = time.time()
        problems = []
        data = bytearray(self.installer.read_bytes())
        app_offset, _payload_offset, _trailer_start = pack.find_trailer(bytes(data))
        _raw, block_pos, block_len = self.info['blocks'][-1]
        variants = {
            'payload-block': block_pos + block_len // 2,   # a compressed block: caught by the block hash
            'app-section': app_offset + 40,                # inside the UI/config zip: caught by its hash
        }
        for label, pos in variants.items():
            if pos is None:
                continue
            bad = bytearray(data)
            bad[pos] ^= 0xFF
            bad_path = self.root / f'corrupt-{label}.exe'
            bad_path.write_bytes(bad)
            before = _snapshot(self.install_dir)
            code, _ = self.run(bad_path, [], f'corrupt-{label}-upgrade')
            if code != 2:
                problems.append(f'{label}: expected exit code 2, got {code}')
            if _snapshot(self.install_dir) != before:
                problems.append(f'{label}: the install folder was changed')
            fresh = self.root / f'Fresh-{label}'
            code, _ = self.run(bad_path, [f'/D={fresh}'], f'corrupt-{label}-fresh')
            if code != 2:
                problems.append(f'{label} (fresh): expected exit code 2, got {code}')
            if fresh.exists() and any(fresh.iterdir()):
                problems.append(f'{label} (fresh): files were written to {fresh.name}')
        detail = 'damaged payload block and damaged APP section both exit 2 without touching any folder'
        return self.add('corrupt', not problems, '; '.join(problems) if problems else detail, t)

    def check_uninstall(self):
        t = time.time()
        self.plant_user_data()
        uninstaller = self.install_dir / 'Uninstall.exe'
        code, log = self.run(uninstaller, [], 'uninstall')
        problems = []
        if code != 0:
            problems.append(f'exit code {code}; log tail:\n{_tail(log)}')
        self.wait_gone(uninstaller)
        left = [rel for rel in self.expected if (self.install_dir / rel).exists()
                and not any(rel.replace('/', '\\').lower().startswith(u.lower()) for u in self.planted)]
        if left:
            problems.append(f'program files left behind: {left[:5]}')
        if uninstaller.exists():
            problems.append('Uninstall.exe was not removed')
        problems += self.user_data_problems()
        if self.reg_value(self.app['id'], 'InstallDir'):
            problems.append('registry key still there')
        for lnk in self.shortcut_paths():
            if lnk.exists():
                problems.append(f'shortcut left: {lnk.name}')
        if not self.planted and self.install_dir.exists() and not self.wait_gone(self.install_dir, 5):
            problems.append('install folder not removed although there is no user data')
        detail = f'program files, registry and shortcuts removed; {len(self.planted)} user data item(s) kept' \
            if self.planted else 'program files, registry, shortcuts and the folder removed'
        return self.add('uninstall', not problems, '; '.join(problems) if problems else detail, t, exit_code=code)

    def check_uninstall_remove_data(self):
        t = time.time()
        code, log = self.run(self.installer, [], 'reinstall')
        if code != 0:
            return self.add('uninstall-remove-data', False, f'reinstall failed with exit code {code}', t)
        self.plant_user_data()
        uninstaller = self.install_dir / 'Uninstall.exe'
        code, log = self.run(uninstaller, ['--remove-data'], 'uninstall-remove-data')
        problems = []
        if code != 0:
            problems.append(f'exit code {code}; log tail:\n{_tail(log)}')
        if not self.wait_gone(self.install_dir):
            problems.append(f'install folder still exists: {[p.name for p in self.install_dir.iterdir()][:5]}')
        return self.add('uninstall-remove-data', not problems, '; '.join(problems) if problems else
                        'everything removed, including user data', t, exit_code=code)

    def cleanup_registry(self):
        root = self.registry_root()
        if not root or 'GanlanSetupSandbox' not in root:
            return
        import winreg

        def delete_tree(key, sub):
            try:
                with winreg.OpenKey(key, sub, 0, winreg.KEY_ALL_ACCESS) as k:
                    while True:
                        try:
                            child = winreg.EnumKey(k, 0)
                        except OSError:
                            break
                        delete_tree(k, child)
                winreg.DeleteKey(key, sub)
            except OSError:
                pass
        delete_tree(winreg.HKEY_CURRENT_USER, root)


def run(config: str | None, installer: str | None = None, keep: bool = False, skip: set[str] | None = None,
        timeout: int = 300, log=None) -> dict:
    log = log or (lambda _m: None)
    skip = skip or set()
    unknown = skip - set(CHECKS)
    if unknown:
        from .cli import UsageError
        raise UsageError(f'unknown check(s) in --skip: {", ".join(sorted(unknown))}; known: {", ".join(CHECKS)}')
    started = time.time()
    root = Path(tempfile.mkdtemp(prefix='gstest-')).resolve()
    build_result = None
    if installer:
        exe = Path(installer).resolve()
        if not exe.is_file():
            from .cli import UsageError
            raise UsageError(f'installer not found: {installer}')
    else:
        from . import build
        log('building the installer for the test …')
        build_result = build.build(config or 'setup.json', out=str(root / 'installer.exe'), log=log)
        exe = Path(build_result['output'])
    log(f'sandbox: {root}')
    r = Runner(exe, root, timeout, log)
    try:
        order = [
            ('verify', r.check_verify), ('install', r.check_install), ('window', r.check_window),
            ('upgrade', r.check_upgrade),
            ('locked', r.check_locked), ('corrupt', r.check_corrupt), ('uninstall', r.check_uninstall),
            ('uninstall-remove-data', r.check_uninstall_remove_data),
        ]
        broken = None
        for name, fn in order:
            if name in skip:
                r.skip(name, 'skipped by --skip')
                continue
            if broken and name != 'verify':
                r.checks.append({'name': name, 'ok': False, 'skipped': True, 'detail': f'not run because "{broken}" failed', 'seconds': 0})
                continue
            try:
                ok = fn()
            except Exception as e:   # noqa: BLE001 - report, don't crash
                ok = r.add(name, False, f'{type(e).__name__}: {e}', time.time())
            if not ok and name in ('verify', 'install'):
                broken = name
    finally:
        r.cleanup_registry()
        if not keep:
            shutil.rmtree(root, ignore_errors=True)
    ok = all(c['ok'] for c in r.checks)
    return {
        'ok': ok,
        'installer': str(exe) if keep or installer else None,
        'app': {k: r.app.get(k) for k in ('id', 'name', 'version')},
        'sandbox': str(root) if keep else None,
        'checks': r.checks,
        'passed': sum(1 for c in r.checks if c['ok'] and not c.get('skipped')),
        'failed': sum(1 for c in r.checks if not c['ok']),
        'skipped': sum(1 for c in r.checks if c.get('skipped')),
        'build': build_result,
        'seconds': round(time.time() - started, 2),
    }


def real_screenshots(config: str | None, out: Path, installer: str | None = None, lang: str | None = None,
                     log=None) -> dict:
    """`preview --real`: the real stub renders its page off-screen (no window is shown) → installer.png, uninstaller.png."""
    from .cli import MissingPrerequisite, UsageError
    log = log or (lambda _m: None)
    if not webview2_installed():
        raise MissingPrerequisite('the WebView2 Runtime is needed for --real screenshots')
    root = Path(tempfile.mkdtemp(prefix='gsshot-')).resolve()
    try:
        if installer:
            exe = Path(installer).resolve()
            if not exe.is_file():
                raise UsageError(f'installer not found: {installer}')
        else:
            from . import build
            exe = Path(build.build(config or 'setup.json', out=str(root / 'installer.exe'), log=log)['output'])
        r = Runner(exe, root, 120, log)
        out = Path(out).resolve()
        out.mkdir(parents=True, exist_ok=True)
        args = ['--lang', lang] if lang else []
        shots, problems = [], []
        code, ok = capture(exe, out / 'real-installer.png', r.env, args)
        (shots if ok else problems).append(str(out / 'real-installer.png') if ok else f'installer: exit {code}')
        code, _ = r.run(exe, [], 'install')
        if code == 0:
            code, ok = capture(r.install_dir / 'Uninstall.exe', out / 'real-uninstaller.png', r.env, args, wait_for_file=True)
            (shots if ok else problems).append(str(out / 'real-uninstaller.png') if ok else f'uninstaller: exit {code}')
        else:
            problems.append(f'silent install for the uninstaller picture failed (exit {code})')
        r.cleanup_registry()
    finally:
        time.sleep(0.5)
        shutil.rmtree(root, ignore_errors=True)
    for s in shots:
        log(f'  {s}')
    return {'ok': not problems, 'screenshots': [{'step': Path(s).stem, 'path': s} for s in shots],
            'errors': problems, 'note': 'rendered by the real stub off-screen; theme/lang are the ones baked into the installer'}

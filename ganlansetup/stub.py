"""Find the prebuilt stub, or compile it from ganlansetup/stub/src with the .NET SDK."""
from __future__ import annotations

import hashlib
import os
import shutil
import subprocess
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
STUB_DIR = HERE / 'stub'
PREBUILT = STUB_DIR / 'GanlanSetupStub.exe'
SOURCE = STUB_DIR / 'src'
PROJECT = SOURCE / 'GanlanSetupStub.csproj'
THIRD_PARTY = STUB_DIR / 'third_party'


class StubError(Exception):
    pass


def source_hash() -> str:
    h = hashlib.sha256()
    for p in sorted(SOURCE.rglob('*')):
        if p.is_file() and 'bin' not in p.parts and 'obj' not in p.parts:
            h.update(p.relative_to(SOURCE).as_posix().encode())
            h.update(p.read_bytes())
    return h.hexdigest()[:16]


def cache_dir() -> Path:
    base = os.environ.get('LOCALAPPDATA') or tempfile.gettempdir()
    return Path(base) / 'GanlanSetup' / 'stub-cache'


def compile_stub(out: Path | None = None, log=None) -> Path:
    """dotnet build the stub. Returns the path of the built exe (also copied to `out` if given)."""
    dotnet = shutil.which('dotnet')
    if not dotnet:
        raise StubError('the .NET SDK (dotnet) is needed to compile the stub: https://dotnet.microsoft.com/download')
    build_dir = cache_dir() / source_hash()
    obj_dir = cache_dir() / 'obj'
    env = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT='1', DOTNET_NOLOGO='1')
    cmd = [dotnet, 'build', str(PROJECT), '-c', 'Release', '-nologo', '-v', 'q', '-o', str(build_dir),
           f'-p:BaseIntermediateOutputPath={obj_dir}\\', f'-p:MSBuildProjectExtensionsPath={obj_dir}\\']
    if log:
        log('compiling the stub: ' + ' '.join(cmd[1:3]))
    result = subprocess.run(cmd, cwd=SOURCE, env=env, capture_output=True, text=True, encoding='utf-8', errors='replace')
    exe = build_dir / 'GanlanSetupStub.exe'
    if result.returncode != 0 or not exe.is_file():
        tail = '\n'.join((result.stdout + result.stderr).strip().splitlines()[-30:])
        raise StubError(f'dotnet build failed:\n{tail}')
    if out:
        Path(out).parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(exe, out)
    return exe


def find_stub(explicit: str | Path | None = None, rebuild: bool = False, log=None) -> Path:
    """The stub to use: --stub path > --rebuild-stub > prebuilt in the package > compile."""
    if explicit:
        p = Path(explicit)
        if not p.is_file():
            raise StubError(f'stub not found: {p}')
        return p
    if rebuild:
        return compile_stub(log=log)
    if PREBUILT.is_file():
        return PREBUILT
    return compile_stub(log=log)

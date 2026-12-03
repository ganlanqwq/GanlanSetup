"""setup.json + app folder → one installer exe."""
from __future__ import annotations

import io
import json
import shutil
import tempfile
import time
import zipfile
from pathlib import Path

from . import __version__, config as config_mod, pack, resources, stub as stub_mod

HERE = Path(__file__).resolve().parent
UI_DIR = HERE / 'ui'
I18N_DIR = HERE / 'i18n'
UI_SKIP = {'demo-init.json'}


def _read_json(path: Path) -> dict:
    return json.loads(path.read_text(encoding='utf-8-sig')) if path.is_file() else {}


def strings_for(project: config_mod.Project) -> dict:
    """{lang: {key: text}}: built-in shell + UI strings, the user's ui.text, and app.name per language."""
    base_en = {**_read_json(I18N_DIR / 'en.shell.json'), **_read_json(I18N_DIR / 'en.ui.json')}
    table = {}
    for lang in project.runtime['ui']['languages']:
        merged = dict(base_en)
        merged.update(_read_json(I18N_DIR / f'{lang}.shell.json'))
        merged.update(_read_json(I18N_DIR / f'{lang}.ui.json'))
        merged.update(project.text.get(lang, {}))
        merged['app.name'] = project.names.get(lang, project.runtime['app']['name'])
        table[lang] = merged
    return table


def ui_files(project: config_mod.Project | None) -> dict[str, bytes | Path]:
    """Everything served to the web UI: {path below ui/: file or bytes}."""
    files: dict[str, bytes | Path] = {}

    def add_tree(root: Path):
        for p in sorted(root.rglob('*')):
            rel = p.relative_to(root).as_posix()
            if p.is_file() and not any(part.startswith(('.', '_')) for part in p.relative_to(root).parts) and rel not in UI_SKIP:
                files[rel] = p

    add_tree(UI_DIR)
    for name in ('WebView2-LICENSE.txt', 'WebView2-NOTICE.txt'):
        p = stub_mod.THIRD_PARTY / name
        if p.is_file():
            files[f'third_party/{name}'] = p
    if project is None:
        return files
    if project.custom_ui:
        add_tree(project.custom_ui)
    if project.css:
        main = files.get('setup.css')
        base_css = main.read_bytes() if isinstance(main, Path) else (main or b'')
        files['setup.css'] = base_css + b'\n/* ---- ui.css from setup.json ---- */\n' + project.css.read_bytes()
    if project.license:
        files['license.txt'] = project.license
    for key, local in project.images.items():
        files[project.runtime['ui'][key]] = local
    return files


def app_zip(project: config_mod.Project) -> bytes:
    out = io.BytesIO()
    with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        zf.writestr('setup.json', json.dumps(project.runtime, ensure_ascii=False, indent=1))
        zf.writestr('strings.json', json.dumps(strings_for(project), ensure_ascii=False))
        for rel, src in sorted(ui_files(project).items()):
            data = src.read_bytes() if isinstance(src, Path) else src
            # images and videos are already compressed
            kind = zipfile.ZIP_STORED if rel.rsplit('.', 1)[-1].lower() in ('png', 'jpg', 'jpeg', 'gif', 'webp', 'mp4', 'webm', 'avif') else zipfile.ZIP_DEFLATED
            zf.writestr(zipfile.ZipInfo('ui/' + rel, date_time=(2020, 1, 1, 0, 0, 0)), data, compress_type=kind)
    return out.getvalue()


def prepare_stub(project: config_mod.Project, stub: Path, work: Path) -> Path:
    """Copy of the stub with the app's icon and version information."""
    target = work / 'stub.exe'
    shutil.copy2(stub, target)
    app = project.runtime['app']
    fields = {
        'CompanyName': app['publisher'],
        'FileDescription': f"{app['name']} Setup",
        'FileVersion': app['version'],
        'InternalName': f"{app['id']}-Setup",
        'LegalCopyright': f"© {app['publisher']}" if app['publisher'] else '',
        'OriginalFilename': project.output.name,
        'ProductName': app['name'],
        'ProductVersion': app['version'],
        'Comments': f'Built with GanlanSetup {__version__}',
    }
    resources.update(target, project.exe_icon, fields, app['version'])
    return target


def build(config_path: str | Path, out: str | Path | None = None, version: str | None = None,
          stub: str | Path | None = None, rebuild_stub: bool = False, block_size: int = pack.DEFAULT_BLOCK_SIZE,
          log=None) -> dict:
    """Build the installer. Returns a JSON-able summary. Raises ConfigError / StubError / PackageError / OSError."""
    log = log or (lambda _m: None)
    started = time.time()
    project = config_mod.load(config_path, version_override=version, output_override=out)
    for w in project.warnings:
        log('warning: ' + w)
    app = project.runtime['app']
    log(f"{app['name']} {app['version']} ({app['id']})")
    stub_path = stub_mod.find_stub(stub, rebuild_stub, log)

    with tempfile.TemporaryDirectory(prefix='ganlansetup-') as tmp:
        custom_stub = prepare_stub(project, stub_path, Path(tmp))
        bundle = app_zip(project)
        log(f'compressing {project.source} …')
        last = [0.0]

        def progress(done, total):
            now = time.time()
            if now - last[0] > 2 or done == total:
                last[0] = now
                log(f'  {done / 2**20:.0f} / {total / 2**20:.0f} MB')

        header, blocks, stats = pack.compress_payload(project.source, app['version'], block_size, progress=progress)
        written = pack.write_installer(custom_stub, bundle, header, blocks, project.output)

    result = {
        'ok': True,
        'output': written['path'],
        'size': written['size'],
        'sha256': written['sha256'],
        'app': {'id': app['id'], 'name': app['name'], 'version': app['version']},
        'files': stats['files'],
        'raw_bytes': stats['raw_bytes'],
        'payload_bytes': stats['compressed_bytes'],
        'ratio': round(stats['compressed_bytes'] / stats['raw_bytes'], 4) if stats['raw_bytes'] else 0,
        'blocks': stats['blocks'],
        'stub': str(stub_path),
        'stub_bytes': written['stub_bytes'],
        'ui_bytes': written['app_bytes'],
        'seconds': round(time.time() - started, 2),
        'warnings': project.warnings,
    }
    log(f"done: {written['path']} ({written['size'] / 2**20:.1f} MB, {result['seconds']} s)")
    return result


def verify(installer: str | Path, deep: bool = False, extract_to: str | Path | None = None) -> dict:
    """Check every checksum; with deep=True also decompress everything (to extract_to or a temp folder)."""
    started = time.time()
    info = pack.read_installer(Path(installer))
    cfg = info['config']
    result = {
        'ok': True,
        'path': info['path'],
        'kind': info['kind'],
        'size': info['size'],
        'app': {k: cfg.get('app', {}).get(k) for k in ('id', 'name', 'version', 'exe')},
        'scope': cfg.get('install', {}).get('scope'),
        'languages': info['languages'],
        'ui_files': len(info['ui_files']),
        'signed': info['signed'],
        'checks': ['trailer', 'app-section-sha256'],
    }
    if info['kind'] == 'installer':
        result.update({
            'version': info['version'],
            'files': len(info['files']),
            'raw_bytes': info['raw_bytes'],
            'payload_bytes': info['payload_bytes'],
            'blocks': len(info['blocks']),
        })
        result['checks'] += ['payload-header-sha256', 'block-sha256']
        exe = cfg.get('app', {}).get('exe', '').replace('\\', '/').lower()
        if exe and exe not in {f[0].lower() for f in info['files']}:
            result['ok'] = False
            result['error'] = f'the main exe {exe} is not in the payload'
        if deep:
            if extract_to:
                dest = Path(extract_to)
                dest.mkdir(parents=True, exist_ok=True)
                pack.extract_payload(Path(installer), dest, info)
                result['extracted_to'] = str(dest.resolve())
            else:
                with tempfile.TemporaryDirectory(prefix='ganlansetup-verify-') as tmp:
                    pack.extract_payload(Path(installer), Path(tmp), info)
            result['checks'].append('decompress-all')
    result['seconds'] = round(time.time() - started, 2)
    return result

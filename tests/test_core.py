"""Fast tests of the Python side (no installer is run). `python -m pytest tests`"""
import json
import shutil
import struct
import sys
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from ganlansetup import build, config, pack, resources  # noqa: E402
from ganlansetup.cli import main  # noqa: E402

EXAMPLE = ROOT / 'examples' / 'hello-app'
windows = pytest.mark.skipif(sys.platform != 'win32', reason='needs Windows (cabinet.dll)')


def test_example_config_normalizes():
    p = config.load(EXAMPLE / 'setup.json')
    rt = p.runtime
    assert rt['app']['id'] == 'HelloApp'
    assert rt['app']['name'] == 'Hello App'
    assert rt['install']['defaultDir'] == '{LocalAppData}\\Programs\\Hello App'
    assert rt['ui']['license'] is True
    assert rt['ui']['icon'] == 'assets/icon.png'
    assert rt['userData'][0]['path'] == 'settings.json'
    assert p.names['zh-CN'] == '你好应用'


def test_bad_config_lists_every_problem(tmp_path):
    (tmp_path / 'app').mkdir()
    (tmp_path / 'setup.json').write_text(json.dumps({
        'app': {'id': 'bad id!', 'name': 'X', 'version': '1.0', 'exe': '../x.exe', 'colour': 1},
        'source': 'app',
        'install': {'scope': 'everyone'},
    }))
    with pytest.raises(config.ConfigError) as e:
        config.load(tmp_path / 'setup.json')
    paths = {d['path'] for d in e.value.errors}
    assert {'app.id', 'app.exe', 'app.colour', 'install.scope', 'source'} <= paths


def test_cli_json_config_error(tmp_path, capsys):
    (tmp_path / 'setup.json').write_text('{"app": {}}')
    code = main(['build', str(tmp_path / 'setup.json'), '--json'])
    out = json.loads(capsys.readouterr().out)
    assert code == 2 and out['ok'] is False and out['error']['type'] == 'config'


def _fake_stub(tmp_path) -> Path:
    stub = tmp_path / 'stub.exe'
    shutil.copy2(EXAMPLE / 'app' / 'HelloApp.exe', stub)   # any PE works for format tests
    return stub


@windows
def test_pack_roundtrip_and_corruption(tmp_path):
    project = config.load(EXAMPLE / 'setup.json')
    header, blocks, stats = pack.compress_payload(project.source, '1.0.0', block_size=8 * 1024)
    out = tmp_path / 'setup.exe'
    pack.write_installer(_fake_stub(tmp_path), build.app_zip(project), header, blocks, out)
    info = pack.read_installer(out)
    assert info['kind'] == 'installer' and info['config']['app']['id'] == 'HelloApp'
    assert {'en', 'zh-CN'} <= set(info['languages'])
    assert 'setup.html' in info['ui_files'] and 'license.txt' in info['ui_files']
    dest = tmp_path / 'x'
    pack.extract_payload(out, dest)
    for p in project.source.rglob('*'):
        if p.is_file():
            assert (dest / p.relative_to(project.source)).read_bytes() == p.read_bytes()

    data = bytearray(out.read_bytes())
    _raw, pos, length = info['blocks'][-1]
    data[pos + length // 2] ^= 0xFF
    bad = tmp_path / 'bad.exe'
    bad.write_bytes(data)
    with pytest.raises(pack.PackageError, match='block'):
        pack.read_installer(bad)


@windows
def test_uninstaller_has_no_payload(tmp_path):
    project = config.load(EXAMPLE / 'setup.json')
    out = tmp_path / 'u.exe'
    pack.write_installer(_fake_stub(tmp_path), build.app_zip(project), None, [], out)
    assert pack.read_installer(out)['kind'] == 'uninstaller'


@windows
def test_trailer_found_before_a_certificate_table(tmp_path):
    project = config.load(EXAMPLE / 'setup.json')
    header, blocks, _ = pack.compress_payload(project.source, '1.0.0')
    out = tmp_path / 'signed.exe'
    pack.write_installer(_fake_stub(tmp_path), build.app_zip(project), header, blocks, out)
    data = bytearray(out.read_bytes())
    data += b'\0' * ((8 - len(data) % 8) % 8)          # signtool aligns the table to 8 bytes
    cert_offset = len(data)
    cert = struct.pack('<IHH', 16, 0x0200, 0x0002) + b'\0' * 8
    data += cert
    pe = struct.unpack_from('<I', data, 0x3C)[0]
    magic = struct.unpack_from('<H', data, pe + 24)[0]
    sec = pe + 24 + (96 if magic == 0x10B else 112) + 4 * 8
    struct.pack_into('<II', data, sec, cert_offset, len(cert))
    out.write_bytes(data)
    info = pack.read_installer(out)
    assert info['signed'] and info['kind'] == 'installer'


@windows
def test_icon_and_version_resources(tmp_path):
    exe = _fake_stub(tmp_path)
    resources.update(exe, EXAMPLE / 'assets' / 'icon.png', {'ProductName': 'Test', 'FileDescription': 'Test Setup'}, '2.3.4')
    assert config.exe_version(exe) == '2.3.4'


def test_every_language_has_every_string():
    i18n = ROOT / 'ganlansetup' / 'i18n'
    for part in ('ui', 'shell'):
        en = json.loads((i18n / f'en.{part}.json').read_text(encoding='utf-8'))
        for lang in config.BUILTIN_LANGUAGES:
            table = json.loads((i18n / f'{lang}.{part}.json').read_text(encoding='utf-8'))
            assert set(table) == set(en), f'{lang}.{part}.json: missing {set(en) - set(table)}, extra {set(table) - set(en)}'
            for key, text in table.items():
                import re
                # a translation may use the always-available {app} even where English does not
                assert set(re.findall(r'\{(\w+)\}', text)) <= set(re.findall(r'\{(\w+)\}', en[key])) | {'app'}, f'{lang}.{part}: {key}'


def test_ui_files_and_preview_init():
    from ganlansetup import preview
    p = config.load(EXAMPLE / 'setup.json')
    files = build.ui_files(p)
    assert {'setup.html', 'setup.css', 'setup.js', 'license.txt', 'assets/icon.png', 'assets/animation.svg'} <= set(files)
    init = preview.demo_init(p, 'zh-CN')
    assert init['strings']['app.name'] == '你好应用' and 'you' in init['dir']

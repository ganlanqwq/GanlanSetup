"""Change the icon and the version information of the stub exe (Win32 UpdateResource).

Done on a copy of the bare stub, before anything is appended (EndUpdateResource rewrites the PE
and would drop appended data).
"""
from __future__ import annotations

import ctypes
import io
import re
import struct
import sys
from ctypes import wintypes
from pathlib import Path

RT_ICON = 3
RT_GROUP_ICON = 14
RT_VERSION = 16
LOAD_LIBRARY_AS_DATAFILE = 0x2
LANG_NEUTRAL = 0


def _k32():
    k = ctypes.WinDLL('kernel32', use_last_error=True)
    k.BeginUpdateResourceW.argtypes = [wintypes.LPCWSTR, wintypes.BOOL]
    k.BeginUpdateResourceW.restype = wintypes.HANDLE
    k.UpdateResourceW.argtypes = [wintypes.HANDLE, ctypes.c_void_p, ctypes.c_void_p, wintypes.WORD, ctypes.c_void_p, wintypes.DWORD]
    k.UpdateResourceW.restype = wintypes.BOOL
    k.EndUpdateResourceW.argtypes = [wintypes.HANDLE, wintypes.BOOL]
    k.EndUpdateResourceW.restype = wintypes.BOOL
    k.LoadLibraryExW.argtypes = [wintypes.LPCWSTR, wintypes.HANDLE, wintypes.DWORD]
    k.LoadLibraryExW.restype = wintypes.HMODULE
    k.FreeLibrary.argtypes = [wintypes.HMODULE]
    return k


def _existing(path: Path, rtype: int) -> list[tuple[int, int]]:
    """[(resource id, language)] of one type, so the old ones can be removed."""
    k = _k32()
    found: list[tuple[int, int]] = []
    module = k.LoadLibraryExW(str(path), None, LOAD_LIBRARY_AS_DATAFILE)
    if not module:
        return found
    NAMEPROC = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HMODULE, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p)
    LANGPROC = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HMODULE, ctypes.c_void_p, ctypes.c_void_p, wintypes.WORD, ctypes.c_void_p)
    k.EnumResourceNamesW.argtypes = [wintypes.HMODULE, ctypes.c_void_p, NAMEPROC, ctypes.c_void_p]
    k.EnumResourceLanguagesW.argtypes = [wintypes.HMODULE, ctypes.c_void_p, ctypes.c_void_p, LANGPROC, ctypes.c_void_p]
    try:
        names: list[int] = []

        def on_name(_m, _t, name, _p):
            if name is not None and name < 0x10000:   # integer ids only (stubs never use string names)
                names.append(name)
            return True

        name_cb = NAMEPROC(on_name)
        k.EnumResourceNamesW(module, rtype, name_cb, None)
        for name in names:
            def on_lang(_m, _t, _n, lang, _p, name=name):
                found.append((name, lang))
                return True
            lang_cb = LANGPROC(on_lang)
            k.EnumResourceLanguagesW(module, rtype, name, lang_cb, None)
    finally:
        k.FreeLibrary(module)
    return found


def _icon_images(ico: bytes) -> list[tuple[bytes, bytes]]:
    """[(GRPICONDIRENTRY without id (12 bytes), image bytes)] from an .ico file."""
    reserved, kind, count = struct.unpack_from('<HHH', ico, 0)
    if reserved != 0 or kind != 1 or count == 0:
        raise ValueError('not a valid .ico file')
    images = []
    for i in range(count):
        w, h, colors, res, planes, bits, size, offset = struct.unpack_from('<BBBBHHII', ico, 6 + 16 * i)
        data = ico[offset:offset + size]
        if len(data) != size:
            raise ValueError('truncated .ico file')
        images.append((struct.pack('<BBBBHHI', w, h, colors, res, planes, bits, size), data))
    return images


def png_to_ico(png: Path) -> bytes:
    """Make a multi-size .ico from a square-ish PNG (needs Pillow)."""
    try:
        from PIL import Image
    except ImportError:
        raise RuntimeError('converting a .png to the exe icon needs Pillow (pip install pillow), or give an .ico') from None
    img = Image.open(png).convert('RGBA')
    side = max(img.size)
    canvas = Image.new('RGBA', (side, side), (0, 0, 0, 0))
    canvas.paste(img, ((side - img.width) // 2, (side - img.height) // 2))
    out = io.BytesIO()
    canvas.save(out, format='ICO', sizes=[(s, s) for s in (16, 24, 32, 48, 64, 128, 256) if s <= max(side, 16)])
    return out.getvalue()


def _version_numbers(version: str) -> list[int]:
    nums = [int(n) for n in re.findall(r'\d+', version.split('-')[0].split('+')[0])[:4]]
    nums = [min(n, 0xFFFF) for n in nums] + [0] * (4 - len(nums))
    return nums[:4]


def _pad4(b: bytes) -> bytes:
    return b + b'\0' * ((4 - len(b) % 4) % 4)


def _node(key: str, value: bytes = b'', children: list[bytes] = (), wtype: int = 0, value_len: int | None = None) -> bytes:
    head = struct.pack('<HH', value_len if value_len is not None else len(value), wtype) + (key + '\0').encode('utf-16-le')
    data = _pad4(b'\0\0' + head) + value
    for i, child in enumerate(children):
        data = _pad4(data) + child
    data = bytearray(data)
    struct.pack_into('<H', data, 0, len(data))
    return bytes(data)


def version_info(fields: dict[str, str], version: str) -> bytes:
    """A VS_VERSIONINFO resource (language neutral, Unicode)."""
    v = _version_numbers(version)
    ms, ls = (v[0] << 16) | v[1], (v[2] << 16) | v[3]
    fixed = struct.pack('<13I', 0xFEEF04BD, 0x00010000, ms, ls, ms, ls, 0x3F, 0, 0x00040004, 1, 0, 0, 0)
    strings = [
        _node(k, (val + '\0').encode('utf-16-le'), wtype=1, value_len=len(val) + 1)
        for k, val in fields.items() if val
    ]
    table = _node('000004b0', children=strings, wtype=1)
    string_info = _node('StringFileInfo', children=[table], wtype=1)
    var = _node('Translation', struct.pack('<HH', 0x0000, 0x04B0), wtype=0)
    var_info = _node('VarFileInfo', children=[var], wtype=1)
    return _node('VS_VERSION_INFO', fixed, [string_info, var_info], wtype=0)


def update(exe: Path, icon: Path | None, fields: dict[str, str] | None, version: str | None):
    """Replace the icon (from .ico or .png) and/or the version information of exe, in place."""
    if sys.platform != 'win32':
        raise OSError('changing exe resources needs Windows')
    exe = Path(exe)
    ico_images = None
    if icon is not None:
        ico = png_to_ico(icon) if icon.suffix.lower() == '.png' else icon.read_bytes()
        ico_images = _icon_images(ico)
    old_icons = _existing(exe, RT_ICON) if ico_images else []
    old_groups = _existing(exe, RT_GROUP_ICON) if ico_images else []
    old_versions = _existing(exe, RT_VERSION) if fields else []

    k = _k32()
    h = k.BeginUpdateResourceW(str(exe), False)
    if not h:
        raise ctypes.WinError(ctypes.get_last_error())
    ok = False
    try:
        def put(rtype, rid, lang, data: bytes | None):
            buf = ctypes.create_string_buffer(data, len(data)) if data else None
            if not k.UpdateResourceW(h, rtype, rid, lang, buf, len(data) if data else 0):
                raise ctypes.WinError(ctypes.get_last_error())

        if ico_images:
            for rid, lang in old_icons:
                put(RT_ICON, rid, lang, None)
            for rid, lang in old_groups:
                put(RT_GROUP_ICON, rid, lang, None)
            group = struct.pack('<HHH', 0, 1, len(ico_images))
            for i, (entry, data) in enumerate(ico_images, start=1):
                put(RT_ICON, i, LANG_NEUTRAL, data)
                group += entry + struct.pack('<H', i)
            group_id = old_groups[0][0] if old_groups else 32512
            put(RT_GROUP_ICON, group_id, LANG_NEUTRAL, group)
        if fields:
            for rid, lang in old_versions:
                put(RT_VERSION, rid, lang, None)
            put(RT_VERSION, 1, LANG_NEUTRAL, version_info(fields, version or '0.0.0'))
        ok = True
    finally:
        if not k.EndUpdateResourceW(h, not ok) and ok:
            raise ctypes.WinError(ctypes.get_last_error())

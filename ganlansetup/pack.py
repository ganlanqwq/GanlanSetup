"""Installer file format: write, read and verify (see docs/format.md).

installer.exe = [stub PE] [APP section] [PAYLOAD section] [trailer]

Compression is Windows' built-in LZMS (cabinet.dll, Compression API), so this module only
works on Windows for compressing/decompressing; reading headers and checking hashes works anywhere.
"""
from __future__ import annotations

import ctypes
import hashlib
import io
import json
import os
import struct
import sys
import threading
import time
import zipfile
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from typing import Callable, Iterable

TRAILER_MAGIC = b'GSETUP02'
APP_MAGIC = b'GSAPP001'
PAYLOAD_MAGIC = b'GSPKG001'
TRAILER_SIZE = 24
DEFAULT_BLOCK_SIZE = 64 * 1024 * 1024


class PackageError(Exception):
    """The file is not a GanlanSetup installer, or it is damaged."""


# ---------------------------------------------------------------- LZMS (cabinet.dll)

COMPRESS_ALGORITHM_LZMS = 5
COMPRESS_INFORMATION_CLASS_BLOCK_SIZE = 1
_cabinet = None
_cab_lock = threading.Lock()


def _cab():
    global _cabinet
    if sys.platform != 'win32':
        raise OSError('LZMS compression needs Windows (cabinet.dll)')
    with _cab_lock:
        if _cabinet is None:
            from ctypes import wintypes
            cab = ctypes.WinDLL('cabinet.dll', use_last_error=True)
            handle = ctypes.c_void_p
            size = ctypes.c_size_t
            cab.CreateCompressor.argtypes = [wintypes.DWORD, ctypes.c_void_p, ctypes.POINTER(handle)]
            cab.SetCompressorInformation.argtypes = [handle, ctypes.c_int, ctypes.c_void_p, size]
            cab.Compress.argtypes = [handle, ctypes.c_void_p, size, ctypes.c_void_p, size, ctypes.POINTER(size)]
            cab.CloseCompressor.argtypes = [handle]
            cab.CreateDecompressor.argtypes = [wintypes.DWORD, ctypes.c_void_p, ctypes.POINTER(handle)]
            cab.Decompress.argtypes = [handle, ctypes.c_void_p, size, ctypes.c_void_p, size, ctypes.POINTER(size)]
            cab.CloseDecompressor.argtypes = [handle]
            _cabinet = cab
    return _cabinet


def lzms_compress(data: bytes) -> bytes:
    """Compress one block in one go (LZMS block size = this block: smaller output than the default)."""
    from ctypes import wintypes
    cab = _cab()
    h = ctypes.c_void_p()
    if not cab.CreateCompressor(COMPRESS_ALGORITHM_LZMS, None, ctypes.byref(h)):
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        block = wintypes.DWORD(max(len(data), 1 << 20))
        if not cab.SetCompressorInformation(h, COMPRESS_INFORMATION_CLASS_BLOCK_SIZE, ctypes.byref(block), 4):
            raise ctypes.WinError(ctypes.get_last_error())
        capacity = len(data) + len(data) // 8 + (1 << 20)
        out = ctypes.create_string_buffer(capacity)
        n = ctypes.c_size_t()
        if not cab.Compress(h, data, len(data), out, capacity, ctypes.byref(n)):
            raise ctypes.WinError(ctypes.get_last_error())
        return out.raw[:n.value]
    finally:
        cab.CloseCompressor(h)


def lzms_decompress(data: bytes, size: int) -> bytes:
    cab = _cab()
    h = ctypes.c_void_p()
    if not cab.CreateDecompressor(COMPRESS_ALGORITHM_LZMS, None, ctypes.byref(h)):
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        out = ctypes.create_string_buffer(max(size, 1))
        n = ctypes.c_size_t()
        if not cab.Decompress(h, data, len(data), out, size, ctypes.byref(n)) or n.value != size:
            raise PackageError('a block does not decompress to its recorded size')
        return out.raw[:size]
    finally:
        cab.CloseDecompressor(h)


# ---------------------------------------------------------------- payload

def _filetime(ns: int) -> int:
    return ns // 100 + 116444736000000000


def collect_files(source: Path) -> list[tuple[str, int, int]]:
    """[(relative path with '/', size, mtime as FILETIME)], sorted by lower-cased path."""
    files = []
    for path in source.rglob('*'):
        if path.is_file():
            st = path.stat()
            files.append((path.relative_to(source).as_posix(), st.st_size, _filetime(st.st_mtime_ns)))
    files.sort(key=lambda f: f[0].lower())
    return files


def _raw_blocks(source: Path, files, block_size: int):
    buf = bytearray()
    for rel, _size, _mtime in files:
        with open(source / rel, 'rb') as f:
            while chunk := f.read(4 << 20):
                buf += chunk
                while len(buf) >= block_size:
                    yield bytes(buf[:block_size])
                    del buf[:block_size]
    if buf:
        yield bytes(buf)


def _text(out: io.BytesIO, value: str):
    data = value.encode('utf-8')
    if len(data) > 0xFFFF:
        raise ValueError(f'string too long for the header: {value[:60]}…')
    out.write(struct.pack('<H', len(data)))
    out.write(data)


def _payload_header(version: str, total: int, block_size: int, files, blocks) -> bytes:
    out = io.BytesIO()
    _text(out, version)
    out.write(struct.pack('<qi', total, block_size))
    out.write(struct.pack('<i', len(files)))
    for rel, size, mtime in files:
        _text(out, rel)
        out.write(struct.pack('<qq', size, mtime))
    out.write(struct.pack('<i', len(blocks)))
    for raw_length, compressed in blocks:
        out.write(struct.pack('<ii', raw_length, len(compressed)))
        out.write(hashlib.sha256(compressed).digest())
    return out.getvalue()


def compress_payload(source: Path, version: str, block_size: int = DEFAULT_BLOCK_SIZE,
                     workers: int | None = None, progress: Callable[[int, int], None] | None = None) -> tuple[bytes, list, dict]:
    """Compress a folder. Returns (header bytes, [(raw length, compressed bytes)], stats)."""
    files = collect_files(source)
    total = sum(size for _, size, _ in files)
    workers = workers or max(1, min(8, os.cpu_count() or 2))
    gate = threading.BoundedSemaphore(workers + 2)   # raw blocks held in memory at once
    done_bytes = [0]
    lock = threading.Lock()

    def compress(raw: bytes):
        try:
            result = len(raw), lzms_compress(raw)
            if progress:
                with lock:
                    done_bytes[0] += len(raw)
                    progress(done_bytes[0], total)
            return result
        finally:
            gate.release()

    started = time.time()
    with ThreadPoolExecutor(workers) as pool:
        futures = []
        for raw in _raw_blocks(source, files, block_size):
            gate.acquire()
            futures.append(pool.submit(compress, raw))
        blocks = [f.result() for f in futures]
    header = _payload_header(version, total, block_size, files, blocks)
    stats = {
        'files': len(files),
        'raw_bytes': total,
        'compressed_bytes': sum(len(c) for _, c in blocks),
        'blocks': len(blocks),
        'compress_seconds': round(time.time() - started, 2),
    }
    return header, blocks, stats


# ---------------------------------------------------------------- writing

def app_section(app_zip: bytes) -> bytes:
    return APP_MAGIC + struct.pack('<I', len(app_zip)) + app_zip + hashlib.sha256(app_zip).digest()


def payload_section(header: bytes, blocks) -> Iterable[bytes]:
    yield PAYLOAD_MAGIC + struct.pack('<I', len(header)) + header + hashlib.sha256(header).digest()
    for _, data in blocks:
        yield data


def trailer(app_offset: int, payload_offset: int) -> bytes:
    return struct.pack('<QQ', app_offset, payload_offset) + TRAILER_MAGIC


def write_installer(stub: Path, app_zip: bytes, header: bytes | None, blocks, out: Path) -> dict:
    """stub + APP section [+ PAYLOAD section] + trailer → out (written atomically)."""
    stub_bytes = Path(stub).read_bytes()
    if stub_bytes[:2] != b'MZ':
        raise PackageError(f'{stub} is not a Windows executable')
    if find_trailer(stub_bytes) is not None:
        raise PackageError(f'{stub} already contains an installer; use the bare stub')
    out = Path(out)
    out.parent.mkdir(parents=True, exist_ok=True)
    tmp = out.with_name(out.name + '.tmp')
    sha = hashlib.sha256()
    with open(tmp, 'wb') as f:
        def put(data: bytes):
            f.write(data)
            sha.update(data)
        put(stub_bytes)
        app_offset = len(stub_bytes)
        put(app_section(app_zip))
        payload_offset = 0
        if header is not None:
            payload_offset = app_offset + 8 + 4 + len(app_zip) + 32
            for part in payload_section(header, blocks):
                put(part)
        put(trailer(app_offset, payload_offset))
    os.replace(tmp, out)
    return {'path': str(out), 'size': out.stat().st_size, 'sha256': sha.hexdigest(),
            'stub_bytes': app_offset, 'app_bytes': len(app_zip)}


# ---------------------------------------------------------------- reading

def _security_directory(data: bytes) -> tuple[int, int] | None:
    """(file offset, size) of the Authenticode certificate table, or None."""
    try:
        if data[:2] != b'MZ':
            return None
        pe = struct.unpack_from('<I', data, 0x3C)[0]
        if data[pe:pe + 4] != b'PE\0\0':
            return None
        opt = pe + 24
        magic = struct.unpack_from('<H', data, opt)[0]
        dirs = opt + (96 if magic == 0x10B else 112)
        offset, size = struct.unpack_from('<II', data, dirs + 4 * 8)
        return (offset, size) if offset and size else None
    except struct.error:
        return None


def find_trailer(data: bytes) -> tuple[int, int, int] | None:
    """(appOffset, payloadOffset, trailerStart) or None. Skips an Authenticode certificate table."""
    end = len(data)
    sec = _security_directory(data)
    candidates = [end]
    if sec and sec[0] + sec[1] == end and sec[0] < end:
        candidates = [sec[0] - pad for pad in range(0, 8)] + [end]
    for stop in candidates:
        start = stop - TRAILER_SIZE
        if start > 0 and data[stop - 8:stop] == TRAILER_MAGIC:
            app_offset, payload_offset = struct.unpack_from('<QQ', data, start)
            return app_offset, payload_offset, start
    return None


def _read_text(h: io.BytesIO) -> str:
    n = struct.unpack('<H', h.read(2))[0]
    return h.read(n).decode('utf-8')


def read_installer(path: Path, check_blocks: bool = True) -> dict:
    """Parse an installer (or Uninstall.exe). Raises PackageError when anything is wrong."""
    data = Path(path).read_bytes()
    found = find_trailer(data)
    if found is None:
        raise PackageError('no GanlanSetup trailer: not an installer built by ganlan-setup (or truncated)')
    app_offset, payload_offset, trailer_start = found
    app_end = payload_offset or trailer_start
    if not (0 < app_offset < app_end <= trailer_start) or (payload_offset and payload_offset >= trailer_start):
        raise PackageError('trailer offsets are out of range')

    # APP section
    app = data[app_offset:app_end]
    if app[:8] != APP_MAGIC:
        raise PackageError('APP section magic is wrong')
    zip_len = struct.unpack_from('<I', app, 8)[0]
    if 12 + zip_len + 32 != len(app):
        raise PackageError('APP section length is wrong')
    app_zip = app[12:12 + zip_len]
    if hashlib.sha256(app_zip).digest() != app[12 + zip_len:]:
        raise PackageError('APP section checksum mismatch (the installer is damaged)')
    with zipfile.ZipFile(io.BytesIO(app_zip)) as zf:
        names = zf.namelist()
        config = json.loads(zf.read('setup.json').decode('utf-8'))
        strings = json.loads(zf.read('strings.json').decode('utf-8')) if 'strings.json' in names else {}
    ui_files = sorted(n[3:] for n in names if n.startswith('ui/') and not n.endswith('/'))

    info = {
        'path': str(path),
        'size': len(data),
        'kind': 'installer' if payload_offset else 'uninstaller',
        'stub_bytes': app_offset,
        'app_bytes': zip_len,
        'config': config,
        'languages': sorted(strings),
        'ui_files': ui_files,
        'signed': _security_directory(data) is not None and trailer_start + TRAILER_SIZE < len(data),
    }
    if not payload_offset:
        return info

    # PAYLOAD section
    pos = payload_offset
    if data[pos:pos + 8] != PAYLOAD_MAGIC:
        raise PackageError('PAYLOAD section magic is wrong')
    header_length = struct.unpack_from('<I', data, pos + 8)[0]
    header = data[pos + 12:pos + 12 + header_length]
    if len(header) != header_length or hashlib.sha256(header).digest() != data[pos + 12 + header_length:pos + 44 + header_length]:
        raise PackageError('payload header checksum mismatch (the installer is damaged)')
    pos += 44 + header_length
    h = io.BytesIO(header)
    version = _read_text(h)
    total, block_size = struct.unpack('<qi', h.read(12))
    files = []
    for _ in range(struct.unpack('<i', h.read(4))[0]):
        rel = _read_text(h)
        size, mtime = struct.unpack('<qq', h.read(16))
        files.append((rel, size, mtime))
    blocks = []
    bad = []
    for i in range(struct.unpack('<i', h.read(4))[0]):
        raw_length, length = struct.unpack('<ii', h.read(8))
        digest = h.read(32)
        if check_blocks and hashlib.sha256(data[pos:pos + length]).digest() != digest:
            bad.append(i)
        blocks.append((raw_length, pos, length))
        pos += length
    if pos != trailer_start:
        raise PackageError('payload length does not match the header (truncated or extra data)')
    if sum(s for _, s, _ in files) != total or sum(r for r, _, _ in blocks) != total:
        raise PackageError('payload sizes do not add up')
    if bad:
        raise PackageError(f'block checksum mismatch in block(s) {bad} (the installer is damaged)')
    info.update({
        'version': version,
        'files': files,
        'raw_bytes': total,
        'block_size': block_size,
        'blocks': blocks,
        'payload_bytes': trailer_start - payload_offset,
    })
    return info


def extract_payload(path: Path, dest: Path, info: dict | None = None) -> dict:
    """Decompress every block and write the files under dest (Python twin of the stub's extractor)."""
    info = info or read_installer(path)
    if info['kind'] != 'installer':
        raise PackageError('this file has no payload (it is an uninstaller)')
    data = Path(path).read_bytes()
    pending = b''
    files = iter(info['files'])
    current = None
    left = 0
    out = None
    dest = Path(dest)

    def next_file():
        nonlocal current, left, out
        if out:
            out.close()
            out = None
        for rel, size, _ in files:
            target = dest / rel
            if '..' in Path(rel).parts or Path(rel).is_absolute():
                raise PackageError(f'unsafe path in payload: {rel}')
            target.parent.mkdir(parents=True, exist_ok=True)
            out = open(target, 'wb')
            current, left = rel, size
            if size > 0:
                return True
            out.close()
            out = None
        current = None
        return False

    has_file = next_file()
    for raw_length, offset, length in info['blocks']:
        chunk = lzms_decompress(data[offset:offset + length], raw_length)
        pos = 0
        while pos < len(chunk):
            if not has_file:
                raise PackageError('payload has more data than its file table')
            n = min(left, len(chunk) - pos)
            out.write(chunk[pos:pos + n])
            pos += n
            left -= n
            if left == 0:
                has_file = next_file()
    if out:
        out.close()
    if has_file:
        raise PackageError('payload ended before the last file')
    return info


def app_zip_bytes(path: Path) -> bytes:
    data = Path(path).read_bytes()
    found = find_trailer(data)
    if not found:
        raise PackageError('not an installer')
    app_offset, payload_offset, trailer_start = found
    app = data[app_offset:payload_offset or trailer_start]
    zip_len = struct.unpack_from('<I', app, 8)[0]
    return app[12:12 + zip_len]

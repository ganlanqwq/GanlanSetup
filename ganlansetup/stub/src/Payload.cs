using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace GanlanSetup
{
    /// <summary>
    /// What is appended to the stub (docs/format.md, section 1):
    /// <code>
    /// installer.exe = [stub PE] [APP section] [PAYLOAD section] [trailer]
    /// Uninstall.exe = [stub PE] [APP section]                   [trailer]
    /// trailer       = u64 appOffset | u64 payloadOffset (0 = none) | "GSETUP02"
    /// APP section   = "GSAPP001" | u32 zipLength | zip | sha256(zip)       (setup.json, strings.json, ui/…)
    /// </code>
    /// If the exe was signed afterwards (Authenticode), the certificate table sits behind the trailer.
    /// </summary>
    sealed class Bundle
    {
        static readonly byte[] TrailerMagic = Encoding.ASCII.GetBytes("GSETUP02");
        static readonly byte[] AppMagic = Encoding.ASCII.GetBytes("GSAPP001");
        const int TrailerLength = 24;

        public readonly string ExePath;
        public long AppOffset { get; private set; }
        public long AppLength { get; private set; }
        /// <summary>Absolute file offset of the PE security directory entry (8 bytes), or -1.</summary>
        long _securityEntry = -1;

        public AppConfig Config { get; private set; }
        public Dictionary<string, object> StringsJson { get; private set; }
        public Dictionary<string, byte[]> Files { get; } = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        /// <summary>null for an uninstaller.</summary>
        public Payload Payload { get; private set; }

        Bundle(string exePath)
        {
            ExePath = exePath;
        }

        /// <summary>
        /// Reads the APP section and the payload header of this exe. Returns null when there is no trailer at all
        /// (the bare stub); throws CorruptPackageException when something is there but damaged.
        /// </summary>
        public static Bundle Open(string exePath)
        {
            using (var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var b = new Bundle(exePath);
                long end = b.EffectiveEnd(fs);
                long trailerAt = FindTrailer(fs, end);
                if (trailerAt < 0) return null;
                try
                {
                    var t = new byte[TrailerLength];
                    fs.Seek(trailerAt, SeekOrigin.Begin);
                    ReadExactly(fs, t, TrailerLength);
                    long appOffset = BitConverter.ToInt64(t, 0);
                    long payloadOffset = BitConverter.ToInt64(t, 8);
                    long appEnd = payloadOffset > 0 ? payloadOffset : trailerAt;
                    if (appOffset <= 0 || appOffset >= appEnd || appEnd > trailerAt) throw new CorruptPackageException();
                    b.AppOffset = appOffset;
                    b.AppLength = appEnd - appOffset;
                    b.ReadApp(fs);
                    if (payloadOffset > 0) b.Payload = Payload.Read(exePath, fs, payloadOffset, trailerAt - payloadOffset);
                }
                catch (Exception e) when (!(e is CorruptPackageException))
                {
                    throw new CorruptPackageException();
                }
                return b;
            }
        }

        /// <summary>End of our data: the file end, or the start of an Authenticode certificate table placed at the end.</summary>
        long EffectiveEnd(FileStream fs)
        {
            long length = fs.Length;
            try
            {
                var r = new BinaryReader(fs, Encoding.ASCII, true);
                fs.Seek(0x3C, SeekOrigin.Begin);
                int peOffset = r.ReadInt32();
                if (peOffset <= 0 || peOffset > 4096) return length;
                fs.Seek(peOffset, SeekOrigin.Begin);
                if (r.ReadUInt32() != 0x00004550) return length;          // "PE\0\0"
                long optional = peOffset + 4 + 20;
                fs.Seek(optional, SeekOrigin.Begin);
                ushort magic = r.ReadUInt16();
                long dataDirs = optional + (magic == 0x20B ? 112 : 96);   // PE32+ / PE32
                _securityEntry = dataDirs + 4 * 8;                        // IMAGE_DIRECTORY_ENTRY_SECURITY
                fs.Seek(_securityEntry, SeekOrigin.Begin);
                uint certOffset = r.ReadUInt32();
                uint certSize = r.ReadUInt32();
                if (certOffset > 0 && certSize > 0 && certOffset + (long)certSize == length) return certOffset;
            }
            catch (Exception)
            {
                _securityEntry = -1;
            }
            return length;
        }

        /// <summary>Trailer position: right before <paramref name="end"/>, or a few padding bytes earlier (signtool aligns to 8).</summary>
        static long FindTrailer(FileStream fs, long end)
        {
            var magic = new byte[8];
            for (int pad = 0; pad <= 8; pad++)
            {
                long at = end - pad - TrailerLength;
                if (at < 0) return -1;
                fs.Seek(at + 16, SeekOrigin.Begin);
                if (fs.Read(magic, 0, 8) == 8 && magic.SequenceEqual(TrailerMagic)) return at;
            }
            return -1;
        }

        void ReadApp(FileStream fs)
        {
            fs.Seek(AppOffset, SeekOrigin.Begin);
            var r = new BinaryReader(fs, Encoding.UTF8, true);
            if (!r.ReadBytes(8).SequenceEqual(AppMagic)) throw new CorruptPackageException();
            int zipLength = r.ReadInt32();
            if (zipLength <= 0 || 12L + zipLength + 32 != AppLength) throw new CorruptPackageException();
            byte[] zip = r.ReadBytes(zipLength);
            byte[] hash = r.ReadBytes(32);
            using (var sha = SHA256.Create())
                if (zip.Length != zipLength || !sha.ComputeHash(zip).SequenceEqual(hash)) throw new CorruptPackageException();

            using (var zs = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry entry in zs.Entries)
                {
                    if (entry.FullName.EndsWith("/")) continue;
                    using (Stream es = entry.Open())
                    using (var ms = new MemoryStream())
                    {
                        es.CopyTo(ms);
                        Files[entry.FullName.Replace('\\', '/')] = ms.ToArray();
                    }
                }
            }
            if (!Files.TryGetValue("setup.json", out byte[] setup)) throw new CorruptPackageException();
            Config = AppConfig.Parse(Json.Parse(Encoding.UTF8.GetString(setup).TrimStart('﻿')));
            StringsJson = Files.TryGetValue("strings.json", out byte[] strings)
                ? Json.Parse(Encoding.UTF8.GetString(strings).TrimStart('﻿'))
                : new Dictionary<string, object>();
        }

        /// <summary>A file of the web UI (path below ui/), or null.</summary>
        public byte[] UiFile(string path) =>
            Files.TryGetValue("ui/" + path.Replace('\\', '/').TrimStart('/'), out byte[] data) ? data : null;

        /// <summary>Uninstall.exe = stub + APP section + a new trailer without payload; certificate entry cleared.</summary>
        public void WriteUninstaller(string path)
        {
            using (var src = new FileStream(ExePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20))
            using (var dst = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                var buffer = new byte[1 << 20];
                long left = AppOffset + AppLength;
                while (left > 0)
                {
                    int n = src.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                    if (n <= 0) throw new CorruptPackageException();
                    dst.Write(buffer, 0, n);
                    left -= n;
                }
                dst.Write(BitConverter.GetBytes(AppOffset), 0, 8);
                dst.Write(BitConverter.GetBytes(0L), 0, 8);
                dst.Write(TrailerMagic, 0, 8);
                if (_securityEntry > 0 && _securityEntry + 8 <= AppOffset)
                {
                    dst.Seek(_securityEntry, SeekOrigin.Begin);
                    dst.Write(new byte[8], 0, 8);
                }
            }
        }

        internal static void ReadExactly(Stream s, byte[] buffer, int count)
        {
            int read = 0;
            while (read < count)
            {
                int n = s.Read(buffer, read, count - read);
                if (n <= 0) throw new CorruptPackageException();
                read += n;
            }
        }
    }

    /// <summary>
    /// The PAYLOAD section (docs/format.md):
    /// <code>
    /// "GSPKG001" | u32 headerLength | header | sha256(header) | blocks…
    /// header = str version | u64 total | u32 blockSize | u32 fileCount | files [str path, u64 size, i64 FILETIME]
    ///          | u32 blockCount | blocks [u32 raw, u32 compressed, sha256(compressed)]
    /// </code>
    /// Files are sorted, concatenated and cut into blocks; each block is LZMS-compressed on its own.
    /// </summary>
    sealed class Payload
    {
        static readonly byte[] HeaderMagic = Encoding.ASCII.GetBytes("GSPKG001");

        public sealed class Entry
        {
            public string Path;
            public long Size;
            public long FileTime;
        }

        sealed class Block
        {
            public int RawLength, CompressedLength;
            public long Offset;
            public byte[] Sha256;
        }

        public readonly string ExePath;
        public string Version { get; private set; }
        public long TotalSize { get; private set; }
        public List<Entry> Files { get; } = new List<Entry>();
        readonly List<Block> _blocks = new List<Block>();

        Payload(string exePath)
        {
            ExePath = exePath;
        }

        public static Payload Read(string exePath, FileStream fs, long offset, long length)
        {
            var p = new Payload(exePath);
            fs.Seek(offset, SeekOrigin.Begin);
            var r = new BinaryReader(fs, Encoding.UTF8, true);
            if (!r.ReadBytes(8).SequenceEqual(HeaderMagic)) throw new CorruptPackageException();
            int headerLength = r.ReadInt32();
            if (headerLength <= 0 || headerLength > 256 << 20) throw new CorruptPackageException();
            byte[] header = r.ReadBytes(headerLength);
            byte[] hash = r.ReadBytes(32);
            using (var sha = SHA256.Create())
                if (header.Length != headerLength || !sha.ComputeHash(header).SequenceEqual(hash)) throw new CorruptPackageException();

            var h = new BinaryReader(new MemoryStream(header), Encoding.UTF8);
            p.Version = ReadString(h);
            p.TotalSize = h.ReadInt64();
            h.ReadInt32();   // block size (informational; each block carries its own length)
            int fileCount = h.ReadInt32();
            for (int i = 0; i < fileCount; i++)
                p.Files.Add(new Entry { Path = ReadString(h), Size = h.ReadInt64(), FileTime = h.ReadInt64() });
            int blockCount = h.ReadInt32();
            long at = fs.Position;
            for (int i = 0; i < blockCount; i++)
            {
                var b = new Block { RawLength = h.ReadInt32(), CompressedLength = h.ReadInt32(), Sha256 = h.ReadBytes(32), Offset = at };
                if (b.RawLength < 0 || b.CompressedLength < 0) throw new CorruptPackageException();
                at += b.CompressedLength;
                p._blocks.Add(b);
            }
            if (at != offset + length || p.Files.Any(f => f.Size < 0) || p.Files.Sum(f => f.Size) != p.TotalSize
                || p._blocks.Sum(b => (long)b.RawLength) != p.TotalSize)
                throw new CorruptPackageException();
            return p;
        }

        static string ReadString(BinaryReader r)
        {
            int n = r.ReadUInt16();
            return Encoding.UTF8.GetString(r.ReadBytes(n));
        }

        FileStream OpenRead() =>
            new FileStream(ExePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20);

        byte[] ReadBlock(FileStream fs, Block b)
        {
            var data = new byte[b.CompressedLength];
            fs.Seek(b.Offset, SeekOrigin.Begin);
            Bundle.ReadExactly(fs, data, data.Length);
            return data;
        }

        /// <summary>Checks the SHA-256 of every block; throws CorruptPackageException (the install folder is not touched yet).</summary>
        public void Verify(Action<double> progress)
        {
            using (var fs = OpenRead())
            using (var sha = SHA256.Create())
            {
                for (int i = 0; i < _blocks.Count; i++)
                {
                    if (!sha.ComputeHash(ReadBlock(fs, _blocks[i])).SequenceEqual(_blocks[i].Sha256)) throw new CorruptPackageException();
                    progress((i + 1) / (double)_blocks.Count);
                }
            }
        }

        static byte[] Decompress(byte[] compressed, int rawLength)
        {
            if (rawLength == 0) return new byte[0];
            if (!Native.CreateDecompressor(Native.COMPRESS_ALGORITHM_LZMS, IntPtr.Zero, out IntPtr handle))
                throw new Win32Exception();
            try
            {
                var raw = new byte[rawLength];
                if (!Native.Decompress(handle, compressed, (UIntPtr)compressed.Length, raw, (UIntPtr)raw.Length, out UIntPtr written)
                    || (long)written.ToUInt64() != rawLength)
                    throw new CorruptPackageException();
                return raw;
            }
            finally
            {
                Native.CloseDecompressor(handle);
            }
        }

        /// <summary>
        /// Extracts into dir. Several blocks are decompressed in parallel (at most 4 in memory), this thread writes in order.
        /// onFile: a file is about to be written; onBytes: total bytes written so far.
        /// </summary>
        public void Extract(string dir, Action<Entry> onFile, Action<long> onBytes, Func<Entry, bool> keepExisting = null)
        {
            int parallel = Math.Max(1, Math.Min(4, Environment.ProcessorCount - 1));
            var tasks = new Task<byte[]>[_blocks.Count];
            var writer = new FileWriter(dir, Files, onFile, onBytes, keepExisting);
            using (var fs = OpenRead())
            {
                Task<byte[]> Start(int i)
                {
                    byte[] compressed = ReadBlock(fs, _blocks[i]);
                    int raw = _blocks[i].RawLength;
                    return Task.Run(() => Decompress(compressed, raw));
                }

                for (int i = 0; i < Math.Min(parallel, tasks.Length); i++) tasks[i] = Start(i);
                for (int i = 0; i < tasks.Length; i++)
                {
                    byte[] data;
                    try
                    {
                        data = tasks[i].Result;
                    }
                    catch (AggregateException e)
                    {
                        throw e.InnerException;
                    }
                    tasks[i] = null;
                    if (i + parallel < tasks.Length) tasks[i + parallel] = Start(i + parallel);
                    writer.Write(data);
                }
            }
            writer.Finish();
        }

        /// <summary>Cuts the concatenated stream back into files.</summary>
        sealed class FileWriter
        {
            readonly string _dir;
            readonly List<Entry> _files;
            readonly Action<Entry> _onFile;
            readonly Action<long> _onBytes;
            readonly Func<Entry, bool> _keepExisting;
            int _index = -1;
            long _left;
            long _written;
            FileStream _out;
            bool _discard;  // user data that already exists: consume the bytes, do not write
            string _target;
            string _temp;   // the target is held by another program: write here first

            public FileWriter(string dir, List<Entry> files, Action<Entry> onFile, Action<long> onBytes, Func<Entry, bool> keepExisting)
            {
                _dir = dir;
                _files = files;
                _onFile = onFile;
                _onBytes = onBytes;
                _keepExisting = keepExisting;
                Next();
            }

            void Next()
            {
                Close();
                while (++_index < _files.Count)
                {
                    Entry e = _files[_index];
                    _onFile(e);
                    _target = Paths.Under(_dir, e.Path);
                    if (_keepExisting != null && File.Exists(_target) && _keepExisting(e))
                    {
                        _discard = true;
                        _left = e.Size;
                        if (_left > 0) return;
                        Close();
                        continue;
                    }
                    _out = FileOps.TryCreateForWrite(_target);
                    if (_out == null)
                    {
                        _temp = _target + FileOps.TempSuffix;
                        _out = FileOps.CreateForWrite(_temp);
                    }
                    _left = e.Size;
                    if (_left > 0) return;
                    Close();
                }
            }

            void Close()
            {
                _discard = false;
                if (_out == null) return;
                string path = _out.Name;
                _out.Dispose();
                _out = null;
                long time = _files[_index].FileTime;
                if (time > 0)
                {
                    try { File.SetLastWriteTimeUtc(path, DateTime.FromFileTimeUtc(time)); }
                    catch (Exception) { }
                }
                if (_temp != null)
                {
                    string temp = _temp;
                    _temp = null;
                    FileOps.ReplaceLocked(temp, _target);
                }
            }

            public void Write(byte[] data)
            {
                int offset = 0;
                while (offset < data.Length)
                {
                    if (_out == null && !_discard) throw new CorruptPackageException();
                    int n = (int)Math.Min(_left, data.Length - offset);
                    if (!_discard) FileOps.Guard(_out.Name, () => _out.Write(data, offset, n));
                    offset += n;
                    _left -= n;
                    _written += n;
                    _onBytes(_written);
                    if (_left == 0) Next();
                }
            }

            public void Finish()
            {
                if (_index < _files.Count) throw new CorruptPackageException();
            }
        }
    }

    sealed class CorruptPackageException : Exception
    {
        public CorruptPackageException() : base(Strings.T("err.corrupt")) { }
    }

    /// <summary>A reason the user can read (already in the UI language).</summary>
    sealed class SetupException : Exception
    {
        public SetupException(string message, Exception inner = null) : base(message, inner) { }
    }
}

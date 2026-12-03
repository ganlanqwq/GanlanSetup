using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace GanlanSetup
{
    static class FileOps
    {
        const int ERROR_SHARING_VIOLATION = 32, ERROR_LOCK_VIOLATION = 33, ERROR_HANDLE_DISK_FULL = 39, ERROR_DISK_FULL = 112;

        static int Win32Code(Exception e) => e.HResult & 0xFFFF;

        static bool InUse(Exception e) => e is IOException && (Win32Code(e) == ERROR_SHARING_VIOLATION || Win32Code(e) == ERROR_LOCK_VIOLATION);

        /// <summary>Writes to the setup log (retries, files that were in use).</summary>
        public static Action<string> Log;

        /// <summary>The error for a file in use; names the programs holding it when Restart Manager can tell.</summary>
        static SetupException InUseError(string path, Exception inner)
        {
            var who = Native.FileLockers(path);
            return new SetupException(who.Count > 0
                ? Strings.T("err.inUseBy", "file", path, "who", string.Join(" / ", who))
                : Strings.T("err.inUse", "file", path), inner);
        }

        /// <summary>Turns IO errors into readable reasons; retries 3 times when the file is in use.</summary>
        public static void Guard(string path, Action action)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    action();
                    return;
                }
                catch (IOException e) when (InUse(e))
                {
                    if (attempt >= 3) throw InUseError(path, e);
                    Log?.Invoke(Strings.T("log.retry", "file", path));
                    Thread.Sleep(500);
                }
                catch (IOException e) when (Win32Code(e) == ERROR_DISK_FULL || Win32Code(e) == ERROR_HANDLE_DISK_FULL)
                {
                    throw new SetupException(Strings.T("err.diskFull"), e);
                }
                catch (UnauthorizedAccessException e)
                {
                    // read-only file: clear the flag and try once more; otherwise no permission or a running exe
                    if (attempt == 0 && File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(path, FileAttributes.Normal);
                        continue;
                    }
                    if (attempt >= 3) throw new SetupException(Strings.T("err.access", "file", path), e);
                    Log?.Invoke(Strings.T("log.retry", "file", path));
                    Thread.Sleep(500);
                }
            }
        }

        public static FileStream CreateForWrite(string path)
        {
            FileStream fs = null;
            Guard(path, () =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
            });
            return fs;
        }

        /// <summary>Like CreateForWrite, but returns null (→ ReplaceLocked) when another program still holds the file after the retries.</summary>
        public static FileStream TryCreateForWrite(string path)
        {
            try
            {
                return CreateForWrite(path);
            }
            catch (SetupException e) when (e.InnerException != null && InUse(e.InnerException))
            {
                return null;
            }
        }

        /// <summary>Leftovers of files that were in use (new content written beside, old file moved away); cleaned on the next run.</summary>
        public const string TempSuffix = ".gs-new", LockedSuffix = ".gs-old-";

        /// <summary>
        /// target is held by another program and the new content went to temp:
        /// identical content → nothing to do; otherwise rename the old file away (allowed for loaded DLLs and running exes),
        /// move the new file into place and delete the old one now or at reboot. If even renaming fails, name the holder.
        /// </summary>
        public static void ReplaceLocked(string temp, string target)
        {
            var who = Native.FileLockers(target);
            string whoText = who.Count > 0 ? string.Join(" / ", who) : "?";
            if (SameContent(temp, target))
            {
                TryDelete(temp);
                Log?.Invoke(Strings.T("log.lockedSame", "file", target, "who", whoText));
                return;
            }
            string old = target + LockedSuffix + Guid.NewGuid().ToString("N").Substring(0, 8);
            try
            {
                File.Move(target, old);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                TryDelete(temp);
                throw InUseError(target, e);
            }
            File.Move(temp, target);
            if (!TryDelete(old)) Native.MoveFileExW(old, null, Native.MOVEFILE_DELAY_UNTIL_REBOOT);
            Log?.Invoke(Strings.T("log.lockedMoved", "file", target, "who", whoText));
        }

        static bool SameContent(string a, string b)
        {
            try
            {
                using (var fa = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
                using (var fb = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
                {
                    if (fa.Length != fb.Length) return false;
                    var ba = new byte[1 << 20];
                    var bb = new byte[1 << 20];
                    while (true)
                    {
                        int na = ReadFull(fa, ba), nb = ReadFull(fb, bb);
                        if (na != nb) return false;
                        if (na == 0) return true;
                        for (int i = 0; i < na; i++)
                            if (ba[i] != bb[i]) return false;
                    }
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return false;
            }
        }

        static int ReadFull(Stream s, byte[] buffer)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int n = s.Read(buffer, total, buffer.Length - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        /// <summary>Removes *.gs-new / *.gs-old-* left by an earlier run.</summary>
        public static void RemoveLockedLeftovers(string dir)
        {
            if (!Directory.Exists(dir)) return;
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*.gs-*", SearchOption.AllDirectories).ToList())
                {
                    string name = Path.GetFileName(file);
                    if (name.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase) || name.IndexOf(LockedSuffix, StringComparison.OrdinalIgnoreCase) >= 0)
                        TryDelete(file);
                }
            }
            catch (Exception)
            {
            }
        }

        public static bool TryDelete(string path)
        {
            try
            {
                if (!File.Exists(path)) return true;
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Deletes empty folders from start upwards, stopping at stop (stop itself is kept).</summary>
        public static void RemoveEmptyParents(string start, string stop)
        {
            try
            {
                string dir = start;
                while (dir != null && Paths.IsInside(dir, stop) && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    Directory.Delete(dir);
                    dir = Path.GetDirectoryName(dir);
                }
            }
            catch (Exception)
            {
            }
        }

        /// <summary>Deletes empty sub folders (deepest first) and dir itself when it ends up empty.</summary>
        public static void RemoveEmptyFolders(string dir)
        {
            if (!Directory.Exists(dir)) return;
            try
            {
                foreach (string sub in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).ToList())
                {
                    try
                    {
                        if (!Directory.EnumerateFileSystemEntries(sub).Any()) Directory.Delete(sub);
                    }
                    catch (Exception)
                    {
                    }
                }
                if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// Deletes a file that cannot go now: <paramref name="defer"/> (e.g. the Uninstall.exe of the waiting parent) is handed back
        /// to the caller via deferred; anything else is scheduled for deletion at reboot. Returns false when it is still there.
        /// </summary>
        public static bool DeleteOrSchedule(string path, Func<string, bool> defer, List<string> deferred)
        {
            if (TryDelete(path)) return true;
            if (defer != null && defer(path))
            {
                deferred?.Add(path);
                return true;   // not counted as locked: it goes as soon as the parent exits
            }
            Native.MoveFileExW(path, null, Native.MOVEFILE_DELAY_UNTIL_REBOOT);
            return false;
        }

        /// <summary>Deletes a whole folder; what cannot be deleted is scheduled for reboot. Returns how many files are still there.</summary>
        public static int DeleteTree(string dir, Action<int> progress, Func<string, bool> defer = null, List<string> deferred = null)
        {
            if (!Directory.Exists(dir)) return 0;
            int failed = 0, done = 0;
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList())
            {
                if (!DeleteOrSchedule(file, defer, deferred)) failed++;
                progress?.Invoke(++done);
            }
            foreach (string sub in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).ToList())
            {
                try { Directory.Delete(sub); }
                catch (Exception) { if (deferred == null || deferred.Count == 0) Native.MoveFileExW(sub, null, Native.MOVEFILE_DELAY_UNTIL_REBOOT); }
            }
            try { Directory.Delete(dir); }
            catch (Exception) { if (deferred == null || deferred.Count == 0) Native.MoveFileExW(dir, null, Native.MOVEFILE_DELAY_UNTIL_REBOOT); }
            return failed;
        }
    }
}

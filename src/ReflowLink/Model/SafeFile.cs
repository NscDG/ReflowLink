// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.IO;
using System.Threading;

namespace ReflowLink.Model {
    /// <summary>
    /// Writes files so that a crash, a full disk or a power cut while saving never leaves a half-written file: the content
    /// goes to a temporary file first, which then replaces the old one in a single step.
    /// </summary>
    public static class SafeFile {
        /// <summary>Writes a file through <paramref name="write"/>, then swaps it in. The previous version is kept as <paramref name="backupPath"/> when given.</summary>
        public static void Write(string path, Action<Stream> write, string backupPath = null) {
            if (write == null) throw new ArgumentNullException(nameof(write));
            string folder = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
            string temp = path + ".tmp";
            bool onlyCopy = false;
            try {
                using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None)) {
                    write(fs);
                    fs.Flush(true);
                }
                if (!File.Exists(path)) {
                    File.Move(temp, path);
                } else if (!TryReplace(temp, path, backupPath)) {
                    // Some file systems (network shares) don't support Replace: copy over the old file instead. It's never
                    // deleted first, and while it's being overwritten the temporary file is the one that's complete.
                    if (backupPath != null && File.Exists(path)) File.Copy(path, backupPath, true);
                    onlyCopy = true;
                    File.Copy(temp, path, true);
                    onlyCopy = false;
                    File.Delete(temp);
                }
            } catch (Exception ex) {
                if (onlyCopy) throw new IOException($"{ex.Message} The new version was kept as {temp}.", ex);
                try { File.Delete(temp); } catch { }
                throw;
            }
        }

        /// <summary>Puts the new file in the old one's place in a single step. False when that isn't possible here.</summary>
        private static bool TryReplace(string temp, string path, string backupPath) {
            for (int attempt = 1; ; attempt++) {
                try {
                    File.Replace(temp, path, backupPath, true);
                    return true;
                } catch (PlatformNotSupportedException) {
                    return false;
                } catch (IOException) when (File.Exists(temp)) {
                    // Often just a virus scanner or a sync client that's looking at one of the files: give it a moment.
                    if (attempt == 3) return false;
                    Thread.Sleep(60);
                }
            }
        }
    }
}

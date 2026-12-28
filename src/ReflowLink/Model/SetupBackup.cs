// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Serialization;

namespace ReflowLink.Model {
    /// <summary>A profile file kept in a backup, with the name it had (and its folder below the Profiles folder, if any).</summary>
    public sealed class BackupProfile {
        [XmlAttribute("file")] public string FileName { get; set; } = "";
        public ReflowProfile Profile { get; set; }

        /// <summary>Where the profile is on this PC after restoring it. Not saved.</summary>
        [XmlIgnore]
        public string RestoredPath { get; set; }
    }

    /// <summary>What restoring the profiles of a backup did.</summary>
    public sealed class ProfileRestoreResult {
        public int Added, Renamed, AlreadyThere;
    }

    /// <summary>
    /// ReflowLink's settings and the profile files in one file (.rlbackup), to move a setup to another PC or keep a copy.
    /// Paths on this PC (log folder, last opened file) are left out, so a backup can be passed on to someone else.
    /// </summary>
    [XmlRoot("ReflowLinkBackup")]
    public sealed class SetupBackup {
        public const string FileExtension = ".rlbackup";
        public const string FileFilter = "ReflowLink backup (*.rlbackup)|*.rlbackup|All files (*.*)|*.*";
        private static readonly string[] ProfileExtensions = [ReflowProfile.FileExtension, ".ir6profile"];
        private static readonly XmlSerializer Serializer = new(typeof(SetupBackup));

        [XmlAttribute("version")] public int FormatVersion { get; set; } = 1;
        public string AppVersion { get; set; } = "";
        public DateTime Created { get; set; }
        /// <summary>The settings; null in a backup that only holds profiles.</summary>
        public AppSettings Settings { get; set; }
        [XmlArray("Profiles"), XmlArrayItem("Profile")]
        public List<BackupProfile> Profiles { get; set; } = [];

        /// <summary>Profile files in <paramref name="folder"/> that couldn't be read when the backup was made.</summary>
        [XmlIgnore]
        public List<string> Unreadable { get; } = [];

        /// <summary>Makes a backup of <paramref name="settings"/> and, when given, the profile files in <paramref name="profilesFolder"/>.</summary>
        public static SetupBackup Create(AppSettings settings, string profilesFolder) {
            var b = new SetupBackup {
                AppVersion = typeof(SetupBackup).Assembly.GetName().Version.ToString(3),
                Created = DateTime.Now,
                Settings = Copy(settings),
            };
            // Paths belong to this PC (and show the Windows user name): keep only the name of the last profile.
            b.Settings.LogFolder = "";
            b.Settings.LastProfilePath = profilesFolder != null && settings.LastProfilePath?.StartsWith(profilesFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) == true
                ? settings.LastProfilePath.Substring(profilesFolder.Length + 1) : NameOnly(settings.LastProfilePath);
            if (profilesFolder != null && Directory.Exists(profilesFolder)) {
                foreach (var (file, profile) in ReadProfiles(profilesFolder)) {
                    string name = file.Substring(profilesFolder.TrimEnd('\\', '/').Length + 1);
                    if (profile != null) b.Profiles.Add(new BackupProfile { FileName = name, Profile = profile });
                    else b.Unreadable.Add(name);
                }
            }
            return b;
        }

        public static bool IsProfileFile(string path) =>
            ProfileExtensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// The profile files in a folder and the folders in it. Profile is null for a file that can't be read. "Save as" also
        /// offers .xml: those count when they hold a profile (another program's .xml is none of our business).
        /// </summary>
        private static IEnumerable<(string File, ReflowProfile Profile)> ReadProfiles(string folder) {
            foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase)) {
                bool named = IsProfileFile(file);
                if (!named && !file.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) continue;
                ReflowProfile p = null;
                try { p = ReflowProfile.Load(file); } catch { }
                if (p != null || named) yield return (file, p);
            }
        }

        /// <summary>Number of profile files in a folder (for the Backup page).</summary>
        public static int CountProfiles(string folder) {
            try {
                return Directory.Exists(folder) ? ReadProfiles(folder).Count() : 0;
            } catch {
                return 0;
            }
        }

        public void Save(string path) =>
            SafeFile.Write(path, stream => {
                using var w = XmlWriter.Create(stream, new XmlWriterSettings { Indent = true, IndentChars = "  " });
                Serializer.Serialize(w, this);
            });

        public static SetupBackup Load(string path) {
            SetupBackup b;
            try {
                using var r = XmlReader.Create(path);
                b = (SetupBackup)Serializer.Deserialize(r);
            } catch (InvalidOperationException ex) {
                throw new InvalidDataException("This isn't a ReflowLink backup, or it's damaged (" + (ex.InnerException?.Message ?? ex.Message) + ").");
            }
            b.Profiles = [.. (b.Profiles ?? []).Where(p => p?.Profile != null)];
            b.Settings?.Sanitize();
            return b;
        }

        /// <summary>
        /// Writes the backup's profiles into <paramref name="folder"/>. A file that's already there with the same content is
        /// left alone; one with the same name but other content is kept, and the imported one gets a new name (once: importing
        /// the same backup again finds that copy).
        /// </summary>
        public ProfileRestoreResult RestoreProfiles(string folder) {
            Directory.CreateDirectory(folder);
            var result = new ProfileRestoreResult();
            foreach (var item in Profiles) {
                string name = SafeName(item.FileName, item.Profile.Name);
                string stem = Path.Combine(folder, Path.GetDirectoryName(name), Path.GetFileNameWithoutExtension(name)), ext = Path.GetExtension(name);
                string target = stem + ext;
                int n = 0;
                while (File.Exists(target) && !SameProfile(target, item.Profile)) {
                    n++;
                    target = $"{stem} (imported{(n > 1 ? " " + n : "")}){ext}";
                }
                item.RestoredPath = target;
                if (File.Exists(target)) {
                    result.AlreadyThere++;
                    continue;
                }
                if (n > 0) result.Renamed++;
                else result.Added++;
                item.Profile.Save(target);
            }
            return result;
        }

        /// <summary>
        /// The backup's settings, made to fit this PC: the window and the log folder stay as they are here, and the last
        /// profile points to the file it was restored to (see <see cref="RestoreProfiles"/>). A pattern that's blocked here
        /// stays blocked: the backup doesn't know that it was left half-written since.
        /// </summary>
        public AppSettings SettingsForThisPc(AppSettings current, string profilesFolder) {
            var s = Copy(Settings);
            s.WindowX = current.WindowX;
            s.WindowY = current.WindowY;
            s.WindowWidth = current.WindowWidth;
            s.WindowHeight = current.WindowHeight;
            s.WindowMaximized = current.WindowMaximized;
            s.LogFolder = current.LogFolder;
            s.BlockedPatterns = [.. (s.BlockedPatterns ?? []).Union(current.BlockedPatterns ?? []).OrderBy(p => p)];
            string name = s.LastProfilePath ?? "";
            string last = Profiles.FirstOrDefault(p => name.Length > 0 && string.Equals(p.FileName, name, StringComparison.OrdinalIgnoreCase))?.RestoredPath
                ?? (name.Length == 0 ? "" : Path.Combine(profilesFolder, NameOnly(name)));
            s.LastProfilePath = last.Length > 0 && File.Exists(last) ? last : "";
            return s.Sanitize();
        }

        /// <summary>The file name of a path written on any PC (Windows or not).</summary>
        private static string NameOnly(string path) =>
            string.IsNullOrEmpty(path) ? "" : path.Substring(Math.Max(path.LastIndexOf('\\'), path.LastIndexOf('/')) + 1);

        /// <summary>
        /// A path below the profile folder for a name from a backup, which may have been made (or changed) anywhere: every
        /// part becomes a plain file or folder name, so it can't lead out of that folder.
        /// </summary>
        private static string SafeName(string fileName, string profileName) {
            var parts = (fileName ?? "").Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).Select(Plain).Where(p => p.Length > 0).ToList();
            if (parts.Count == 0) parts.Add(Plain(string.IsNullOrWhiteSpace(profileName) ? "profile" : profileName) + ReflowProfile.FileExtension);
            string name = parts[parts.Count - 1];
            if (!IsProfileFile(name) && !name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) parts[parts.Count - 1] = name + ReflowProfile.FileExtension;
            return Path.Combine([.. parts]);

            static string Plain(string part) {
                foreach (char c in Path.GetInvalidFileNameChars()) part = part.Replace(c, '_');
                return part.Trim().TrimEnd('.').TrimStart('.');
            }
        }

        private static bool SameProfile(string path, ReflowProfile p) {
            try {
                return Xml(ReflowProfile.Load(path)) == Xml(p);
            } catch {
                return false;
            }
        }

        private static string Xml(ReflowProfile p) {
            var sb = new StringBuilder();
            using (var w = XmlWriter.Create(sb)) new XmlSerializer(typeof(ReflowProfile)).Serialize(w, p);
            return sb.ToString();
        }

        /// <summary>A separate copy of the settings (through the same XML they're saved in).</summary>
        private static AppSettings Copy(AppSettings s) {
            var serializer = new XmlSerializer(typeof(AppSettings));
            var sb = new StringBuilder();
            using (var w = XmlWriter.Create(sb)) serializer.Serialize(w, s);
            using var r = XmlReader.Create(new StringReader(sb.ToString()));
            return (AppSettings)serializer.Deserialize(r);
        }
    }
}

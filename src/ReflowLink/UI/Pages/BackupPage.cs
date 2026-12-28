// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using ReflowLink.Model;
using ReflowLink.Services;
using ReflowLink.UI.Controls;

namespace ReflowLink.UI.Pages {
    /// <summary>
    /// Backup &amp; Restore: saves ReflowLink's settings and the profile files in one file, or restores them, on this PC or
    /// another one.
    /// </summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class BackupPage : PageBase {
        private readonly ToggleSwitch _withProfiles;
        private readonly ThemedLabel _profileCount;

        public BackupPage(AppState state)
            : base(state, "Backup & Restore", "Save your setup and profiles to one file, or restore them on this or another PC") {
            // ---------------------------------------------------------------- export
            var export = new Section("Export setup", "Saves everything in one .rlbackup file", 8);
            export.Add(new ThemedLabel("The file holds:"), 4);
            foreach (string item in new[] {
                "Settings: station, connections, temperature limits, bed heat setup, logging and recording options.",
                "What ReflowLink keeps for each controller pattern: bed targets and ramps, Wait for Bed / Wait for IR, blocked patterns.",
                "The P, I and D saved before an auto-tune.",
                "Your profiles (the files in Documents\\ReflowLink\\Profiles), when switched on below.",
            }) export.Add(new BulletItem(item));
            export.Add(new ThemedLabel("Paths on this PC, like the log folder, aren't included, so the file can be given to someone else.", Theme.Small, Theme.TextFaint), 4);
            _withProfiles = export.Natural(new ToggleSwitch("Include profiles") { Checked = true }, 10);
            _profileCount = export.Add(new ThemedLabel("", Theme.Small, Theme.TextFaint));
            var exportButton = export.Natural(new ModernButton("Export…", Glyph.Upload, ButtonKind.Primary), 10);
            exportButton.Click += (s, e) => Export();

            // ---------------------------------------------------------------- import
            var import = new Section("Import setup", "Restores a backup made here or on another PC", 8);
            import.Add(new ThemedLabel("After choosing the file you can import:"), 4);
            import.Add(new BulletItem("Everything: your settings are replaced by the backup's and its profiles are added. ReflowLink then restarts. "
                + "Disconnect the controllers first."));
            import.Add(new BulletItem("Profiles only: just adds the profiles and keeps your settings. Use this for a backup from another station: "
                + "the pattern data in it belongs to that station's controllers."));
            import.Add(new ThemedLabel("A profile you already have is left as it is. If a different one has the same name, both are kept and the imported one is "
                + "renamed “… (imported)”. Your current settings are kept in a file next to the new ones.", Theme.Small, Theme.TextFaint), 4);
            var importButton = import.Natural(new ModernButton("Import…", Glyph.Download), 10);
            importButton.Click += (s, e) => Import();

            var columns = new Columns(12, 360, 1, 1) { SameHeight = true };
            columns.Controls.AddRange([export, import]);
            Controls.Add(new ScrollHost(columns));
        }

        public override void OnShown() {
            int n = SetupBackup.CountProfiles(AppSettings.ProfilesFolder);
            _profileCount.Text = n == 1 ? "1 profile in your Profiles folder." : $"{n} profiles in your Profiles folder.";
        }

        // ---------------------------------------------------------------- actions

        private void Export() {
            SetupBackup backup;
            try {
                backup = SetupBackup.Create(State.Settings, _withProfiles.Checked ? AppSettings.ProfilesFolder : null);
            } catch (Exception ex) {
                DarkDialog.Error(FindForm(), "Couldn't make the backup", ex.Message);
                return;
            }
            string folder = Path.GetDirectoryName(AppSettings.ProfilesFolder);
            using var d = new SaveFileDialog {
                Filter = SetupBackup.FileFilter,
                DefaultExt = SetupBackup.FileExtension,
                FileName = $"ReflowLink-setup-{DateTime.Now:yyyy-MM-dd}{SetupBackup.FileExtension}",
                InitialDirectory = Directory.Exists(folder) ? folder : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            };
            if (d.ShowDialog(this) != DialogResult.OK) return;
            try {
                backup.Save(d.FileName);
            } catch (Exception ex) {
                DarkDialog.Error(FindForm(), "Couldn't save the backup", ex.Message);
                return;
            }
            string profiles = backup.Profiles.Count == 1 ? "1 profile" : $"{backup.Profiles.Count} profiles";
            State.SetStatus($"Setup exported with {profiles} to {d.FileName}", StatusKind.Success);
            if (backup.Unreadable.Count > 0)
                DarkDialog.Show(FindForm(), "Some profiles were left out",
                    "These files in the Profiles folder couldn't be read, so they aren't in the backup:\n\n" + string.Join("\n", backup.Unreadable.Take(10)),
                    DialogTone.Warning, ["OK"]);
        }

        private void Import() {
            using var d = new OpenFileDialog { Filter = SetupBackup.FileFilter, InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) };
            if (d.ShowDialog(this) != DialogResult.OK) return;
            SetupBackup backup;
            try {
                backup = SetupBackup.Load(d.FileName);
            } catch (Exception ex) {
                DarkDialog.Error(FindForm(), "Can't import this file", ex.Message);
                return;
            }

            var s = backup.Settings;
            string profiles = backup.Profiles.Count == 1 ? "1 profile" : $"{backup.Profiles.Count} profiles";
            string summary = $"Made on {backup.Created:yyyy-MM-dd HH:mm} with ReflowLink {backup.AppVersion}.\n\n"
                + (s != null ? $"Station: {s.Station.Name}\nBed heat: {BedModeText(s.Bed.Mode)}\n" : "No settings in this file.\n")
                + $"Profiles: {profiles}";
            int choice;
            if (s == null) {
                choice = DarkDialog.Show(FindForm(), "Import profiles?", summary, DialogTone.Question, ["Import profiles", "Cancel"], 0) == 0 ? 1 : -1;
            } else {
                choice = DarkDialog.Show(FindForm(), "Import this backup?", summary
                    + "\n\nEverything replaces your settings and adds the profiles, then ReflowLink restarts. Profiles only keeps your settings.",
                    DialogTone.Question, ["Import everything", "Profiles only", "Cancel"], 0);
            }
            if (choice is < 0 or > 1) return;
            bool everything = choice == 0;
            if (everything && (State.Device.IsConnected || State.Bed.IsConnected)) {
                DarkDialog.Error(FindForm(), "Disconnect first", "Disconnect both controllers before importing settings: the station, connections and bed setup are about to change.");
                return;
            }
            // ReflowLink restarts afterwards: ask about unsaved changes to a profile first, as when closing it.
            if (everything && State.ConfirmUnsaved?.Invoke() == false) return;

            ProfileRestoreResult restored;
            try {
                restored = backup.RestoreProfiles(AppSettings.ProfilesFolder);
            } catch (Exception ex) {
                DarkDialog.Error(FindForm(), "Couldn't add the profiles", ex.Message);
                return;
            }
            string profileText = $"Profiles: {restored.Added} added"
                + (restored.Renamed > 0 ? $", {restored.Renamed} added as “(imported)” next to a different one with the same name" : "")
                + (restored.AlreadyThere > 0 ? $", {restored.AlreadyThere} already there" : "") + ".";
            AppLog.Info($"Imported {(everything ? "setup" : "profiles")} from {d.FileName}. {profileText}");
            OnShown();

            if (!everything) {
                State.SetStatus(profileText, StatusKind.Success);
                DarkDialog.Show(FindForm(), "Profiles imported", profileText + "\n\nOpen them on the Profiles page.", DialogTone.Info, ["OK"]);
                return;
            }
            string kept;
            try {
                kept = AppSettings.Install(backup.SettingsForThisPc(State.Settings, AppSettings.ProfilesFolder));
            } catch (Exception ex) {
                DarkDialog.Error(FindForm(), "Couldn't import the settings", $"{profileText}\n\nThe settings couldn't be written ({ex.Message}); your current settings are unchanged.");
                return;
            }
            DarkDialog.Show(FindForm(), "Setup imported", $"{profileText}\n\nThe settings you had were kept as {kept} in {AppSettings.SettingsFolder}."
                + "\n\nReflowLink restarts now to use the imported ones.", DialogTone.Info, ["Restart"]);
            Application.Restart();
        }

        private static string BedModeText(BedMode mode) => mode switch {
            BedMode.SinglePc410 => "single PC410 (IN2 + OUT2)",
            BedMode.SecondPc410 => "second PC410",
            _ => "off (top IR only)",
        };
    }
}

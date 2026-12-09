using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using ProfileShift.Models;

namespace ProfileShift.Core
{
    public static class SettingsMigrator
    {
        public static bool ExportDefaultAppAssociations(string outputPath, Action<string>? log = null)
        {
            try
            {
                var res = ProcessRunner.Run(
                    "dism.exe",
                    new[] { "/Online", $"/Export-DefaultAppAssociations:{outputPath}" },
                    TimeSpan.FromSeconds(25));

                if (res.ExitCode == 0 && File.Exists(outputPath))
                    return true;

                log?.Invoke($"[Warning] DISM app association export exited with code {res.ExitCode}.");
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] DISM export error: {ex.Message}");
            }
            return false;
        }

        public static bool ImportDefaultAppAssociations(string xmlPath, Action<string>? log = null)
        {
            try
            {
                if (!File.Exists(xmlPath)) return false;

                var res = ProcessRunner.Run(
                    "dism.exe",
                    new[] { "/Online", $"/Import-DefaultAppAssociations:{xmlPath}" },
                    TimeSpan.FromSeconds(25));

                if (res.ExitCode == 0)
                    return true;

                log?.Invoke($"[Warning] DISM app association import exited with code {res.ExitCode}.");
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] DISM import error: {ex.Message}");
            }
            return false;
        }

        public static UserSettings ExtractUserSettings(
            string username,
            string userProfilePath,
            string backupDir,
            UserSelection selection,
            Action<string>? log = null)
        {
            var settings = new UserSettings();

            RegistryHiveHelper.WithUserHive(username, userProfilePath, hive =>
            {
                const string subKeyThemes = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
                const string subKeyTaskbar = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
                const string subKeySearch = @"Software\Microsoft\Windows\CurrentVersion\Search";
                const string subKeyWallpaper = @"Control Panel\Desktop";
                const string subKeyNetwork = @"Network";

                try
                {
                    using (RegistryKey? key = hive.OpenSubKey(subKeyThemes))
                    {
                        if (key != null)
                        {
                            settings.AppsUseLightTheme = key.GetValue("AppsUseLightTheme") as int?;
                            settings.SystemUsesLightTheme = key.GetValue("SystemUsesLightTheme") as int?;
                            settings.ColorPrevalence = key.GetValue("ColorPrevalence") as int?;
                        }
                    }

                    using (RegistryKey? key = hive.OpenSubKey(subKeyTaskbar))
                    {
                        if (key != null)
                        {
                            settings.TaskbarAl = key.GetValue("TaskbarAl") as int?;
                            settings.ShowTaskViewButton = key.GetValue("ShowTaskViewButton") as int?;
                            settings.TaskbarDa = key.GetValue("TaskbarDa") as int?;
                        }
                    }

                    using (RegistryKey? key = hive.OpenSubKey(subKeySearch))
                    {
                        if (key != null)
                        {
                            settings.SearchboxTaskbarMode = key.GetValue("SearchboxTaskbarMode") as int?;
                        }
                    }

                    using (RegistryKey? key = hive.OpenSubKey(subKeyWallpaper))
                    {
                        if (key != null)
                        {
                            settings.WallpaperPath = key.GetValue("Wallpaper")?.ToString() ?? string.Empty;
                        }
                    }

                    using (RegistryKey? key = hive.OpenSubKey(subKeyNetwork))
                    {
                        if (key != null)
                        {
                            foreach (string subName in key.GetSubKeyNames())
                            {
                                using RegistryKey? driveKey = key.OpenSubKey(subName);
                                string? remotePath = driveKey?.GetValue("RemotePath")?.ToString();
                                if (!string.IsNullOrEmpty(remotePath))
                                {
                                    settings.MappedDrives.Add(new DriveMapInfo
                                    {
                                        DriveLetter = subName,
                                        RemotePath = remotePath
                                    });
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[Warning] Settings extraction warning for '{username}': {ex.Message}");
                }
            }, log);

            // Backup Desktop icon layout registry key
            string desktopRegOut = Path.Combine(backupDir, $"DesktopIcons_{PathSafety.SanitizeFileName(username)}.reg");
            selection.DesktopIconsExported = RegistryHiveHelper.ExportSubKeyToRegFile(
                username, userProfilePath, @"Software\Microsoft\Windows\Shell\Bags\1\Desktop", desktopRegOut, log);

            // Backup wallpaper image (actual path or TranscodedWallpaper fallback)
            try
            {
                string wallpaperSrc = settings.WallpaperPath;
                if (string.IsNullOrWhiteSpace(wallpaperSrc) || !File.Exists(wallpaperSrc))
                {
                    string transcoded = Path.Combine(userProfilePath, @"AppData\Roaming\Microsoft\Windows\Themes\TranscodedWallpaper");
                    if (File.Exists(transcoded))
                        wallpaperSrc = transcoded;
                }

                if (!string.IsNullOrWhiteSpace(wallpaperSrc) && File.Exists(wallpaperSrc))
                {
                    string wallDir = PathSafety.EnsureChildPath(
                        Path.Combine(backupDir, "Wallpapers"),
                        PathSafety.SanitizeFileName(username));
                    Directory.CreateDirectory(wallDir);

                    string ext = Path.GetExtension(wallpaperSrc);
                    if (string.IsNullOrEmpty(ext)) ext = ".jpg";
                    string fileName = "wallpaper" + ext;
                    File.Copy(wallpaperSrc, Path.Combine(wallDir, fileName), true);
                    selection.WallpaperCopied = true;
                    selection.WallpaperBackupFileName = fileName;
                }
            }
            catch { }

            return settings;
        }

        public static List<string> ExtractSystemSoftware()
        {
            var software = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string[] uninstallKeys = new[]
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
            };

            foreach (var keyPath in uninstallKeys)
            {
                ReadUninstallDisplayNames(Registry.LocalMachine, keyPath, software);
            }

            return software.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static List<string> ExtractUserSoftware(string username, string userProfilePath, Action<string>? log = null)
        {
            var software = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            RegistryHiveHelper.WithUserHive(username, userProfilePath, hive =>
            {
                ReadUninstallDisplayNames(hive, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", software);
            }, log);

            return software.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static List<string> GetMissingSoftwareOnTarget(MigrationConfig config, string sourceUsername)
        {
            var currentInstalled = new HashSet<string>(ExtractSystemSoftware(), StringComparer.OrdinalIgnoreCase);
            ReadUninstallDisplayNames(Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", currentInstalled);

            var previousApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (config.SystemSoftware != null)
            {
                foreach (var app in config.SystemSoftware)
                    if (!string.IsNullOrWhiteSpace(app)) previousApps.Add(app);
            }

            if (config.UserSoftware != null)
            {
                foreach (var kvp in config.UserSoftware)
                {
                    if (string.Equals(kvp.Key, sourceUsername, StringComparison.OrdinalIgnoreCase) && kvp.Value != null)
                    {
                        foreach (var app in kvp.Value)
                            if (!string.IsNullOrWhiteSpace(app)) previousApps.Add(app);
                    }
                }
            }

            return previousApps
                .Where(app => !currentInstalled.Contains(app))
                .OrderBy(app => app, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static void ReadUninstallDisplayNames(RegistryKey root, string subKeyPath, HashSet<string> target)
        {
            try
            {
                using RegistryKey? parent = root.OpenSubKey(subKeyPath);
                if (parent == null) return;

                foreach (string subkeyName in parent.GetSubKeyNames())
                {
                    using RegistryKey? subkey = parent.OpenSubKey(subkeyName);
                    string? name = subkey?.GetValue("DisplayName")?.ToString();
                    string? sysComp = subkey?.GetValue("SystemComponent")?.ToString();
                    if (!string.IsNullOrWhiteSpace(name) && sysComp != "1")
                    {
                        target.Add(name.Trim());
                    }
                }
            }
            catch { }
        }

        public static string? ApplyUserSettings(
            UserSettings settings,
            string sourceUsername,
            string targetUserProfilePath,
            string stagingOrBackupDir,
            UserSelection? selection = null,
            Action<string>? log = null)
        {
            const string subKeyThemes = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
            const string subKeyTaskbar = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
            const string subKeySearch = @"Software\Microsoft\Windows\CurrentVersion\Search";
            const string subKeyDesktop = @"Control Panel\Desktop";

            string? restoredWallpaperPath = null;

            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(subKeyThemes))
                {
                    if (settings.AppsUseLightTheme.HasValue) key.SetValue("AppsUseLightTheme", settings.AppsUseLightTheme.Value);
                    if (settings.SystemUsesLightTheme.HasValue) key.SetValue("SystemUsesLightTheme", settings.SystemUsesLightTheme.Value);
                    if (settings.ColorPrevalence.HasValue) key.SetValue("ColorPrevalence", settings.ColorPrevalence.Value);
                }

                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(subKeyTaskbar))
                {
                    if (settings.TaskbarAl.HasValue) key.SetValue("TaskbarAl", settings.TaskbarAl.Value);
                    if (settings.ShowTaskViewButton.HasValue) key.SetValue("ShowTaskViewButton", settings.ShowTaskViewButton.Value);
                    if (settings.TaskbarDa.HasValue) key.SetValue("TaskbarDa", settings.TaskbarDa.Value);
                }

                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(subKeySearch))
                {
                    if (settings.SearchboxTaskbarMode.HasValue) key.SetValue("SearchboxTaskbarMode", settings.SearchboxTaskbarMode.Value);
                }

                // Restore wallpaper from copied file or target path
                string wallDir = PathSafety.EnsureChildPath(
                    Path.Combine(stagingOrBackupDir, "Wallpapers"),
                    PathSafety.SanitizeFileName(sourceUsername));

                string backupWallFile = !string.IsNullOrEmpty(selection?.WallpaperBackupFileName)
                    ? Path.Combine(wallDir, Path.GetFileName(selection.WallpaperBackupFileName))
                    : string.Empty;

                if (!string.IsNullOrEmpty(backupWallFile) && File.Exists(backupWallFile))
                {
                    // Store inside Windows' native Themes directory so no ProfileShift directory persists on disk
                    string localThemesDir = Path.Combine(targetUserProfilePath, @"AppData\Roaming\Microsoft\Windows\Themes");
                    Directory.CreateDirectory(localThemesDir);
                    restoredWallpaperPath = Path.Combine(localThemesDir, "RestoredWallpaper" + Path.GetExtension(backupWallFile));
                    File.Copy(backupWallFile, restoredWallpaperPath, true);
                }
                else if (!string.IsNullOrEmpty(settings.WallpaperPath) && File.Exists(settings.WallpaperPath))
                {
                    restoredWallpaperPath = settings.WallpaperPath;
                }

                if (!string.IsNullOrEmpty(restoredWallpaperPath))
                {
                    using RegistryKey desktopKey = Registry.CurrentUser.CreateSubKey(subKeyDesktop);
                    desktopKey.SetValue("Wallpaper", restoredWallpaperPath);
                }

                // Restore Desktop icon layout if exported
                string desktopRegPath = Path.Combine(stagingOrBackupDir, $"DesktopIcons_{PathSafety.SanitizeFileName(sourceUsername)}.reg");
                if (File.Exists(desktopRegPath))
                {
                    var regRes = ProcessRunner.Run("reg.exe", new[] { "import", desktopRegPath }, TimeSpan.FromSeconds(10));
                    if (regRes.ExitCode == 0)
                        log?.Invoke("  Restored Desktop icon layout.");
                }

                // Restore mapped network drives safely without cmd.exe /c
                foreach (var drive in settings.MappedDrives)
                {
                    string letter = (drive.DriveLetter ?? string.Empty).Trim().TrimEnd(':');
                    if (!Regex.IsMatch(letter, "^[A-Za-z]$") || string.IsNullOrWhiteSpace(drive.RemotePath))
                        continue;

                    if (!drive.RemotePath.StartsWith(@"\\", StringComparison.Ordinal))
                    {
                        log?.Invoke($"[Warning]   Skipped invalid mapped drive remote path: {drive.RemotePath}");
                        continue;
                    }

                    var res = ProcessRunner.Run(
                        "net.exe",
                        new[] { "use", $"{letter}:", drive.RemotePath, "/persistent:yes" },
                        TimeSpan.FromSeconds(8));

                    if (res.ExitCode == 0)
                        log?.Invoke($"  Mapped drive {letter}: -> {drive.RemotePath}");
                    else
                        log?.Invoke($"[Warning]   Drive {letter}: mapping returned code {res.ExitCode} ({drive.RemotePath}).");
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] Error applying user settings: {ex.Message}");
            }

            return restoredWallpaperPath;
        }
    }
}

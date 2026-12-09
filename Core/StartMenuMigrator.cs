using System;
using System.IO;

namespace ProfileShift.Core
{
    public static class StartMenuMigrator
    {
        public static void BackupStartMenuPins(string username, string userProfilePath, string backupDestinationDir, Action<string>? log = null)
        {
            try
            {
                string userStartDir = PathSafety.EnsureChildPath(
                    Path.Combine(backupDestinationDir, "StartMenu"),
                    PathSafety.SanitizeFileName(username));

                bool copiedAny = false;

                // Windows 10 Start Menu Layout
                string win10Path = Path.Combine(userProfilePath, @"AppData\Local\Microsoft\Windows\Shell\LayoutModification.xml");
                if (File.Exists(win10Path))
                {
                    Directory.CreateDirectory(userStartDir);
                    File.Copy(win10Path, Path.Combine(userStartDir, "LayoutModification.xml"), true);
                    copiedAny = true;
                }

                // Windows 11 Start Menu Pins (start.bin / start2.bin on Win11 22H2+)
                string win11LocalState = Path.Combine(userProfilePath, @"AppData\Local\Packages\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy\LocalState");
                foreach (var fileName in new[] { "start.bin", "start2.bin" })
                {
                    string src = Path.Combine(win11LocalState, fileName);
                    if (File.Exists(src))
                    {
                        Directory.CreateDirectory(userStartDir);
                        File.Copy(src, Path.Combine(userStartDir, fileName), true);
                        copiedAny = true;
                    }
                }

                if (copiedAny)
                    log?.Invoke($"Start Menu Layout: Backed up pins for '{username}'.");
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] Start Menu backup error for '{username}': {ex.Message}");
            }
        }

        public static void RestoreStartMenuPins(string sourceUsername, string targetUserProfilePath, string backupOrStagingRoot, Action<string>? log = null)
        {
            try
            {
                string perUserDir = PathSafety.EnsureChildPath(
                    Path.Combine(backupOrStagingRoot, "StartMenu"),
                    PathSafety.SanitizeFileName(sourceUsername));

                string sourceDir = Directory.Exists(perUserDir) ? perUserDir : backupOrStagingRoot;

                string srcWin10 = Path.Combine(sourceDir, "LayoutModification.xml");
                if (File.Exists(srcWin10))
                {
                    string targetWin10Dir = Path.Combine(targetUserProfilePath, @"AppData\Local\Microsoft\Windows\Shell");
                    Directory.CreateDirectory(targetWin10Dir);
                    File.Copy(srcWin10, Path.Combine(targetWin10Dir, "LayoutModification.xml"), true);
                    log?.Invoke("Start Menu Layout: Restored Windows 10 LayoutModification.xml.");
                }

                string targetWin11Dir = Path.Combine(targetUserProfilePath, @"AppData\Local\Packages\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy\LocalState");
                foreach (var fileName in new[] { "start.bin", "start2.bin" })
                {
                    string srcWin11 = Path.Combine(sourceDir, fileName);
                    if (File.Exists(srcWin11))
                    {
                        Directory.CreateDirectory(targetWin11Dir);
                        File.Copy(srcWin11, Path.Combine(targetWin11Dir, fileName), true);
                        log?.Invoke($"Start Menu Layout: Restored Windows 11 {fileName}.");
                    }
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] Start Menu restore error: {ex.Message}");
            }
        }
    }
}

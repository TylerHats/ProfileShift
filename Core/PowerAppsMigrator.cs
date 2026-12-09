using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using ProfileShift.Models;

namespace ProfileShift.Core
{
    public class SshFileEntry
    {
        public string FileName { get; set; } = string.Empty;
        public string ContentBase64 { get; set; } = string.Empty;
    }

    public static class PowerAppsMigrator
    {
        public static List<string> BackupUserPowerApps(
            string username,
            string userProfilePath,
            string backupDir,
            string passphrase,
            UserSelection selection,
            Action<string>? log = null)
        {
            var discoveredPsts = new List<string>();
            string userPowerDir = PathSafety.EnsureChildPath(
                Path.Combine(backupDir, "PowerApps"),
                PathSafety.SanitizeFileName(username));
            Directory.CreateDirectory(userPowerDir);

            bool exportedAny = false;

            // 1. RDP shortcuts (.rdp) & RDP MRU history
            try
            {
                string rdpDir = Path.Combine(userPowerDir, "RDP");
                string[] rdpSearchRoots = new[]
                {
                    Path.Combine(userProfilePath, "Desktop"),
                    Path.Combine(userProfilePath, "Documents"),
                    Path.Combine(userProfilePath, @"AppData\Roaming\Microsoft\Remote Desktop")
                };

                foreach (var root in rdpSearchRoots)
                {
                    if (!Directory.Exists(root)) continue;
                    foreach (var rdp in Directory.GetFiles(root, "*.rdp", SearchOption.TopDirectoryOnly))
                    {
                        Directory.CreateDirectory(rdpDir);
                        File.Copy(rdp, Path.Combine(rdpDir, Path.GetFileName(rdp)), true);
                        exportedAny = true;
                    }
                }

                if (RegistryHiveHelper.ExportSubKeyToRegFile(
                        username, userProfilePath,
                        @"Software\Microsoft\Terminal Server Client",
                        Path.Combine(userPowerDir, "RDP_History.reg"), log))
                {
                    exportedAny = true;
                }
            }
            catch { }

            // 2. Built-in Windows VPN Phonebook (user + machine)
            try
            {
                string userPbk = Path.Combine(userProfilePath, @"AppData\Roaming\Microsoft\Network\Connections\Pbk\rasphone.pbk");
                if (File.Exists(userPbk))
                {
                    File.Copy(userPbk, Path.Combine(userPowerDir, "rasphone_user.pbk"), true);
                    exportedAny = true;
                }

                string progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                string sysPbk = Path.Combine(progData, @"Microsoft\Network\Connections\Pbk\rasphone.pbk");
                if (File.Exists(sysPbk))
                {
                    string machineDir = Path.Combine(backupDir, "PowerApps", "_Machine");
                    Directory.CreateDirectory(machineDir);
                    File.Copy(sysPbk, Path.Combine(machineDir, "rasphone_system.pbk"), true);
                    exportedAny = true;
                }
            }
            catch { }

            // 3. PuTTY & WinSCP Registry Sessions
            try
            {
                if (RegistryHiveHelper.ExportSubKeyToRegFile(
                        username, userProfilePath,
                        @"Software\SimonTatham\PuTTY\Sessions",
                        Path.Combine(userPowerDir, "PuTTY_Sessions.reg"), log))
                {
                    exportedAny = true;
                }

                if (RegistryHiveHelper.ExportSubKeyToRegFile(
                        username, userProfilePath,
                        @"Software\Martin Prikryl\WinSCP 2\Sessions",
                        Path.Combine(userPowerDir, "WinSCP_Sessions.reg"), log))
                {
                    exportedAny = true;
                }
            }
            catch { }

            // 4. .ssh Config & Keys (Private keys encrypted via PortableEncryption when passphrase is provided)
            try
            {
                string sshSrc = Path.Combine(userProfilePath, ".ssh");
                if (Directory.Exists(sshSrc))
                {
                    var files = Directory.GetFiles(sshSrc, "*", SearchOption.TopDirectoryOnly);
                    if (files.Length > 0)
                    {
                        if (!string.IsNullOrEmpty(passphrase))
                        {
                            var entries = new List<SshFileEntry>();
                            foreach (var file in files)
                            {
                                byte[] bytes = File.ReadAllBytes(file);
                                try
                                {
                                    entries.Add(new SshFileEntry
                                    {
                                        FileName = Path.GetFileName(file),
                                        ContentBase64 = Convert.ToBase64String(bytes)
                                    });
                                }
                                finally
                                {
                                    CryptographicOperations.ZeroMemory(bytes);
                                }
                            }

                            string json = JsonSerializer.Serialize(entries);
                            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
                            try
                            {
                                PortableEncryption.EncryptToFile(jsonBytes, passphrase, Path.Combine(userPowerDir, "SshVault.dat"));
                            }
                            finally
                            {
                                CryptographicOperations.ZeroMemory(jsonBytes);
                            }

                            selection.SshKeysEncrypted = true;
                            exportedAny = true;
                            log?.Invoke($"  .ssh: Encrypted {entries.Count} file(s) for '{username}' into SshVault.dat.");
                        }
                        else
                        {
                            // Without a passphrase, only copy non-secret SSH metadata (config, known_hosts, *.pub)
                            string sshOut = Path.Combine(userPowerDir, "ssh_public");
                            foreach (var file in files)
                            {
                                string name = Path.GetFileName(file);
                                if (name.Equals("config", StringComparison.OrdinalIgnoreCase) ||
                                    name.Equals("known_hosts", StringComparison.OrdinalIgnoreCase) ||
                                    name.EndsWith(".pub", StringComparison.OrdinalIgnoreCase))
                                {
                                    Directory.CreateDirectory(sshOut);
                                    File.Copy(file, Path.Combine(sshOut, name), true);
                                    exportedAny = true;
                                }
                            }
                            log?.Invoke($"[Warning]   .ssh: No passphrase provided — skipped private keys for '{username}' (only copied config/known_hosts/.pub).");
                        }
                    }
                }
            }
            catch { }

            // 5. Windows Terminal & PowerShell Profiles + History
            try
            {
                string wtSettings = Path.Combine(userProfilePath, @"AppData\Local\Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json");
                if (File.Exists(wtSettings))
                {
                    File.Copy(wtSettings, Path.Combine(userPowerDir, "WindowsTerminal_settings.json"), true);
                    exportedAny = true;
                }

                string ps7Dir = Path.Combine(userProfilePath, @"Documents\PowerShell");
                string ps5Dir = Path.Combine(userProfilePath, @"Documents\WindowsPowerShell");
                CopyTopLevelConfigFiles(ps7Dir, Path.Combine(userPowerDir, "PowerShell7"), new[] { "*.ps1", "*.psm1", "*.psd1" }, ref exportedAny);
                CopyTopLevelConfigFiles(ps5Dir, Path.Combine(userPowerDir, "WindowsPowerShell"), new[] { "*.ps1", "*.psm1", "*.psd1" }, ref exportedAny);

                string psHistory = Path.Combine(userProfilePath, @"AppData\Roaming\Microsoft\Windows\PowerShell\PSReadLine\ConsoleHost_history.txt");
                if (File.Exists(psHistory))
                {
                    File.Copy(psHistory, Path.Combine(userPowerDir, "ConsoleHost_history.txt"), true);
                    exportedAny = true;
                }
            }
            catch { }

            // 6. VS Code User Config & Extension List
            try
            {
                string vsCodeUserDir = Path.Combine(userProfilePath, @"AppData\Roaming\Code\User");
                if (Directory.Exists(vsCodeUserDir))
                {
                    string vsDst = Path.Combine(userPowerDir, "VSCode");
                    foreach (var fname in new[] { "settings.json", "keybindings.json" })
                    {
                        string src = Path.Combine(vsCodeUserDir, fname);
                        if (File.Exists(src))
                        {
                            Directory.CreateDirectory(vsDst);
                            File.Copy(src, Path.Combine(vsDst, fname), true);
                            exportedAny = true;
                        }
                    }

                    string snippets = Path.Combine(vsCodeUserDir, "snippets");
                    if (Directory.Exists(snippets))
                    {
                        CopyTopLevelConfigFiles(snippets, Path.Combine(vsDst, "snippets"), new[] { "*" }, ref exportedAny);
                    }
                }

                if (string.Equals(username, Environment.UserName, StringComparison.OrdinalIgnoreCase))
                {
                    string? codeCmd = FindVsCodeCliPath();
                    if (!string.IsNullOrEmpty(codeCmd))
                    {
                        var extRes = ProcessRunner.Run("cmd.exe", new[] { "/c", codeCmd, "--list-extensions" }, TimeSpan.FromSeconds(15));
                        if (extRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(extRes.StdOut))
                        {
                            var exts = extRes.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                                .Select(x => x.Trim())
                                .Where(x => !string.IsNullOrEmpty(x))
                                .ToList();
                            selection.VsCodeExtensions = exts;
                            exportedAny = true;
                        }
                    }
                }
            }
            catch { }

            // 7. Outlook Classic Signatures, AutoComplete (RoamCache), Custom Dictionary & PST discovery
            try
            {
                string sigDir = Path.Combine(userProfilePath, @"AppData\Roaming\Microsoft\Signatures");
                CopyTopLevelConfigFiles(sigDir, Path.Combine(userPowerDir, "OutlookSignatures"), new[] { "*" }, ref exportedAny);

                string roamCache = Path.Combine(userProfilePath, @"AppData\Local\Microsoft\Outlook\RoamCache");
                CopyTopLevelConfigFiles(roamCache, Path.Combine(userPowerDir, "OutlookRoamCache"), new[] { "Stream_Autocomplete*.dat" }, ref exportedAny);

                string customDic = Path.Combine(userProfilePath, @"AppData\Roaming\Microsoft\UProof\CUSTOM.DIC");
                if (File.Exists(customDic))
                {
                    File.Copy(customDic, Path.Combine(userPowerDir, "CUSTOM.DIC"), true);
                    exportedAny = true;
                }

                foreach (var pstSearch in new[]
                {
                    Path.Combine(userProfilePath, @"Documents\Outlook Files"),
                    Path.Combine(userProfilePath, @"AppData\Local\Microsoft\Outlook")
                })
                {
                    if (Directory.Exists(pstSearch))
                    {
                        discoveredPsts.AddRange(Directory.GetFiles(pstSearch, "*.pst", SearchOption.TopDirectoryOnly));
                    }
                }
            }
            catch { }

            // 8. Sticky Notes (plum.sqlite + WAL/SHM) & Per-User Installed Fonts
            try
            {
                string stickyDir = Path.Combine(userProfilePath, @"AppData\Local\Packages\Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe\LocalState");
                foreach (var stickyFile in new[] { "plum.sqlite", "plum.sqlite-wal", "plum.sqlite-shm" })
                {
                    string stickySrcFile = Path.Combine(stickyDir, stickyFile);
                    if (File.Exists(stickySrcFile))
                    {
                        string stickyOutDir = Path.Combine(userPowerDir, "StickyNotes");
                        Directory.CreateDirectory(stickyOutDir);
                        File.Copy(stickySrcFile, Path.Combine(stickyOutDir, stickyFile), true);
                        exportedAny = true;
                    }
                }

                string fontsSrc = Path.Combine(userProfilePath, @"AppData\Local\Microsoft\Windows\Fonts");
                CopyTopLevelConfigFiles(fontsSrc, Path.Combine(userPowerDir, "UserFonts"), new[] { "*.ttf", "*.otf", "*.ttc" }, ref exportedAny);
            }
            catch { }

            selection.PowerAppsExported = exportedAny;
            if (exportedAny)
                log?.Invoke($"Power Apps Pack: Exported admin/dev/mail configurations for '{username}'.");
            if (discoveredPsts.Count > 0)
                log?.Invoke($"  Outlook PST archive(s) detected ({discoveredPsts.Count}): verify Documents/Outlook Files selection or VSS if open.");

            return discoveredPsts;
        }

        public static void RestoreUserPowerApps(
            string sourceUsername,
            string targetUserProfilePath,
            string stagingOrBackupDir,
            string passphrase,
            UserSelection? selection,
            Action<string>? log = null)
        {
            string userPowerDir = PathSafety.EnsureChildPath(
                Path.Combine(stagingOrBackupDir, "PowerApps"),
                PathSafety.SanitizeFileName(sourceUsername));

            if (!Directory.Exists(userPowerDir))
                return;

            log?.Invoke($"Restoring Power Apps Pack for '{sourceUsername}'...");

            // 1. RDP files & MRU
            try
            {
                string rdpDir = Path.Combine(userPowerDir, "RDP");
                if (Directory.Exists(rdpDir))
                {
                    string targetDocs = Path.Combine(targetUserProfilePath, "Documents");
                    Directory.CreateDirectory(targetDocs);
                    foreach (var rdp in Directory.GetFiles(rdpDir, "*.rdp"))
                        File.Copy(rdp, Path.Combine(targetDocs, Path.GetFileName(rdp)), true);
                }

                ImportRegFileIfExists(Path.Combine(userPowerDir, "RDP_History.reg"));
                ImportRegFileIfExists(Path.Combine(userPowerDir, "PuTTY_Sessions.reg"));
                ImportRegFileIfExists(Path.Combine(userPowerDir, "WinSCP_Sessions.reg"));
            }
            catch { }

            // 2. User VPN Phonebook
            try
            {
                string userPbkSrc = Path.Combine(userPowerDir, "rasphone_user.pbk");
                if (File.Exists(userPbkSrc))
                {
                    string dstDir = Path.Combine(targetUserProfilePath, @"AppData\Roaming\Microsoft\Network\Connections\Pbk");
                    Directory.CreateDirectory(dstDir);
                    File.Copy(userPbkSrc, Path.Combine(dstDir, "rasphone.pbk"), true);
                    log?.Invoke("  Restored user VPN phonebook (rasphone.pbk).");
                }
            }
            catch { }

            // 3. .ssh Vault or public files
            try
            {
                string sshTarget = Path.Combine(targetUserProfilePath, ".ssh");
                string sshVault = Path.Combine(userPowerDir, "SshVault.dat");
                if (File.Exists(sshVault))
                {
                    if (!string.IsNullOrEmpty(passphrase))
                    {
                        byte[]? jsonBytes = null;
                        try
                        {
                            jsonBytes = PortableEncryption.DecryptFromFile(sshVault, passphrase);
                            var entries = JsonSerializer.Deserialize<List<SshFileEntry>>(Encoding.UTF8.GetString(jsonBytes));
                            if (entries != null && entries.Count > 0)
                            {
                                Directory.CreateDirectory(sshTarget);
                                foreach (var entry in entries)
                                {
                                    string safePath = PathSafety.EnsureChildPath(sshTarget, PathSafety.SanitizeFileName(entry.FileName));
                                    byte[] raw = Convert.FromBase64String(entry.ContentBase64);
                                    try { File.WriteAllBytes(safePath, raw); }
                                    finally { CryptographicOperations.ZeroMemory(raw); }
                                }
                                log?.Invoke($"  Restored {entries.Count} encrypted .ssh file(s).");
                            }
                        }
                        catch (CryptographicException)
                        {
                            log?.Invoke("[Warning]   .ssh: Incorrect passphrase — skipped encrypted SSH keys.");
                        }
                        finally
                        {
                            if (jsonBytes != null) CryptographicOperations.ZeroMemory(jsonBytes);
                        }
                    }
                    else
                    {
                        log?.Invoke("[Warning]   .ssh: SshVault.dat found but no passphrase supplied — skipped SSH private keys.");
                    }
                }
                else
                {
                    string sshPublic = Path.Combine(userPowerDir, "ssh_public");
                    if (Directory.Exists(sshPublic))
                    {
                        Directory.CreateDirectory(sshTarget);
                        foreach (var f in Directory.GetFiles(sshPublic))
                            File.Copy(f, Path.Combine(sshTarget, Path.GetFileName(f)), true);
                    }
                }
            }
            catch { }

            // 4. Windows Terminal, PowerShell, VS Code
            try
            {
                string wtSrc = Path.Combine(userPowerDir, "WindowsTerminal_settings.json");
                if (File.Exists(wtSrc))
                {
                    string wtDstDir = Path.Combine(targetUserProfilePath, @"AppData\Local\Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState");
                    Directory.CreateDirectory(wtDstDir);
                    File.Copy(wtSrc, Path.Combine(wtDstDir, "settings.json"), true);
                }

                RestoreFolderIfExists(Path.Combine(userPowerDir, "PowerShell7"), Path.Combine(targetUserProfilePath, @"Documents\PowerShell"));
                RestoreFolderIfExists(Path.Combine(userPowerDir, "WindowsPowerShell"), Path.Combine(targetUserProfilePath, @"Documents\WindowsPowerShell"));

                string psHist = Path.Combine(userPowerDir, "ConsoleHost_history.txt");
                if (File.Exists(psHist))
                {
                    string histDst = Path.Combine(targetUserProfilePath, @"AppData\Roaming\Microsoft\Windows\PowerShell\PSReadLine");
                    Directory.CreateDirectory(histDst);
                    File.Copy(psHist, Path.Combine(histDst, "ConsoleHost_history.txt"), true);
                }

                RestoreFolderIfExists(Path.Combine(userPowerDir, "VSCode"), Path.Combine(targetUserProfilePath, @"AppData\Roaming\Code\User"));
                if (selection?.VsCodeExtensions != null && selection.VsCodeExtensions.Count > 0)
                {
                    string? codeCmd = FindVsCodeCliPath();
                    if (!string.IsNullOrEmpty(codeCmd))
                    {
                        foreach (var extId in selection.VsCodeExtensions)
                        {
                            if (!Regex.IsMatch(extId, @"^[A-Za-z0-9_.\-]+$")) continue;
                            ProcessRunner.Run("cmd.exe", new[] { "/c", codeCmd, "--install-extension", extId }, TimeSpan.FromSeconds(30));
                        }
                    }
                }
            }
            catch { }

            // 5. Outlook Signatures / RoamCache / Dictionary / Sticky Notes / Fonts
            try
            {
                RestoreFolderIfExists(Path.Combine(userPowerDir, "OutlookSignatures"), Path.Combine(targetUserProfilePath, @"AppData\Roaming\Microsoft\Signatures"));
                RestoreFolderIfExists(Path.Combine(userPowerDir, "OutlookRoamCache"), Path.Combine(targetUserProfilePath, @"AppData\Local\Microsoft\Outlook\RoamCache"));

                string dicSrc = Path.Combine(userPowerDir, "CUSTOM.DIC");
                if (File.Exists(dicSrc))
                {
                    string dicDst = Path.Combine(targetUserProfilePath, @"AppData\Roaming\Microsoft\UProof");
                    Directory.CreateDirectory(dicDst);
                    File.Copy(dicSrc, Path.Combine(dicDst, "CUSTOM.DIC"), true);
                }

                string stickyDstDir = Path.Combine(targetUserProfilePath, @"AppData\Local\Packages\Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe\LocalState");
                string stickyDirSrc = Path.Combine(userPowerDir, "StickyNotes");
                if (Directory.Exists(stickyDirSrc))
                {
                    RestoreFolderIfExists(stickyDirSrc, stickyDstDir);
                }
                else
                {
                    string legacyStickySrc = Path.Combine(userPowerDir, "StickyNotes_plum.sqlite");
                    if (File.Exists(legacyStickySrc))
                    {
                        Directory.CreateDirectory(stickyDstDir);
                        File.Copy(legacyStickySrc, Path.Combine(stickyDstDir, "plum.sqlite"), true);
                    }
                }

                string targetFontsDir = Path.Combine(targetUserProfilePath, @"AppData\Local\Microsoft\Windows\Fonts");
                RestoreFolderIfExists(Path.Combine(userPowerDir, "UserFonts"), targetFontsDir);
                RegisterUserFonts(targetFontsDir, log);
            }
            catch { }
        }

        public static void RestoreMachinePowerApps(string stagingOrBackupDir, Action<string>? log = null)
        {
            try
            {
                string sysPbkSrc = Path.Combine(stagingOrBackupDir, "PowerApps", "_Machine", "rasphone_system.pbk");
                if (File.Exists(sysPbkSrc))
                {
                    string progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                    string dstDir = Path.Combine(progData, @"Microsoft\Network\Connections\Pbk");
                    Directory.CreateDirectory(dstDir);
                    File.Copy(sysPbkSrc, Path.Combine(dstDir, "rasphone.pbk"), true);
                    log?.Invoke("  Restored system-wide VPN phonebook.");
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] System VPN phonebook restore skipped: {ex.Message}");
            }
        }

        public static bool ExportWingetList(string backupDir, Action<string>? log = null)
        {
            try
            {
                string outFile = Path.Combine(backupDir, "winget_apps.json");
                var res = ProcessRunner.Run(
                    "winget.exe",
                    new[] { "export", "-o", outFile, "--accept-source-agreements" },
                    TimeSpan.FromSeconds(45));

                if (File.Exists(outFile) && new FileInfo(outFile).Length > 10)
                {
                    log?.Invoke("Winget: Exported installed package manifest (winget_apps.json).");
                    return true;
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] Winget export skipped: {ex.Message}");
            }
            return false;
        }

        private static void CopyTopLevelConfigFiles(string srcDir, string dstDir, string[] patterns, ref bool exportedAny)
        {
            if (!Directory.Exists(srcDir)) return;
            foreach (var pat in patterns)
            {
                foreach (var file in Directory.GetFiles(srcDir, pat, SearchOption.TopDirectoryOnly))
                {
                    Directory.CreateDirectory(dstDir);
                    File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), true);
                    exportedAny = true;
                }
            }
        }

        private static void RestoreFolderIfExists(string srcDir, string dstDir)
        {
            if (!Directory.Exists(srcDir)) return;
            Directory.CreateDirectory(dstDir);
            foreach (var file in Directory.GetFiles(srcDir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(srcDir, file);
                string dst = PathSafety.EnsureChildPath(dstDir, rel);
                string? parent = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                File.Copy(file, dst, true);
            }
        }

        private static string? FindVsCodeCliPath()
        {
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

            foreach (var candidate in new[]
            {
                Path.Combine(localApp, @"Programs\Microsoft VS Code\bin\code.cmd"),
                Path.Combine(progFiles, @"Microsoft VS Code\bin\code.cmd"),
                Path.Combine(progFilesX86, @"Microsoft VS Code\bin\code.cmd")
            })
            {
                if (File.Exists(candidate))
                    return candidate;
            }

            return null;
        }

        private static void RegisterUserFonts(string targetFontsDir, Action<string>? log)
        {
            if (!Directory.Exists(targetFontsDir)) return;
            try
            {
                var fontFiles = Directory.GetFiles(targetFontsDir, "*.*", SearchOption.TopDirectoryOnly)
                    .Where(f => f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".otf", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (fontFiles.Count == 0) return;

                using RegistryKey fontsKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Fonts");
                foreach (var fontPath in fontFiles)
                {
                    string fileName = Path.GetFileName(fontPath);
                    string fontTitle = Path.GetFileNameWithoutExtension(fontPath) + " (TrueType)";
                    fontsKey.SetValue(fontTitle, fontPath, RegistryValueKind.String);
                }
                log?.Invoke($"  Registered {fontFiles.Count} per-user font(s).");
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] Font registration skipped: {ex.Message}");
            }
        }

        private static void ImportRegFileIfExists(string regFilePath)
        {
            if (File.Exists(regFilePath))
            {
                ProcessRunner.Run("reg.exe", new[] { "import", regFilePath }, TimeSpan.FromSeconds(10));
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ProfileShift.Models;

namespace ProfileShift.Core
{
    public class BrowserPasswordExportResult
    {
        public int ExportedCount { get; set; }
        public List<string> V20BlockedBrowsers { get; set; } = new List<string>();
        public List<string> RunningBrowsers { get; set; } = new List<string>();
    }

    public class BrowserPasswordImportResult
    {
        public int ImportedEntriesCount { get; set; }
        public string TempCsvDirectory { get; set; } = string.Empty;
        public List<string> GeneratedCsvFiles { get; set; } = new List<string>();
    }

    public static class BrowserPasswordExporter
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct DATA_BLOB
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool CryptUnprotectData(
            ref DATA_BLOB pDataIn,
            IntPtr ppszDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            uint dwFlags,
            ref DATA_BLOB pDataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private static readonly (string Name, string RelativeUserDataPath, string ExeName, bool SingleRootProfileSupported)[] ChromiumBrowsers = new[]
        {
            ("Google Chrome",   @"AppData\Local\Google\Chrome\User Data",               "chrome.exe",  false),
            ("Microsoft Edge",  @"AppData\Local\Microsoft\Edge\User Data",              "msedge.exe",  false),
            ("Brave Browser",   @"AppData\Local\BraveSoftware\Brave-Browser\User Data", "brave.exe",   false),
            ("Vivaldi",         @"AppData\Local\Vivaldi\User Data",                     "vivaldi.exe", false),
            ("Opera",           @"AppData\Roaming\Opera Software\Opera Stable",         "opera.exe",   true),
            ("Opera GX",        @"AppData\Roaming\Opera Software\Opera GX Stable",      "opera.exe",   true),
            ("Arc",             @"AppData\Local\Packages\TheBrowserCompany.Arc_ttt1ap7aakyb4\LocalCache\Local\Arc\User Data", "Arc.exe", false),
        };

        public static BrowserPasswordExportResult ExportPasswordsNativeDetailed(
            string userProfilePath,
            string backupDir,
            string passphrase,
            Action<string>? log = null)
        {
            var exportResult = new BrowserPasswordExportResult();
            if (string.IsNullOrEmpty(passphrase))
            {
                log?.Invoke("[Error] Browser Passwords: Passphrase is required to encrypt exported passwords.");
                return exportResult;
            }

            var allPasswords = new List<BrowserPasswordEntry>();

            foreach (var browser in ChromiumBrowsers)
            {
                string userDataPath = Path.Combine(userProfilePath, browser.RelativeUserDataPath);
                if (!Directory.Exists(userDataPath))
                    continue;

                string processName = Path.GetFileNameWithoutExtension(browser.ExeName);
                var runningProcesses = Process.GetProcessesByName(processName);
                try
                {
                    if (runningProcesses.Length > 0)
                    {
                        log?.Invoke($"[Warning]   {browser.Name}: Browser is running — close it first or use Browser-Assisted mode. Skipping.");
                        exportResult.RunningBrowsers.Add(browser.Name);
                        continue;
                    }
                }
                finally
                {
                    foreach (var p in runningProcesses) p.Dispose();
                }

                try
                {
                    var (masterKey, hasAppBoundOnlyKey) = ExtractChromiumMasterKey(userDataPath);
                    if (masterKey == null)
                    {
                        if (hasAppBoundOnlyKey)
                        {
                            log?.Invoke($"[Warning]   {browser.Name}: Uses Chrome/Edge v20 App-Bound Encryption — native export cannot bypass v20; use Browser-Assisted mode.");
                            exportResult.V20BlockedBrowsers.Add(browser.Name);
                        }
                        else
                        {
                            log?.Invoke($"[Warning]   {browser.Name}: Could not extract master key. Skipping.");
                        }
                        continue;
                    }

                    try
                    {
                        var profiles = GetChromiumProfiles(userDataPath, browser.SingleRootProfileSupported);
                        int browserTotal = 0;
                        int browserV20Blocked = 0;

                        foreach (var (profileDir, profileName) in profiles)
                        {
                            string loginDataPath = Path.Combine(profileDir, "Login Data");
                            if (!File.Exists(loginDataPath))
                                continue;

                            var (passwords, v20Blocked) = ExtractPasswordsFromLoginData(loginDataPath, masterKey, browser.Name, profileName, log);
                            allPasswords.AddRange(passwords);
                            browserTotal += passwords.Count;
                            browserV20Blocked += v20Blocked;
                        }

                        if (browserV20Blocked > 0)
                        {
                            exportResult.V20BlockedBrowsers.Add(browser.Name);
                            log?.Invoke($"[Warning]   {browser.Name}: {browserV20Blocked} entry/entries use App-Bound Encryption (v20) and could not be decrypted natively — use Browser-Assisted mode to export those.");
                        }

                        log?.Invoke($"  {browser.Name}: Exported {browserTotal} passwords from {profiles.Count} profile(s).");
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(masterKey);
                    }
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[Warning]   {browser.Name}: Error during export — {ex.Message}");
                }
            }

            if (allPasswords.Count == 0)
            {
                log?.Invoke("Browser Passwords: No passwords exported natively.");
                return exportResult;
            }

            string json = JsonSerializer.Serialize(allPasswords, new JsonSerializerOptions { WriteIndented = true });
            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
            try
            {
                PortableEncryption.EncryptToFile(jsonBytes, passphrase, Path.Combine(backupDir, "BrowserPasswords.dat"));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(jsonBytes);
            }

            exportResult.ExportedCount = allPasswords.Count;
            log?.Invoke($"Browser Passwords: Exported {allPasswords.Count} total passwords (AES-256-GCM encrypted).");
            return exportResult;
        }

        public static int ExportPasswordsNative(string userProfilePath, string backupDir, string passphrase, Action<string>? log = null)
        {
            return ExportPasswordsNativeDetailed(userProfilePath, backupDir, passphrase, log).ExportedCount;
        }

        private static (byte[]? MasterKey, bool HasAppBoundOnlyKey) ExtractChromiumMasterKey(string userDataPath)
        {
            string localStatePath = Path.Combine(userDataPath, "Local State");
            if (!File.Exists(localStatePath))
                return (null, false);

            string localStateJson = File.ReadAllText(localStatePath);
            using var doc = JsonDocument.Parse(localStateJson);

            if (!doc.RootElement.TryGetProperty("os_crypt", out var osCrypt))
                return (null, false);

            bool hasAppBound = osCrypt.TryGetProperty("app_bound_encrypted_key", out _);

            if (!osCrypt.TryGetProperty("encrypted_key", out var encKeyElement))
                return (null, hasAppBound);

            string encKeyBase64 = encKeyElement.GetString() ?? string.Empty;
            if (string.IsNullOrEmpty(encKeyBase64))
                return (null, hasAppBound);

            byte[] encKeyBytes = Convert.FromBase64String(encKeyBase64);
            if (encKeyBytes.Length < 5)
                return (null, hasAppBound);

            byte[] dpapiBlob = new byte[encKeyBytes.Length - 5];
            Array.Copy(encKeyBytes, 5, dpapiBlob, 0, dpapiBlob.Length);

            return (DpapiDecrypt(dpapiBlob), hasAppBound);
        }

        private static byte[]? DpapiDecrypt(byte[] encryptedData)
        {
            var dataIn = new DATA_BLOB();
            var dataOut = new DATA_BLOB();

            IntPtr encPtr = Marshal.AllocHGlobal(encryptedData.Length);
            try
            {
                Marshal.Copy(encryptedData, 0, encPtr, encryptedData.Length);
                dataIn.pbData = encPtr;
                dataIn.cbData = encryptedData.Length;

                if (!CryptUnprotectData(ref dataIn, IntPtr.Zero, IntPtr.Zero,
                    IntPtr.Zero, IntPtr.Zero, 0, ref dataOut))
                {
                    return null;
                }

                byte[] result = new byte[dataOut.cbData];
                Marshal.Copy(dataOut.pbData, result, 0, dataOut.cbData);
                LocalFree(dataOut.pbData);
                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(encPtr);
            }
        }

        private static List<(string Path, string Name)> GetChromiumProfiles(string userDataPath, bool singleRootProfileSupported)
        {
            var profiles = new List<(string, string)>();

            // Opera / Opera GX store Login Data directly inside the root profile directory
            if (singleRootProfileSupported && File.Exists(Path.Combine(userDataPath, "Login Data")))
            {
                profiles.Add((userDataPath, "Default"));
            }

            string defaultProfile = Path.Combine(userDataPath, "Default");
            if (Directory.Exists(defaultProfile) && !profiles.Any(p => string.Equals(p.Item1, defaultProfile, StringComparison.OrdinalIgnoreCase)))
            {
                profiles.Add((defaultProfile, "Default"));
            }

            try
            {
                foreach (var dir in Directory.GetDirectories(userDataPath, "Profile *"))
                {
                    string dirName = Path.GetFileName(dir);
                    profiles.Add((dir, dirName));
                }
            }
            catch { }

            return profiles;
        }

        private static (List<BrowserPasswordEntry> Passwords, int V20BlockedCount) ExtractPasswordsFromLoginData(
            string loginDataPath, byte[] masterKey, string browserName, string profileName, Action<string>? log = null)
        {
            var passwords = new List<BrowserPasswordEntry>();
            int v20Blocked = 0;

            string tempCopy = Path.Combine(Path.GetTempPath(), $"ProfileShift_LoginData_{Guid.NewGuid():N}.db");

            try
            {
                File.Copy(loginDataPath, tempCopy, true);

                using var connection = new SqliteConnection($"Data Source={tempCopy};Mode=ReadOnly");
                connection.Open();

                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT origin_url, username_value, password_value FROM logins WHERE password_value IS NOT NULL AND length(password_value) > 0";

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    string url = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                    string username = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);

                    if (reader.IsDBNull(2)) continue;
                    byte[] encPassword = (byte[])reader.GetValue(2);

                    if (encPassword.Length == 0)
                        continue;

                    var (decrypted, isV20Failure) = DecryptChromiumPassword(encPassword, masterKey);
                    if (isV20Failure)
                    {
                        v20Blocked++;
                        continue;
                    }
                    if (string.IsNullOrEmpty(decrypted))
                        continue;

                    passwords.Add(new BrowserPasswordEntry
                    {
                        Browser = browserName,
                        ProfileName = profileName,
                        Url = url,
                        Username = username,
                        Password = decrypted
                    });
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning]     {browserName}/{profileName}: Error reading Login Data — {ex.Message}");
            }
            finally
            {
                PortableEncryption.SecureDeleteFile(tempCopy);
            }

            return (passwords, v20Blocked);
        }

        private static (string? Plaintext, bool IsV20Failure) DecryptChromiumPassword(byte[] encPassword, byte[] masterKey)
        {
            bool isV20 = encPassword.Length > 3 &&
                         encPassword[0] == 'v' &&
                         encPassword[1] == '2' &&
                         encPassword[2] == '0';
            bool isV10 = encPassword.Length > 3 &&
                         encPassword[0] == 'v' &&
                         encPassword[1] == '1' &&
                         encPassword[2] == '0';

            try
            {
                if (isV10 || isV20)
                {
                    const int nonceLength = 12;
                    const int tagLength = 16;

                    if (encPassword.Length <= 3 + nonceLength + tagLength)
                        return (null, isV20);

                    byte[] nonce = new byte[nonceLength];
                    Array.Copy(encPassword, 3, nonce, 0, nonceLength);

                    int ciphertextLength = encPassword.Length - 3 - nonceLength - tagLength;
                    byte[] ciphertext = new byte[ciphertextLength];
                    Array.Copy(encPassword, 3 + nonceLength, ciphertext, 0, ciphertextLength);

                    byte[] tag = new byte[tagLength];
                    Array.Copy(encPassword, encPassword.Length - tagLength, tag, 0, tagLength);

                    byte[] plaintext = new byte[ciphertextLength];
                    try
                    {
                        using var aesGcm = new AesGcm(masterKey, tagLength);
                        aesGcm.Decrypt(nonce, ciphertext, tag, plaintext);
                        return (Encoding.UTF8.GetString(plaintext), false);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(plaintext);
                    }
                }
                else
                {
                    byte[]? decrypted = DpapiDecrypt(encPassword);
                    if (decrypted == null) return (null, false);
                    try
                    {
                        return (Encoding.UTF8.GetString(decrypted), false);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(decrypted);
                    }
                }
            }
            catch (CryptographicException)
            {
                return (null, isV20);
            }
            catch
            {
                return (null, false);
            }
        }

        // --- Browser-Assisted Mode ---

        public static List<(string Browser, string Profile, string ExePath)> GetBrowserProfilesForAssistedExport(string userProfilePath)
        {
            var results = new List<(string, string, string)>();

            foreach (var browser in ChromiumBrowsers)
            {
                string userDataPath = Path.Combine(userProfilePath, browser.RelativeUserDataPath);
                if (!Directory.Exists(userDataPath))
                    continue;

                string? exePath = FindBrowserExecutable(browser.ExeName);
                if (exePath == null)
                    continue;

                var profiles = GetChromiumProfiles(userDataPath, browser.SingleRootProfileSupported);
                foreach (var (_, profileName) in profiles)
                {
                    results.Add((browser.Name, profileName, exePath));
                }
            }

            return results;
        }

        public static void OpenBrowserPasswordPage(string browserName, string profileName, string exePath)
        {
            string passwordUrl = GetPasswordSettingsUrl(browserName, isImport: false);

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    UseShellExecute = false
                };
                if (!string.IsNullOrWhiteSpace(profileName) && !browserName.StartsWith("Opera", StringComparison.OrdinalIgnoreCase))
                {
                    psi.ArgumentList.Add($"--profile-directory={profileName}");
                }
                psi.ArgumentList.Add(passwordUrl);
                Process.Start(psi);
            }
            catch { }
        }

        /// <summary>
        /// Collects manually exported CSV files since `sessionStartTimeUtc`, parses them using RFC-4180
        /// multi-line CSV logic, encrypts them into BrowserPasswords.dat, and shreds the plaintext CSVs
        /// before Robocopy runs so plaintext passwords are never copied into the backup files tree.
        /// </summary>
        public static int CollectAssistedExportCSVs(
            string backupDir,
            string passphrase,
            Action<string>? log = null,
            DateTime? sessionStartTimeUtc = null)
        {
            if (string.IsNullOrEmpty(passphrase))
            {
                log?.Invoke("[Error] Browser Passwords: Passphrase is required to encrypt exported passwords.");
                return 0;
            }

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] searchDirs = new[]
            {
                Path.Combine(userProfile, "Downloads"),
                Path.Combine(userProfile, "Desktop"),
                userProfile
            };

            string[] csvPatterns = new[]
            {
                "*passwords*.csv",
                "*Passwords*.csv",
                "Chrome Passwords*.csv",
                "Edge Passwords*.csv",
                "Brave Passwords*.csv",
                "Opera Passwords*.csv",
                "Vivaldi Passwords*.csv",
                "Arc Passwords*.csv",
            };

            var collected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            DateTime cutoffUtc = sessionStartTimeUtc ?? DateTime.UtcNow.AddMinutes(-30);

            foreach (var dir in searchDirs)
            {
                if (!Directory.Exists(dir)) continue;

                foreach (var pattern in csvPatterns)
                {
                    try
                    {
                        foreach (var file in Directory.GetFiles(dir, pattern))
                        {
                            var info = new FileInfo(file);
                            if (info.LastWriteTimeUtc >= cutoffUtc || info.CreationTimeUtc >= cutoffUtc)
                            {
                                collected.Add(file);
                            }
                        }
                    }
                    catch { }
                }
            }

            if (collected.Count == 0)
            {
                log?.Invoke("[Warning] Browser Passwords: No exported CSV files found in Downloads/Desktop.");
                return 0;
            }

            var allEntries = new List<BrowserPasswordEntry>();
            var parsedCsvPaths = new List<string>();
            foreach (var csvPath in collected)
            {
                try
                {
                    string content = File.ReadAllText(csvPath, Encoding.UTF8);
                    var records = ParseCsvRecords(content);
                    int entriesBefore = allEntries.Count;

                    // Header: name,url,username,password,note
                    for (int i = 1; i < records.Count; i++)
                    {
                        var fields = records[i];
                        if (fields.Length >= 4 && (!string.IsNullOrEmpty(fields[1]) || !string.IsNullOrEmpty(fields[3])))
                        {
                            allEntries.Add(new BrowserPasswordEntry
                            {
                                Browser = GuessSourceBrowser(csvPath),
                                ProfileName = "Default",
                                Url = fields[1],
                                Username = fields[2],
                                Password = fields[3]
                            });
                        }
                    }

                    if (allEntries.Count > entriesBefore)
                    {
                        parsedCsvPaths.Add(csvPath);
                        log?.Invoke($"  Parsed {allEntries.Count - entriesBefore} password(s) from: {Path.GetFileName(csvPath)}");
                    }
                    else
                    {
                        log?.Invoke($"[Warning]   No password entries found in CSV (leaving file untouched): {Path.GetFileName(csvPath)}");
                    }
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[Warning]   Error reading CSV {Path.GetFileName(csvPath)}: {ex.Message}");
                }
            }

            if (allEntries.Count > 0)
            {
                string json = JsonSerializer.Serialize(allEntries, new JsonSerializerOptions { WriteIndented = true });
                byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
                try
                {
                    PortableEncryption.EncryptToFile(jsonBytes, passphrase, Path.Combine(backupDir, "BrowserPasswords.dat"));
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[Error] Browser Passwords: Failed to write encrypted vault — source CSVs were NOT deleted: {ex.Message}");
                    return 0;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(jsonBytes);
                }

                // Shred source CSVs ONLY after the encrypted vault has been written successfully
                foreach (var csvPath in parsedCsvPaths)
                {
                    PortableEncryption.SecureDeleteFile(csvPath);
                    log?.Invoke($"  Shredded source CSV: {Path.GetFileName(csvPath)}");
                }

                log?.Invoke($"Browser Passwords: Collected & encrypted {allEntries.Count} passwords from {parsedCsvPaths.Count} CSV file(s).");
            }

            return allEntries.Count;
        }

        // --- Restore / Import ---

        public static BrowserPasswordImportResult ImportBrowserPasswords(
            string stagingDir,
            string passphrase,
            Action<string>? log = null,
            bool autoOpenBrowsers = true)
        {
            var result = new BrowserPasswordImportResult();
            string importPath = Path.Combine(stagingDir, "BrowserPasswords.dat");
            if (!File.Exists(importPath))
            {
                log?.Invoke("Browser Passwords: No export file found — skipping import.");
                return result;
            }

            byte[]? jsonBytes = null;
            try
            {
                jsonBytes = PortableEncryption.DecryptFromFile(importPath, passphrase);
                string json = Encoding.UTF8.GetString(jsonBytes);

                var allEntries = JsonSerializer.Deserialize<List<BrowserPasswordEntry>>(json);
                if (allEntries == null || allEntries.Count == 0)
                {
                    log?.Invoke("Browser Passwords: Export file was empty.");
                    return result;
                }

                // Group by both Browser and ProfileName so multi-profile sets stay separate
                var grouped = allEntries.GroupBy(e => (e.Browser, Profile: string.IsNullOrWhiteSpace(e.ProfileName) ? "Default" : e.ProfileName));
                string tempDir = Path.Combine(Path.GetTempPath(), $"ProfileShift_PwImport_{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempDir);
                result.TempCsvDirectory = tempDir;

                foreach (var group in grouped)
                {
                    string safeBrowser = PathSafety.SanitizeFileName(group.Key.Browser);
                    string safeProfile = PathSafety.SanitizeFileName(group.Key.Profile);
                    string csvPath = Path.Combine(tempDir, $"Passwords_{safeBrowser}_{safeProfile}.csv");

                    var sb = new StringBuilder();
                    sb.AppendLine("name,url,username,password,note");

                    foreach (var entry in group)
                    {
                        string name = Uri.TryCreate(entry.Url, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host)
                            ? uri.Host
                            : entry.Url;
                        if (string.IsNullOrEmpty(name)) name = "Saved Password";
                        sb.AppendLine($"{EscapeCsv(name)},{EscapeCsv(entry.Url)},{EscapeCsv(entry.Username)},{EscapeCsv(entry.Password)},");
                    }

                    File.WriteAllText(csvPath, sb.ToString(), Encoding.UTF8);
                    result.GeneratedCsvFiles.Add(csvPath);
                    log?.Invoke($"  Created import CSV for {group.Key.Browser} ({group.Key.Profile}): {group.Count()} passwords");

                    if (autoOpenBrowsers)
                    {
                        string? exePath = FindBrowserExecutable(GetExeNameForBrowser(group.Key.Browser));
                        if (exePath != null)
                        {
                            string passwordUrl = GetPasswordSettingsUrl(group.Key.Browser, isImport: true);
                            try
                            {
                                var psi = new ProcessStartInfo
                                {
                                    FileName = exePath,
                                    UseShellExecute = false
                                };
                                if (!group.Key.Browser.StartsWith("Opera", StringComparison.OrdinalIgnoreCase) &&
                                    !group.Key.Profile.Equals("Exported", StringComparison.OrdinalIgnoreCase))
                                {
                                    psi.ArgumentList.Add($"--profile-directory={group.Key.Profile}");
                                }
                                psi.ArgumentList.Add(passwordUrl);
                                Process.Start(psi);
                                log?.Invoke($"  Opened {group.Key.Browser} ({group.Key.Profile}) password settings — import CSV: {csvPath}");
                            }
                            catch { }
                        }
                    }
                }

                result.ImportedEntriesCount = allEntries.Count;
                log?.Invoke($"Browser Passwords: {allEntries.Count} passwords ready for import in: {tempDir}");
            }
            catch (CryptographicException)
            {
                log?.Invoke("[Error] Browser Passwords: Incorrect passphrase — cannot decrypt export file. Skipping.");
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Error] Browser Passwords: Import error — {ex.Message}");
            }
            finally
            {
                if (jsonBytes != null) CryptographicOperations.ZeroMemory(jsonBytes);
            }

            return result;
        }

        // --- Utility Methods ---

        public static List<string> GetDetectedBrowsersWithPasswords(string userProfilePath)
        {
            var detected = new List<string>();
            foreach (var browser in ChromiumBrowsers)
            {
                string userDataPath = Path.Combine(userProfilePath, browser.RelativeUserDataPath);
                if (!Directory.Exists(userDataPath))
                    continue;

                var profiles = GetChromiumProfiles(userDataPath, browser.SingleRootProfileSupported);
                bool hasLoginData = profiles.Any(p => File.Exists(Path.Combine(p.Path, "Login Data")));
                if (hasLoginData)
                    detected.Add(browser.Name);
            }
            return detected;
        }

        private static string GetPasswordSettingsUrl(string browserName, bool isImport)
        {
            return browserName switch
            {
                "Google Chrome"  => isImport ? "chrome://password-manager/settings" : "chrome://password-manager/passwords",
                "Microsoft Edge" => "edge://settings/passwords",
                "Brave Browser"  => "brave://settings/passwords",
                "Vivaldi"        => "vivaldi://settings/passwords",
                "Opera"          => "opera://settings/passwords",
                "Opera GX"       => "opera://settings/passwords",
                "Arc"            => "chrome://password-manager/settings",
                _                => "about:settings"
            };
        }

        private static string? FindBrowserExecutable(string exeName)
        {
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

            if (exeName.Equals("Arc.exe", StringComparison.OrdinalIgnoreCase))
            {
                string[] arcCandidates = new[]
                {
                    Path.Combine(localApp, "Microsoft", "WindowsApps", "Arc.exe"),
                    Path.Combine(localApp, "Microsoft", "WindowsApps", "TheBrowserCompany.Arc_ttt1ap7aakyb4", "Arc.exe"),
                    Path.Combine(localApp, "Programs", "Arc", "Arc.exe"),
                    Path.Combine(localApp, "Arc", "Application", "Arc.exe"),
                };

                foreach (var candidate in arcCandidates)
                {
                    if (File.Exists(candidate))
                        return candidate;
                }

                string winAppsDir = Path.Combine(programFiles, "WindowsApps");
                if (Directory.Exists(winAppsDir))
                {
                    try
                    {
                        foreach (var pkgDir in Directory.GetDirectories(winAppsDir, "TheBrowserCompany.Arc_*"))
                        {
                            string candidate = Path.Combine(pkgDir, "Arc.exe");
                            if (File.Exists(candidate))
                                return candidate;
                        }
                    }
                    catch { }
                }

                return null;
            }

            string[] searchPaths = new[]
            {
                Path.Combine(programFiles, "Google", "Chrome", "Application"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application"),
                Path.Combine(programFiles, "Microsoft", "Edge", "Application"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application"),
                Path.Combine(programFiles, "BraveSoftware", "Brave-Browser", "Application"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "BraveSoftware", "Brave-Browser", "Application"),
                Path.Combine(localApp, "Vivaldi", "Application"),
                Path.Combine(programFiles, "Opera"),
                Path.Combine(localApp, "Programs", "Opera"),
                Path.Combine(localApp, "Programs", "Opera GX"),
            };

            foreach (var searchPath in searchPaths)
            {
                string fullPath = Path.Combine(searchPath, exeName);
                if (File.Exists(fullPath))
                    return fullPath;

                if (Directory.Exists(searchPath))
                {
                    try
                    {
                        foreach (var dir in Directory.GetDirectories(searchPath))
                        {
                            fullPath = Path.Combine(dir, exeName);
                            if (File.Exists(fullPath))
                                return fullPath;
                        }
                    }
                    catch { }
                }
            }

            return null;
        }

        private static string GetExeNameForBrowser(string browserName)
        {
            return browserName switch
            {
                "Google Chrome"  => "chrome.exe",
                "Microsoft Edge" => "msedge.exe",
                "Brave Browser"  => "brave.exe",
                "Vivaldi"        => "vivaldi.exe",
                "Opera"          => "opera.exe",
                "Opera GX"       => "opera.exe",
                "Arc"            => "Arc.exe",
                _                => "chrome.exe"
            };
        }

        private static string GuessSourceBrowser(string csvPath)
        {
            string fileName = Path.GetFileName(csvPath).ToLowerInvariant();
            if (fileName.Contains("chrome")) return "Google Chrome";
            if (fileName.Contains("edge")) return "Microsoft Edge";
            if (fileName.Contains("brave")) return "Brave Browser";
            if (fileName.Contains("vivaldi")) return "Vivaldi";
            if (fileName.Contains("opera gx")) return "Opera GX";
            if (fileName.Contains("opera")) return "Opera";
            if (fileName.Contains("arc")) return "Arc";
            return "Google Chrome";
        }

        private static string EscapeCsv(string value)
        {
            if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
                return $"\"{value.Replace("\"", "\"\"")}\"";
            return value;
        }

        /// <summary>
        /// Full RFC-4180 compliant multi-line CSV parser so quoted fields containing embedded newlines
        /// (such as password manager `note` columns) never break record parsing.
        /// </summary>
        public static List<string[]> ParseCsvRecords(string csvContent)
        {
            var records = new List<string[]>();
            if (string.IsNullOrEmpty(csvContent))
                return records;

            var currentRecord = new List<string>();
            var currentField = new StringBuilder();
            bool inQuotes = false;

            for (int i = 0; i < csvContent.Length; i++)
            {
                char c = csvContent[i];

                if (inQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < csvContent.Length && csvContent[i + 1] == '"')
                        {
                            currentField.Append('"');
                            i++;
                        }
                        else
                        {
                            inQuotes = false;
                        }
                    }
                    else
                    {
                        currentField.Append(c);
                    }
                }
                else
                {
                    if (c == '"')
                    {
                        inQuotes = true;
                    }
                    else if (c == ',')
                    {
                        currentRecord.Add(currentField.ToString());
                        currentField.Clear();
                    }
                    else if (c == '\r' || c == '\n')
                    {
                        if (c == '\r' && i + 1 < csvContent.Length && csvContent[i + 1] == '\n')
                            i++;

                        currentRecord.Add(currentField.ToString());
                        currentField.Clear();
                        if (currentRecord.Count > 1 || !string.IsNullOrEmpty(currentRecord[0]))
                        {
                            records.Add(currentRecord.ToArray());
                        }
                        currentRecord.Clear();
                    }
                    else
                    {
                        currentField.Append(c);
                    }
                }
            }

            if (currentField.Length > 0 || currentRecord.Count > 0)
            {
                currentRecord.Add(currentField.ToString());
                records.Add(currentRecord.ToArray());
            }

            return records;
        }
    }
}

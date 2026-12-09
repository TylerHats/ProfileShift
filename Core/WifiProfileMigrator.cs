using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ProfileShift.Core
{
    public class WifiProfileEntry
    {
        public string FileName { get; set; } = string.Empty;
        public string XmlContent { get; set; } = string.Empty;
    }

    public static class WifiProfileMigrator
    {
        public static bool ExportWifiProfiles(string outputFolder, string passphrase = "", string? encryptedOutputDir = null, Action<string>? log = null)
        {
            string tempExportDir = Path.Combine(Path.GetTempPath(), $"ProfileShift_WiFi_{Guid.NewGuid():N}");

            try
            {
                Directory.CreateDirectory(tempExportDir);

                var res = ProcessRunner.Run(
                    "netsh.exe",
                    new[] { "wlan", "export", "profile", $"folder={tempExportDir}", "key=clear" },
                    TimeSpan.FromSeconds(15));

                if (res.ExitCode != 0 && !string.IsNullOrWhiteSpace(res.StdErr))
                {
                    log?.Invoke($"[Warning] netsh wlan export exited with code {res.ExitCode}: {res.StdErr.Trim()}");
                }

                var xmlFiles = Directory.GetFiles(tempExportDir, "*.xml");
                if (xmlFiles.Length == 0)
                {
                    log?.Invoke("Wi-Fi Profiles: No saved WLAN profiles found or wireless interface unavailable.");
                    return false;
                }

                if (!string.IsNullOrEmpty(passphrase) && !string.IsNullOrWhiteSpace(encryptedOutputDir))
                {
                    var entries = new List<WifiProfileEntry>();
                    foreach (var xmlFile in xmlFiles)
                    {
                        entries.Add(new WifiProfileEntry
                        {
                            FileName = Path.GetFileName(xmlFile),
                            XmlContent = File.ReadAllText(xmlFile, Encoding.UTF8)
                        });
                    }

                    string json = JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true });
                    byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
                    try
                    {
                        string vaultPath = Path.Combine(encryptedOutputDir, "WifiProfiles.dat");
                        PortableEncryption.EncryptToFile(jsonBytes, passphrase, vaultPath);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(jsonBytes);
                    }

                    log?.Invoke($"Wi-Fi Profiles: Exported {entries.Count} profile(s) into encrypted vault (WifiProfiles.dat).");
                    return true;
                }

                // Fallback when no passphrase is supplied: save XML files directly and warn
                Directory.CreateDirectory(outputFolder);
                foreach (var xmlFile in xmlFiles)
                {
                    string safeName = PathSafety.SanitizeFileName(Path.GetFileName(xmlFile), "wifi.xml");
                    File.Copy(xmlFile, Path.Combine(outputFolder, safeName), true);
                }

                log?.Invoke($"[Warning] Wi-Fi Profiles: Exported {xmlFiles.Length} profile(s) unencrypted (set a credential passphrase to encrypt Wi-Fi keys).");
                return false;
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] Wi-Fi profile export error: {ex.Message}");
                return false;
            }
            finally
            {
                PortableEncryption.SecureDeleteDirectory(tempExportDir);
            }
        }

        public static void RestoreWifiProfiles(string stagingOrBackupDir, string passphrase = "", Action<string>? log = null)
        {
            string encryptedPath = Path.Combine(stagingOrBackupDir, "WifiProfiles.dat");
            if (File.Exists(encryptedPath))
            {
                if (string.IsNullOrEmpty(passphrase))
                {
                    log?.Invoke("[Warning] Wi-Fi Profiles: Encrypted WifiProfiles.dat found, but no passphrase was provided — skipping.");
                    return;
                }

                string tempImportDir = Path.Combine(Path.GetTempPath(), $"ProfileShift_WiFiRestore_{Guid.NewGuid():N}");
                byte[]? jsonBytes = null;

                try
                {
                    jsonBytes = PortableEncryption.DecryptFromFile(encryptedPath, passphrase);
                    string json = Encoding.UTF8.GetString(jsonBytes);
                    var entries = JsonSerializer.Deserialize<List<WifiProfileEntry>>(json);
                    if (entries == null || entries.Count == 0)
                    {
                        log?.Invoke("Wi-Fi Profiles: Encrypted archive contained no profiles.");
                        return;
                    }

                    Directory.CreateDirectory(tempImportDir);
                    int imported = 0;
                    foreach (var entry in entries)
                    {
                        string safeName = PathSafety.SanitizeFileName(entry.FileName, $"wifi_{imported}.xml");
                        if (!safeName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) safeName += ".xml";
                        string tmpXml = PathSafety.EnsureChildPath(tempImportDir, safeName);
                        File.WriteAllText(tmpXml, entry.XmlContent, Encoding.UTF8);

                        var res = ProcessRunner.Run(
                            "netsh.exe",
                            new[] { "wlan", "add", "profile", $"filename={tmpXml}", "user=all" },
                            TimeSpan.FromSeconds(10));

                        if (res.ExitCode == 0) imported++;
                        else log?.Invoke($"[Warning] Wi-Fi profile '{safeName}' import failed (code {res.ExitCode}).");
                    }

                    log?.Invoke($"Wi-Fi Profiles: Restored {imported}/{entries.Count} encrypted WLAN profile(s).");
                }
                catch (CryptographicException)
                {
                    log?.Invoke("[Error] Wi-Fi Profiles: Incorrect passphrase — cannot decrypt WifiProfiles.dat.");
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[Warning] Wi-Fi profile restore error: {ex.Message}");
                }
                finally
                {
                    if (jsonBytes != null) CryptographicOperations.ZeroMemory(jsonBytes);
                    PortableEncryption.SecureDeleteDirectory(tempImportDir);
                }

                return;
            }

            // Legacy unencrypted WiFi_Profiles directory support (do not scan backup root, which holds AppAssoc.xml etc.)
            string legacyDir = Path.Combine(stagingOrBackupDir, "WiFi_Profiles");

            try
            {
                if (!Directory.Exists(legacyDir)) return;

                var xmlFiles = Directory.GetFiles(legacyDir, "*.xml")
                    .Where(f =>
                    {
                        try { return File.ReadAllText(f, Encoding.UTF8).Contains("<WLANProfile", StringComparison.OrdinalIgnoreCase); }
                        catch { return false; }
                    })
                    .ToArray();
                int restored = 0;
                foreach (var xmlFile in xmlFiles)
                {
                    var res = ProcessRunner.Run(
                        "netsh.exe",
                        new[] { "wlan", "add", "profile", $"filename={xmlFile}", "user=all" },
                        TimeSpan.FromSeconds(10));

                    if (res.ExitCode == 0) restored++;
                }

                if (xmlFiles.Length > 0)
                    log?.Invoke($"Wi-Fi Profiles: Restored {restored}/{xmlFiles.Length} WLAN profile(s).");
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] Wi-Fi profile restore error: {ex.Message}");
            }
        }
    }
}

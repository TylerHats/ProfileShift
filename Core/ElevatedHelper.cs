using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using ProfileShift.Models;

namespace ProfileShift.Core
{
    public class VssCopyItem
    {
        public string SourceFile { get; set; } = string.Empty;
        public string TargetFile { get; set; } = string.Empty;
    }

    public class VssCopyManifest
    {
        public string SystemDrive { get; set; } = @"C:\";
        public List<VssCopyItem> Items { get; set; } = new List<VssCopyItem>();
    }

    public class ElevatedBackupTaskResult
    {
        public bool Success { get; set; }
        public bool WifiEncrypted { get; set; }
        public bool DriversExported { get; set; }
    }

    public static class ElevatedHelper
    {
        public static bool IsAlreadyElevated()
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        public static ElevatedBackupTaskResult RunElevatedBackupTasks(
            string backupDir,
            bool includeSettings,
            bool includeDrivers,
            string passphrase = "",
            Action<string>? log = null)
        {
            var result = new ElevatedBackupTaskResult();
            if (!includeSettings && !includeDrivers)
            {
                result.Success = true;
                return result;
            }

            if (IsAlreadyElevated())
            {
                var r = RunAdminBackupTasks(backupDir, includeSettings, includeDrivers, passphrase, log);
                return r;
            }

            string? passFile = null;
            try
            {
                if (!string.IsNullOrEmpty(passphrase))
                {
                    passFile = CreateRestrictedPassphraseFile(passphrase);
                }

                string exePath = GetCurrentExecutablePath();
                var argsList = new List<string>
                {
                    "--elevated-helper",
                    "--backup-dir", QuoteWin32Arg(backupDir.TrimEnd('\\'))
                };
                if (!includeSettings) argsList.Add("--no-settings");
                if (includeDrivers) argsList.Add("--include-drivers");
                if (!string.IsNullOrEmpty(passFile))
                {
                    argsList.Add("--passphrase-file");
                    argsList.Add(QuoteWin32Arg(passFile));
                }

                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = string.Join(" ", argsList),
                    Verb = "runas",
                    UseShellExecute = true,
                    CreateNoWindow = false,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                log?.Invoke("Requesting administrator privileges for system-level exports...");

                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    log?.Invoke("[Warning] Failed to start elevated helper process.");
                    return result;
                }

                int timeoutMs = includeDrivers ? 600_000 : 120_000;
                if (!proc.WaitForExit(timeoutMs))
                {
                    log?.Invoke("[Warning] Elevated helper timed out.");
                    try { proc.Kill(); } catch { }
                    return result;
                }

                result.Success = proc.ExitCode == 0;
                result.WifiEncrypted = File.Exists(Path.Combine(backupDir, "WifiProfiles.dat"));
                result.DriversExported = Directory.Exists(Path.Combine(backupDir, "ExportedDrivers"));

                if (result.Success)
                    log?.Invoke("Elevated system tasks completed successfully.");
                else
                    log?.Invoke($"[Warning] Elevated helper exited with code {proc.ExitCode}.");

                return result;
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                log?.Invoke("[Warning] UAC prompt was cancelled — skipping admin-level exports (Wi-Fi, DISM, Drivers).");
                return result;
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] Error launching elevated helper: {ex.Message}");
                return result;
            }
            finally
            {
                if (!string.IsNullOrEmpty(passFile))
                    PortableEncryption.SecureDeleteFile(passFile);
            }
        }

        public static bool RunElevatedRestoreStage(
            string backupSourcePath,
            RestoreOptions options,
            Action<string>? log = null)
        {
            if (IsAlreadyElevated())
                return true;

            string? optionsFile = null;
            try
            {
                optionsFile = WriteRestrictedOptionsFile(options);
                string exePath = GetCurrentExecutablePath();

                var argsList = new[]
                {
                    "--elevated-restore",
                    "--src", QuoteWin32Arg(backupSourcePath.TrimEnd('\\')),
                    "--options-file", QuoteWin32Arg(optionsFile)
                };

                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = string.Join(" ", argsList),
                    Verb = "runas",
                    UseShellExecute = true,
                    CreateNoWindow = false,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                log?.Invoke("Requesting administrator privileges for restore staging...");

                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    log?.Invoke("[Error] Failed to start elevated restore process.");
                    return false;
                }

                proc.WaitForExit();
                bool success = proc.ExitCode == 0;

                log?.Invoke(success
                    ? "Elevated restore staging completed successfully."
                    : $"[Error] Elevated restore process exited with code {proc.ExitCode}.");

                return success;
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                log?.Invoke("[Warning] UAC prompt was cancelled — staging requires administrator privileges.");
                return false;
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Error] Error launching elevated restore: {ex.Message}");
                return false;
            }
            finally
            {
                if (!string.IsNullOrEmpty(optionsFile))
                    PortableEncryption.SecureDeleteFile(optionsFile);
            }
        }

        public static bool RunElevatedSystemRestore(
            string resolvedBackupDir,
            RestoreOptions options,
            Action<string>? log = null)
        {
            if (IsAlreadyElevated())
                return RestoreEngine.RunMachineWideRestoreTasks(resolvedBackupDir, options, log);

            string? optionsFile = null;
            try
            {
                optionsFile = WriteRestrictedOptionsFile(options);
                string exePath = GetCurrentExecutablePath();

                var argsList = new[]
                {
                    "--elevated-system-restore",
                    "--src", QuoteWin32Arg(resolvedBackupDir.TrimEnd('\\')),
                    "--options-file", QuoteWin32Arg(optionsFile)
                };

                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = string.Join(" ", argsList),
                    Verb = "runas",
                    UseShellExecute = true,
                    CreateNoWindow = false,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                log?.Invoke("Requesting administrator privileges for machine-wide restore items (root folders, Wi-Fi, DISM, printers)...");
                using var proc = Process.Start(psi);
                if (proc == null) return false;

                proc.WaitForExit();
                bool ok = proc.ExitCode == 0;
                log?.Invoke(ok ? "Machine-wide elevated restore completed." : $"[Warning] Machine-wide restore exited with code {proc.ExitCode}.");
                return ok;
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                log?.Invoke("[Warning] UAC prompt was cancelled — skipping admin-level machine restore tasks (continuing user-profile restore).");
                return false;
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] Error launching elevated system restore: {ex.Message}");
                return false;
            }
            finally
            {
                if (!string.IsNullOrEmpty(optionsFile))
                    PortableEncryption.SecureDeleteFile(optionsFile);
            }
        }

        public static ElevatedBackupTaskResult RunAdminBackupTasks(
            string backupDir,
            bool includeSettings,
            bool includeDrivers,
            string passphrase = "",
            Action<string>? log = null)
        {
            var result = new ElevatedBackupTaskResult();

            if (includeSettings)
            {
                string appAssocXml = Path.Combine(backupDir, "AppAssoc.xml");
                if (SettingsMigrator.ExportDefaultAppAssociations(appAssocXml, log))
                    log?.Invoke("Default Application Associations exported.");

                string wifiFolder = Path.Combine(backupDir, "WiFi_Profiles");
                result.WifiEncrypted = WifiProfileMigrator.ExportWifiProfiles(wifiFolder, passphrase, backupDir, log);
            }

            if (includeDrivers)
            {
                result.DriversExported = DriverMigrator.ExportThirdPartyDriversAsync(backupDir, log).GetAwaiter().GetResult();
            }

            result.Success = true;
            return result;
        }

        public static int RunElevatedVssCopy(
            string systemDrive,
            List<VssCopyItem> items,
            Action<string>? log = null)
        {
            if (items == null || items.Count == 0) return 0;

            string manifestPath = Path.Combine(Path.GetTempPath(), $"ProfileShift_Vss_{Guid.NewGuid():N}.json");
            try
            {
                var manifest = new VssCopyManifest { SystemDrive = systemDrive, Items = items };
                File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest), Encoding.UTF8);
                LockFileToOwnerAndAdmins(manifestPath);

                string exePath = GetCurrentExecutablePath();
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"--elevated-vss-copy --manifest {QuoteWin32Arg(manifestPath)}",
                    Verb = "runas",
                    UseShellExecute = true,
                    CreateNoWindow = false,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using var proc = Process.Start(psi);
                if (proc == null) return 0;
                proc.WaitForExit(300_000);
                return proc.ExitCode >= 0 ? proc.ExitCode : 0;
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                log?.Invoke("[Warning] UAC prompt cancelled — skipping VSS open-file recovery.");
                return 0;
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] Elevated VSS helper error: {ex.Message}");
                return 0;
            }
            finally
            {
                PortableEncryption.SecureDeleteFile(manifestPath);
            }
        }

        public static int RunElevatedVssCopyCli(string manifestPath)
        {
            try
            {
                if (string.IsNullOrEmpty(manifestPath) || !File.Exists(manifestPath))
                    return 0;

                var manifest = JsonSerializer.Deserialize<VssCopyManifest>(File.ReadAllText(manifestPath, Encoding.UTF8));
                if (manifest == null || manifest.Items.Count == 0)
                    return 0;

                if (!VssBackupManager.CreateShadowCopy(manifest.SystemDrive, out var shadow, out string err) || shadow == null)
                {
                    Console.Error.WriteLine($"[ELEVATED-VSS] {err}");
                    return 0;
                }

                int recovered = 0;
                using (shadow)
                {
                    foreach (var item in manifest.Items)
                    {
                        if (shadow.TryCopyLockedFile(item.SourceFile, item.TargetFile, m => Console.WriteLine($"[ELEVATED-VSS] {m}")))
                            recovered++;
                    }
                }
                return recovered;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[ELEVATED-VSS] Fatal error: {ex.Message}");
                return 0;
            }
            finally
            {
                if (!string.IsNullOrEmpty(manifestPath))
                    PortableEncryption.SecureDeleteFile(manifestPath);
            }
        }

        public static int RunElevatedHelperCli(string backupDir, bool includeSettings, bool includeDrivers, string passphraseFile)
        {
            string passphrase = string.Empty;
            try
            {
                if (!string.IsNullOrEmpty(passphraseFile) && File.Exists(passphraseFile))
                {
                    passphrase = File.ReadAllText(passphraseFile, Encoding.UTF8);
                }

                Console.WriteLine($"[ProfileShift Elevated Helper] Backup dir: {backupDir}");
                RunAdminBackupTasks(backupDir, includeSettings, includeDrivers, passphrase, msg => Console.WriteLine($"[ELEVATED] {msg}"));
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[ELEVATED] Fatal error: {ex.Message}");
                return 1;
            }
            finally
            {
                if (!string.IsNullOrEmpty(passphraseFile))
                    PortableEncryption.SecureDeleteFile(passphraseFile);
            }
        }

        public static string GetCurrentExecutablePath()
        {
            return Process.GetCurrentProcess().MainModule?.FileName
                ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ProfileShift.exe");
        }

        private static string QuoteWin32Arg(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return "\"\"";
            return "\"" + arg.Replace("\"", "\\\"") + "\"";
        }

        private static string CreateRestrictedPassphraseFile(string passphrase)
        {
            string path = Path.Combine(Path.GetTempPath(), $"ProfileShift_Pass_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(path, passphrase, Encoding.UTF8);
            LockFileToOwnerAndAdmins(path);
            return path;
        }

        private static string WriteRestrictedOptionsFile(RestoreOptions options)
        {
            string path = Path.Combine(Path.GetTempPath(), $"ProfileShift_Opts_{Guid.NewGuid():N}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(options), Encoding.UTF8);
            LockFileToOwnerAndAdmins(path);
            return path;
        }

        private static void LockFileToOwnerAndAdmins(string filePath)
        {
            try
            {
                var fi = new FileInfo(filePath);
                var sec = new FileSecurity();
                sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

                var currentSid = WindowsIdentity.GetCurrent().User;
                if (currentSid != null)
                    sec.AddAccessRule(new FileSystemAccessRule(currentSid, FileSystemRights.FullControl, AccessControlType.Allow));

                sec.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    FileSystemRights.FullControl, AccessControlType.Allow));

                fi.SetAccessControl(sec);
            }
            catch { }
        }
    }
}

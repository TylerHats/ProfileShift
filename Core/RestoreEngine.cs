using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using ProfileShift.Models;

namespace ProfileShift.Core
{
    public class RestoreOptions
    {
        public string BackupSourcePath { get; set; } = string.Empty;
        public List<string> SelectedSourceUsers { get; set; } = new List<string>();
        public Dictionary<string, string> UserMapping { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public bool VerifyIntegrity { get; set; } = false;
        public bool IncludeDrivers { get; set; } = false;
        public bool AllowPostRestoreHook { get; set; } = false;
        public string Passphrase { get; set; } = string.Empty;
    }

    public class RestoreRunResult
    {
        public bool Success { get; set; }
        public BrowserPasswordImportResult? PasswordImportResult { get; set; }
        public TaskbarPinRestoreResult? TaskbarResult { get; set; }
        public IntegrityVerificationResult? IntegrityResult { get; set; }
    }

    public class RestoreEngine
    {
        public event EventHandler<string>? LogMessage;
        public event EventHandler<int>? ProgressChanged;

        public const string StagingTaskName = "ProfileShiftSetupIntegration";
        public const string CleanupTaskName = "ProfileShiftStagingCleanup";

        public static string GetPublicStagingPath()
        {
            string sysDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            return Path.Combine(sysDrive, "System_ProfileShift_Staging");
        }

        public static (string ResolvedPath, string? TempExtractedRoot) ResolveBackupDirectory(
            string sourcePath,
            Action<string>? log = null,
            CancellationToken ct = default)
        {
            if (File.Exists(sourcePath) && sourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                string extractDir = Path.Combine(Path.GetTempPath(), $"ProfileShift_Unzip_{Guid.NewGuid():N}");
                log?.Invoke($"Extracting backup archive: {Path.GetFileName(sourcePath)}...");
                CompressionManager.ExtractZipArchiveAsync(sourcePath, extractDir, ct).GetAwaiter().GetResult();
                return (extractDir, extractDir);
            }

            return (sourcePath, null);
        }

        public async Task<RestoreRunResult> RunImmediateActiveUserRestoreAsync(
            RestoreOptions options,
            Action? activateForegroundWindow = null,
            Func<Func<Task<bool>>, Task<bool>>? runOnUiThreadAsync = null,
            Func<IntPtr>? getOwnerWindowHandle = null,
            CancellationToken ct = default)
        {
            var result = new RestoreRunResult();
            string? tempExtracted = null;

            try
            {
                var (resolvedSrc, extractedRoot) = ResolveBackupDirectory(options.BackupSourcePath, msg => OnLog(msg), ct);
                tempExtracted = extractedRoot;

                if (options.VerifyIntegrity)
                {
                    OnProgress(5);
                    result.IntegrityResult = await IntegrityVerifier.VerifyManifestAsync(resolvedSrc, msg => OnLog(msg), ct).ConfigureAwait(false);
                    if (!result.IntegrityResult.Passed)
                    {
                        OnLog("[Error] Aborting restore due to SHA-256 integrity verification failure.");
                        return result;
                    }
                }

                MigrationConfig? config = LoadBackupConfig(resolvedSrc);
                if (config == null)
                {
                    OnLog("[Error] No Migration.json or Migration.yaml found in backup source.");
                    return result;
                }

                // Determine which source user maps to current active user
                string currentUser = Environment.UserName;
                string? sourceUser = ResolveSourceUserForTarget(options, config, currentUser);
                if (string.IsNullOrEmpty(sourceUser))
                {
                    OnLog($"[Error] No selected backup user maps to active user '{currentUser}'. Use Stage for First Logon for offline users.");
                    return result;
                }

                // 1. Machine-wide admin tasks (only request UAC when machine-wide items exist in backup)
                OnProgress(15);
                if (HasMachineWideRestoreTasks(resolvedSrc, config, options))
                {
                    ElevatedHelper.RunElevatedSystemRestore(resolvedSrc, options, msg => OnLog(msg));
                }

                // 2. Copy active user's backed-up files -> %USERPROFILE%
                OnProgress(35);
                string dataRoot = Path.Combine(resolvedSrc, "C_Drive");
                if (!PathSafety.IsSafeSingleSegment(sourceUser))
                {
                    OnLog($"[Error] Invalid source username '{sourceUser}'.");
                    return result;
                }

                string srcUserFiles = PathSafety.EnsureChildPath(Path.Combine(dataRoot, "Users"), sourceUser);
                string targetProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

                if (Directory.Exists(srcUserFiles))
                {
                    OnLog($"Restoring user profile files ({sourceUser} -> {currentUser})...");
                    var roboRes = await ProcessRunner.RunAsync(
                        "robocopy.exe",
                        new[]
                        {
                            PathSafety.FormatDirectoryForRobocopy(srcUserFiles),
                            PathSafety.FormatDirectoryForRobocopy(targetProfile),
                            "/E", "/COPY:DAT", "/DCOPY:DAT", "/XJ", "/IS", "/IT", "/R:1", "/W:2", "/MT:16",
                            "/NFL", "/NDL", "/NJH", "/NJS", "/nc", "/ns", "/np"
                        },
                        timeout: null,
                        cancellationToken: ct).ConfigureAwait(false);

                    if (roboRes.ExitCode >= 8)
                        OnLog($"[Warning] Robocopy finished with exit code {roboRes.ExitCode} while restoring user files.");
                }

                // 3. Apply Settings, Wallpaper, Desktop Icons, Env Vars, Start Menu & Power Apps
                OnProgress(60);
                config.TryGetUserSelection(sourceUser, out var uSelection);
                string? restoredWallpaperPath = null;
                if (uSelection != null)
                {
                    restoredWallpaperPath = SettingsMigrator.ApplyUserSettings(
                        uSelection.Settings, sourceUser, targetProfile, resolvedSrc, uSelection, msg => OnLog(msg));

                    if (uSelection.EnvironmentVariablesTyped.Count > 0 || uSelection.EnvironmentVariables.Count > 0)
                    {
                        EnvironmentMigrator.ApplyUserEnvironmentVariables(
                            uSelection.EnvironmentVariables, uSelection.EnvironmentVariablesTyped, msg => OnLog(msg));
                    }
                }

                StartMenuMigrator.RestoreStartMenuPins(sourceUser, targetProfile, resolvedSrc, msg => OnLog(msg));
                PowerAppsMigrator.RestoreUserPowerApps(sourceUser, targetProfile, resolvedSrc, options.Passphrase, uSelection, msg => OnLog(msg));

                // 4. Credentials & Browser Passwords (Current User Session)
                OnProgress(75);
                if (!string.IsNullOrEmpty(options.Passphrase))
                {
                    string credManagerFile = Path.Combine(resolvedSrc, "CredentialManager.dat");
                    if (File.Exists(credManagerFile))
                        CredentialManagerExporter.ImportCredentials(resolvedSrc, options.Passphrase, msg => OnLog(msg));

                    string browserPwFile = Path.Combine(resolvedSrc, "BrowserPasswords.dat");
                    if (File.Exists(browserPwFile))
                        result.PasswordImportResult = BrowserPasswordExporter.ImportBrowserPasswords(resolvedSrc, options.Passphrase, msg => OnLog(msg));
                }

                // 5. Instant Live Shell Refresh + Ordered Taskbar Pins (Unpin unwanted + direct/Win11 prompts)
                OnProgress(85);
                OnLog("Refreshing Windows shell, wallpaper & theme...");
                ShellRefreshHelper.RefreshShell(restoredWallpaperPath);

                if (uSelection?.TaskbarPins != null && uSelection.TaskbarPins.Count > 0)
                {
                    OnLog("Restoring taskbar pins in saved order...");
                    result.TaskbarResult = await TaskbarPinMigrator.RestoreTaskbarPinsAsync(
                        uSelection.TaskbarPins, sourceUser, targetProfile, resolvedSrc, msg => OnLog(msg), activateForegroundWindow, runOnUiThreadAsync, getOwnerWindowHandle).ConfigureAwait(false);
                }

                // 6. Desktop HTML Summary Report with Missing Software diff
                OnProgress(95);
                var missingSoftware = SettingsMigrator.GetMissingSoftwareOnTarget(config, sourceUser);
                var reportCtx = new RestoreReportContext
                {
                    TargetUsername = currentUser,
                    MissingSoftware = missingSoftware,
                    WingetManifestAvailable = File.Exists(Path.Combine(resolvedSrc, "winget_apps.json")),
                    TaskbarResult = result.TaskbarResult,
                    IntegrityResult = result.IntegrityResult
                };
                ReportGenerator.SaveReportToDesktop(config, sourceUser, reportCtx);
                OnLog("Saved ProfileShift_Summary.html to Desktop.");

                // 7. Optional Post-Restore Hook (only if explicitly authorized)
                if (options.AllowPostRestoreHook && !string.IsNullOrWhiteSpace(config.PostRestoreHookScript))
                {
                    OnLog($"Running Post-Restore Hook: {config.PostRestoreHookScript}");
                    var (hookOk, hookOut) = await ScriptHookEngine.RunScriptHookAsync(config.PostRestoreHookScript, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(hookOut)) OnLog(hookOut);
                    if (!hookOk) OnLog("[Warning] Post-Restore Hook finished with errors.");
                }

                OnProgress(100);
                OnLog("Active-user restore completed successfully!");
                result.Success = true;
                return result;
            }
            catch (Exception ex)
            {
                OnLog($"[Error] Active-user restore error: {ex.Message}");
                return result;
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempExtracted))
                {
                    try { Directory.Delete(tempExtracted, true); } catch { }
                }
            }
        }

        public async Task<bool> StageRestoreAsync(RestoreOptions options, CancellationToken ct = default)
        {
            string publicStaging = GetPublicStagingPath();
            string? tempExtracted = null;
            string? tempTaskXml = null;

            try
            {
                var (resolvedSrc, extractedRoot) = ResolveBackupDirectory(options.BackupSourcePath, msg => OnLog(msg), ct);
                tempExtracted = extractedRoot;

                if (options.VerifyIntegrity)
                {
                    OnProgress(5);
                    var integrity = await IntegrityVerifier.VerifyManifestAsync(resolvedSrc, msg => OnLog(msg), ct).ConfigureAwait(false);
                    if (!integrity.Passed)
                    {
                        OnLog("[Error] Staging aborted due to SHA-256 integrity verification failure.");
                        return false;
                    }
                }

                MigrationConfig? config = LoadBackupConfig(resolvedSrc);
                if (config == null)
                {
                    OnLog("[Error] Failed to parse Migration.json / Migration.yaml.");
                    return false;
                }

                // Persist user mapping inside staged Migration.json so StagingOverlayWindow maps old->new names
                foreach (var kvp in options.UserMapping)
                {
                    config.UserNameMapping[kvp.Key] = kvp.Value;
                }

                OnLog("Creating staging folder: " + publicStaging);
                Directory.CreateDirectory(publicStaging);

                // Run machine-wide elevated tasks immediately (root folders, Wi-Fi, DISM, VPN, printers, optional drivers)
                OnProgress(15);
                RunMachineWideRestoreTasks(resolvedSrc, options, msg => OnLog(msg));

                // Stage configs & non-secret profile metadata (NEVER stage CredentialManager.dat / BrowserPasswords.dat / WifiProfiles.dat)
                ConfigManager.SaveConfigJson(config, Path.Combine(publicStaging, "Migration.json"));
                ConfigManager.SaveConfigYaml(config, Path.Combine(publicStaging, "Migration.yaml"));

                string appAssoc = Path.Combine(resolvedSrc, "AppAssoc.xml");
                if (File.Exists(appAssoc)) File.Copy(appAssoc, Path.Combine(publicStaging, "AppAssoc.xml"), true);

                string wingetJson = Path.Combine(resolvedSrc, "winget_apps.json");
                if (File.Exists(wingetJson)) File.Copy(wingetJson, Path.Combine(publicStaging, "winget_apps.json"), true);

                string manifestSha = Path.Combine(resolvedSrc, IntegrityVerifier.ManifestFileName);
                if (File.Exists(manifestSha)) File.Copy(manifestSha, Path.Combine(publicStaging, IntegrityVerifier.ManifestFileName), true);

                // Copy self-contained ProfileShift.exe into staging so logon task works even after USB drive is removed!
                string currentExe = ElevatedHelper.GetCurrentExecutablePath();
                string stagedExe = Path.Combine(publicStaging, "ProfileShift.exe");
                if (File.Exists(currentExe) && !string.Equals(currentExe, stagedExe, StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(currentExe, stagedExe, true);
                }

                string filesStaging = Path.Combine(publicStaging, "StagedFiles");
                Directory.CreateDirectory(filesStaging);

                string dataRoot = Path.Combine(resolvedSrc, "C_Drive");
                var selectedUsers = options.SelectedSourceUsers.Count > 0 ? options.SelectedSourceUsers : config.SelectedUsers;
                var stagedUsers = new List<(string RawSourceUser, string TargetUser)>();
                int idx = 0;

                foreach (string rawSourceUser in selectedUsers)
                {
                    idx++;
                    int pct = 20 + (int)((double)idx / Math.Max(1, selectedUsers.Count) * 70);
                    OnProgress(pct);

                    if (!PathSafety.IsSafeSingleSegment(rawSourceUser))
                    {
                        OnLog($"[Warning] Skipping unsafe source username '{rawSourceUser}'.");
                        continue;
                    }

                    string targetUser = options.UserMapping.TryGetValue(rawSourceUser, out var mapped) && !string.IsNullOrWhiteSpace(mapped)
                        ? mapped
                        : rawSourceUser;

                    if (!PathSafety.IsSafeSingleSegment(targetUser))
                    {
                        OnLog($"[Warning] Skipping unsafe target username '{targetUser}'.");
                        continue;
                    }

                    OnLog($"Staging profile data: {rawSourceUser} -> {targetUser}");
                    stagedUsers.Add((rawSourceUser, targetUser));

                    // Copy per-user assets (StartMenu, TaskbarPins, Wallpapers, DesktopIcons, PowerApps without SshVault)
                    CopyOptionalDirectory(Path.Combine(resolvedSrc, "StartMenu", rawSourceUser), Path.Combine(publicStaging, "StartMenu", rawSourceUser));
                    CopyOptionalDirectory(Path.Combine(resolvedSrc, "TaskbarPins", rawSourceUser), Path.Combine(publicStaging, "TaskbarPins", rawSourceUser));
                    CopyOptionalDirectory(Path.Combine(resolvedSrc, "Wallpapers", rawSourceUser), Path.Combine(publicStaging, "Wallpapers", rawSourceUser));

                    string powerSrc = Path.Combine(resolvedSrc, "PowerApps", rawSourceUser);
                    string powerDst = Path.Combine(publicStaging, "PowerApps", rawSourceUser);
                    CopyOptionalDirectory(powerSrc, powerDst);
                    // Remove encrypted SSH private key vault from shared staging so non-current users aren't exposed
                    PortableEncryption.SecureDeleteFile(Path.Combine(powerDst, "SshVault.dat"));

                    string desktopReg = Path.Combine(resolvedSrc, $"DesktopIcons_{PathSafety.SanitizeFileName(rawSourceUser)}.reg");
                    if (File.Exists(desktopReg))
                        File.Copy(desktopReg, Path.Combine(publicStaging, Path.GetFileName(desktopReg)), true);

                    string srcUserFiles = PathSafety.EnsureChildPath(Path.Combine(dataRoot, "Users"), rawSourceUser);
                    string dstUserFiles = PathSafety.EnsureChildPath(filesStaging, targetUser);

                    if (Directory.Exists(srcUserFiles))
                    {
                        await ProcessRunner.RunAsync(
                            "robocopy.exe",
                            new[]
                            {
                                PathSafety.FormatDirectoryForRobocopy(srcUserFiles),
                                PathSafety.FormatDirectoryForRobocopy(dstUserFiles),
                                "/E", "/COPY:DAT", "/DCOPY:DAT", "/XJ", "/R:0", "/W:0", "/MT:16",
                                "/NFL", "/NDL", "/NJH", "/NJS", "/nc", "/ns", "/np"
                            },
                            timeout: null,
                            cancellationToken: ct).ConfigureAwait(false);
                    }
                }

                // Set strict ACLs using universal SIDs:
                // - publicStaging root gets Users:(OI)(CI)RX so LeastPrivilege logon task can launch ProfileShift.exe
                //   and read shared top-level metadata (Migration.json/yaml, winget_apps.json, AppAssoc.xml).
                // - StagedFiles & per-user asset roots strip inheritance and allow ONLY SYSTEM + Administrators (NO Builtin\Users:M or RX!).
                // - Each staged user's StagedFiles\<targetUser> grants ONLY that target user SID Modify (M) so they can read & delete their own folder.
                // - Each user's PowerApps/StartMenu/TaskbarPins/Wallpapers & DesktopIcons_*.reg grant ONLY that target user SID Read (RX/R),
                //   ensuring WinSCP_Sessions.reg & ConsoleHost_history.txt are never world-readable (Users:RX).
                ProcessRunner.Run("icacls.exe", new[]
                {
                    publicStaging, "/inheritance:r",
                    "/grant:r", "*S-1-5-18:(OI)(CI)F",
                    "/grant:r", "*S-1-5-32-544:(OI)(CI)F",
                    "/grant:r", "*S-1-5-32-545:(OI)(CI)RX",
                    "/Q"
                }, TimeSpan.FromSeconds(30));

                foreach (string topFile in new[]
                {
                    "ProfileShift.exe", "Migration.json", "Migration.yaml",
                    "AppAssoc.xml", "winget_apps.json", IntegrityVerifier.ManifestFileName
                })
                {
                    string p = Path.Combine(publicStaging, topFile);
                    if (File.Exists(p))
                    {
                        ProcessRunner.Run("icacls.exe", new[] { p, "/reset", "/Q" }, TimeSpan.FromSeconds(15));
                    }
                }

                string[] protectedAssetRoots = new[]
                {
                    filesStaging,
                    Path.Combine(publicStaging, "PowerApps"),
                    Path.Combine(publicStaging, "StartMenu"),
                    Path.Combine(publicStaging, "TaskbarPins"),
                    Path.Combine(publicStaging, "Wallpapers")
                };

                foreach (string dir in protectedAssetRoots)
                {
                    if (Directory.Exists(dir))
                    {
                        ProcessRunner.Run("icacls.exe", new[]
                        {
                            dir, "/inheritance:r",
                            "/grant:r", "*S-1-5-18:(OI)(CI)F",
                            "/grant:r", "*S-1-5-32-544:(OI)(CI)F",
                            "/Q"
                        }, TimeSpan.FromSeconds(30));
                    }
                }

                foreach (var (rawSourceUser, targetUser) in stagedUsers)
                {
                    string? targetSid = RegistryHiveHelper.TryResolveUserSid(targetUser);
                    if (string.IsNullOrEmpty(targetSid))
                    {
                        OnLog($"[Warning] Could not resolve SID for target user '{targetUser}' — staged profile and sensitive PowerApps files (WinSCP_Sessions.reg, ConsoleHost_history.txt) restricted to SYSTEM/Administrators only (avoiding world-readable/writable Builtin\\Users permissions).");
                    }

                    string safeSrcName = PathSafety.SanitizeFileName(rawSourceUser);

                    string dstUserFiles = PathSafety.EnsureChildPath(filesStaging, targetUser);
                    if (Directory.Exists(dstUserFiles))
                    {
                        SetProtectedDirectoryAcl(dstUserFiles, targetSid, "(OI)(CI)M");
                        ResetChildrenInheritance(dstUserFiles, TimeSpan.FromSeconds(60));
                    }

                    foreach (string assetRootName in new[] { "PowerApps", "StartMenu", "TaskbarPins", "Wallpapers" })
                    {
                        string assetDir = Path.Combine(publicStaging, assetRootName, safeSrcName);
                        if (Directory.Exists(assetDir))
                        {
                            SetProtectedDirectoryAcl(assetDir, targetSid, "(OI)(CI)RX");
                            ResetChildrenInheritance(assetDir, TimeSpan.FromSeconds(30));
                        }
                    }

                    // Explicitly tighten sensitive PowerApps files (no world-readable Users:RX)
                    string powerDst = Path.Combine(publicStaging, "PowerApps", safeSrcName);
                    foreach (string sensitiveFileName in new[] { "WinSCP_Sessions.reg", "ConsoleHost_history.txt" })
                    {
                        string sensitiveFile = Path.Combine(powerDst, sensitiveFileName);
                        if (File.Exists(sensitiveFile))
                        {
                            SetProtectedFileAcl(sensitiveFile, targetSid, "R");
                        }
                    }

                    string stagedDesktopReg = Path.Combine(publicStaging, $"DesktopIcons_{safeSrcName}.reg");
                    if (File.Exists(stagedDesktopReg))
                    {
                        SetProtectedFileAcl(stagedDesktopReg, targetSid, "R");
                    }
                }

                // Register INTERACTIVE user-session logon task (S-1-5-32-545 Builtin\Users, LeastPrivilege)
                // Fixes Session 0 SYSTEM bug so WPF overlay is visible, Environment.UserName matches, and HKCU/USERPROFILE apply properly!
                string escapedExe = SecurityElement.Escape(stagedExe) ?? stagedExe;
                string taskXml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <Triggers><LogonTrigger><Enabled>true</Enabled></LogonTrigger></Triggers>
  <Principals><Principal id=""Author""><GroupId>S-1-5-32-545</GroupId><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
  <Settings><MultipleInstancesPolicy>Parallel</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><AllowHardTerminate>false</AllowHardTerminate></Settings>
  <Actions Context=""Author""><Exec><Command>{escapedExe}</Command><Arguments>--stage-restore</Arguments></Exec></Actions>
</Task>";

                tempTaskXml = Path.Combine(publicStaging, $"_task_{Guid.NewGuid():N}.xml");
                File.WriteAllText(tempTaskXml, taskXml, System.Text.Encoding.Unicode);
                var schRes = ProcessRunner.Run("schtasks.exe", new[] { "/create", "/tn", StagingTaskName, "/xml", tempTaskXml, "/f" }, TimeSpan.FromSeconds(15));
                if (schRes.ExitCode != 0)
                {
                    OnLog($"[Error] Failed to register logon integration task: {schRes.StdErr.Trim()}");
                    return false;
                }

                // Register companion SYSTEM cleanup task (self-destructs staging & tasks once StagedFiles is empty)
                string cleanupXml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <Triggers><BootTrigger><Enabled>true</Enabled></BootTrigger></Triggers>
  <Principals><Principal id=""Author""><UserId>S-1-5-18</UserId><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><AllowStartOnDemand>true</AllowStartOnDemand><ExecutionTimeLimit>PT5M</ExecutionTimeLimit></Settings>
  <Actions Context=""Author""><Exec><Command>{escapedExe}</Command><Arguments>--cleanup-staging</Arguments></Exec></Actions>
</Task>";
                string cleanupXmlPath = Path.Combine(publicStaging, $"_cleanup_{Guid.NewGuid():N}.xml");
                try
                {
                    File.WriteAllText(cleanupXmlPath, cleanupXml, System.Text.Encoding.Unicode);
                    var cleanupSchRes = ProcessRunner.Run("schtasks.exe", new[] { "/create", "/tn", CleanupTaskName, "/xml", cleanupXmlPath, "/f" }, TimeSpan.FromSeconds(15));
                    if (cleanupSchRes.ExitCode == 0)
                    {
                        GrantBuiltinUsersExecuteOnTask(CleanupTaskName, msg => OnLog(msg));
                    }
                    else
                    {
                        OnLog($"[Warning] Failed to register cleanup task '{CleanupTaskName}': {cleanupSchRes.StdErr.Trim()}");
                    }
                }
                finally
                {
                    try { File.Delete(cleanupXmlPath); } catch { }
                }

                OnLog("Profile staging complete! Target users can now sign in to trigger automatic profile integration.");
                OnProgress(100);
                return true;
            }
            catch (Exception ex)
            {
                OnLog($"[Error] Error during staging: {ex.Message}");
                return false;
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempTaskXml))
                {
                    try { File.Delete(tempTaskXml); } catch { }
                }
                if (!string.IsNullOrEmpty(tempExtracted))
                {
                    try { Directory.Delete(tempExtracted, true); } catch { }
                }
            }
        }

        public static bool HasMachineWideRestoreTasks(string backupDir, MigrationConfig? config, RestoreOptions? options = null)
        {
            try
            {
                string dataRoot = Path.Combine(backupDir, "C_Drive");
                if (Directory.Exists(dataRoot))
                {
                    foreach (var rootDir in Directory.GetDirectories(dataRoot))
                    {
                        string dirName = Path.GetFileName(rootDir);
                        if (!string.Equals(dirName, "Users", StringComparison.OrdinalIgnoreCase) &&
                            PathSafety.IsSafeSingleSegment(dirName))
                        {
                            return true;
                        }
                    }
                }

                if (File.Exists(Path.Combine(backupDir, "WifiProfiles.dat")))
                    return true;

                string legacyWifi = Path.Combine(backupDir, "WiFi_Profiles");
                if (Directory.Exists(legacyWifi) && Directory.GetFiles(legacyWifi, "*.xml").Length > 0)
                    return true;

                if (File.Exists(Path.Combine(backupDir, "AppAssoc.xml")))
                    return true;

                if (File.Exists(Path.Combine(backupDir, "PowerApps", "_Machine", "rasphone_system.pbk")))
                    return true;

                if (options?.IncludeDrivers == true && Directory.Exists(Path.Combine(backupDir, "ExportedDrivers")))
                    return true;

                if (config?.Printers != null && config.Printers.Count > 0)
                    return true;
            }
            catch { }

            return false;
        }

        public static bool HasMachineWideRestoreTasksFromPaths(
            IEnumerable<string> relativeFilePaths,
            MigrationConfig? config,
            RestoreOptions? options = null)
        {
            try
            {
                foreach (var raw in relativeFilePaths)
                {
                    string norm = raw.Replace('\\', '/').TrimStart('/');
                    if (string.IsNullOrEmpty(norm))
                        continue;

                    if (norm.StartsWith("C_Drive/", StringComparison.OrdinalIgnoreCase))
                    {
                        string after = norm.Substring("C_Drive/".Length);
                        int slash = after.IndexOf('/');
                        string dirName = slash >= 0 ? after.Substring(0, slash) : after;
                        if (slash >= 0 &&
                            !string.Equals(dirName, "Users", StringComparison.OrdinalIgnoreCase) &&
                            PathSafety.IsSafeSingleSegment(dirName))
                        {
                            return true;
                        }
                    }

                    if (string.Equals(norm, "WifiProfiles.dat", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(norm, "AppAssoc.xml", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(norm, "PowerApps/_Machine/rasphone_system.pbk", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    if (norm.StartsWith("WiFi_Profiles/", StringComparison.OrdinalIgnoreCase) &&
                        norm.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    if (options?.IncludeDrivers == true &&
                        norm.StartsWith("ExportedDrivers/", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                if (config?.Printers != null && config.Printers.Count > 0)
                    return true;
            }
            catch { }

            return false;
        }

        public static bool RunMachineWideRestoreTasks(string backupDir, RestoreOptions options, Action<string>? log = null)
        {
            try
            {
                MigrationConfig? config = LoadBackupConfig(backupDir);
                string targetSystemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

                // 1. Non-Users Root Folders -> %SystemDrive%\<folder>
                string dataRoot = Path.Combine(backupDir, "C_Drive");
                if (Directory.Exists(dataRoot))
                {
                    foreach (var rootDir in Directory.GetDirectories(dataRoot))
                    {
                        string dirName = Path.GetFileName(rootDir);
                        if (string.Equals(dirName, "Users", StringComparison.OrdinalIgnoreCase) ||
                            !PathSafety.IsSafeSingleSegment(dirName))
                        {
                            continue;
                        }

                        string targetDriveDir = PathSafety.EnsureChildPath(targetSystemDrive, dirName);
                        log?.Invoke($"Restoring root folder: {targetDriveDir}");
                        ProcessRunner.Run("robocopy.exe", new[]
                        {
                            PathSafety.FormatDirectoryForRobocopy(rootDir),
                            PathSafety.FormatDirectoryForRobocopy(targetDriveDir),
                            "/E", "/COPY:DAT", "/DCOPY:DAT", "/XJ", "/R:1", "/W:1", "/MT:16",
                            "/NFL", "/NDL", "/NJH", "/NJS", "/nc", "/ns", "/np"
                        }, TimeSpan.FromHours(4));
                    }
                }

                // 2. Wi-Fi Profiles (encrypted or legacy XML)
                WifiProfileMigrator.RestoreWifiProfiles(backupDir, options.Passphrase, log);

                // 3. DISM Default App Associations
                string appAssoc = Path.Combine(backupDir, "AppAssoc.xml");
                if (File.Exists(appAssoc))
                {
                    SettingsMigrator.ImportDefaultAppAssociations(appAssoc, log);
                }

                // 4. Machine-wide VPN phonebook
                PowerAppsMigrator.RestoreMachinePowerApps(backupDir, log);

                // 5. Third-party drivers (optional)
                if (options.IncludeDrivers)
                {
                    DriverMigrator.RestoreThirdPartyDriversAsync(backupDir, log).GetAwaiter().GetResult();
                }

                // 6. Printers
                if (config?.Printers != null && config.Printers.Count > 0)
                {
                    log?.Invoke($"Restoring {config.Printers.Count} printer(s)...");
                    PrinterMigrator.RestorePrinters(config.Printers, log);
                }

                return true;
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] Machine-wide restore task error: {ex.Message}");
                return false;
            }
        }

        public static void CleanupStagingIfEmpty(int waitForPid = 0)
        {
            if (waitForPid > 0)
            {
                try
                {
                    using var proc = System.Diagnostics.Process.GetProcessById(waitForPid);
                    proc.WaitForExit(15000);
                }
                catch { }
            }

            string publicStaging = GetPublicStagingPath();
            string filesStaging = Path.Combine(publicStaging, "StagedFiles");

            bool remainingUsers = false;
            try
            {
                if (Directory.Exists(filesStaging))
                    remainingUsers = Directory.GetDirectories(filesStaging).Length > 0;
            }
            catch { }

            if (remainingUsers)
                return;

            // Wait briefly for any other ProfileShift.exe running out of publicStaging (e.g. StagingOverlayWindow) to exit
            try
            {
                int selfPid = Environment.ProcessId;
                string normStaging = Path.GetFullPath(publicStaging).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                foreach (var p in System.Diagnostics.Process.GetProcessesByName("ProfileShift"))
                {
                    using (p)
                    {
                        if (p.Id == selfPid) continue;
                        try
                        {
                            string? modPath = p.MainModule?.FileName;
                            if (!string.IsNullOrEmpty(modPath) &&
                                modPath.StartsWith(normStaging, StringComparison.OrdinalIgnoreCase))
                            {
                                p.WaitForExit(10000);
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }

            // All staged users finished — remove scheduled tasks and staging footprint completely!
            ProcessRunner.Run("schtasks.exe", new[] { "/delete", "/tn", StagingTaskName, "/f" }, TimeSpan.FromSeconds(10));
            ProcessRunner.Run("schtasks.exe", new[] { "/delete", "/tn", CleanupTaskName, "/f" }, TimeSpan.FromSeconds(10));

            try
            {
                if (Directory.Exists(publicStaging))
                {
                    ClearReadOnlyAttributes(publicStaging);
                    Directory.Delete(publicStaging, true);
                }
            }
            catch
            {
                // If ProfileShift.exe inside publicStaging is currently running, retry delayed removal as SYSTEM
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        CreateNoWindow = true,
                        UseShellExecute = false
                    };
                    psi.ArgumentList.Add("-NoProfile");
                    psi.ArgumentList.Add("-NonInteractive");
                    psi.ArgumentList.Add("-Command");
                    psi.ArgumentList.Add("for ($i = 0; $i -lt 10 -and (Test-Path -LiteralPath $env:PS_STG); $i++) { Start-Sleep -Seconds 2; Remove-Item -LiteralPath $env:PS_STG -Recurse -Force -ErrorAction SilentlyContinue }");
                    psi.Environment["PS_STG"] = publicStaging;
                    System.Diagnostics.Process.Start(psi);
                }
                catch { }
            }
        }

        internal static void ClearReadOnlyAttributes(string directoryPath)
        {
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directoryPath, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var attrs = File.GetAttributes(entry);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(entry, attrs & ~FileAttributes.ReadOnly);
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static void SetProtectedDirectoryAcl(string dirPath, string? targetSid, string targetRights)
        {
            var args = new List<string>
            {
                dirPath, "/inheritance:r",
                "/grant:r", "*S-1-5-18:(OI)(CI)F",
                "/grant:r", "*S-1-5-32-544:(OI)(CI)F"
            };
            if (!string.IsNullOrEmpty(targetSid))
            {
                args.Add("/grant:r");
                args.Add($"*{targetSid}:{targetRights}");
            }
            args.Add("/Q");
            ProcessRunner.Run("icacls.exe", args, TimeSpan.FromSeconds(30));
        }

        private static void SetProtectedFileAcl(string filePath, string? targetSid, string targetRights)
        {
            var args = new List<string>
            {
                filePath, "/inheritance:r",
                "/grant:r", "*S-1-5-18:F",
                "/grant:r", "*S-1-5-32-544:F"
            };
            if (!string.IsNullOrEmpty(targetSid))
            {
                args.Add("/grant:r");
                args.Add($"*{targetSid}:{targetRights}");
            }
            args.Add("/Q");
            ProcessRunner.Run("icacls.exe", args, TimeSpan.FromSeconds(15));
        }

        private static void ResetChildrenInheritance(string parentDir, TimeSpan timeout)
        {
            try
            {
                foreach (var child in Directory.GetFileSystemEntries(parentDir))
                {
                    ProcessRunner.Run("icacls.exe", new[] { child, "/reset", "/T", "/C", "/Q" }, timeout);
                }
            }
            catch { }
        }

        private static void GrantBuiltinUsersExecuteOnTask(string taskName, Action<string>? log)
        {
            object? serviceObj = null;
            object? folderObj = null;
            object? taskObj = null;
            try
            {
                Type? schedType = Type.GetTypeFromProgID("Schedule.Service");
                if (schedType == null) return;

                serviceObj = Activator.CreateInstance(schedType);
                if (serviceObj == null) return;

                dynamic service = serviceObj;
                service.Connect();
                folderObj = service.GetFolder("\\");
                dynamic folder = folderObj;
                taskObj = folder.GetTask(taskName);
                dynamic task = taskObj;

                // 0x4 = DACL_SECURITY_INFORMATION
                string sddl = task.GetSecurityDescriptor(0x4) as string ?? string.Empty;
                string updatedSddl;
                if (string.IsNullOrWhiteSpace(sddl) || !sddl.Contains("D:", StringComparison.Ordinal))
                {
                    updatedSddl = "D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;BU)";
                }
                else if (sddl.Contains(";;;BU)", StringComparison.OrdinalIgnoreCase) ||
                         sddl.Contains(";;;S-1-5-32-545)", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                else
                {
                    int saclIdx = sddl.IndexOf("S:", StringComparison.Ordinal);
                    updatedSddl = saclIdx >= 0
                        ? sddl.Insert(saclIdx, "(A;;FRFX;;;BU)")
                        : sddl + "(A;;FRFX;;;BU)";
                }

                // FRFX grants Builtin\Users Read + Execute ONLY (no write/modify/delete)
                task.SetSecurityDescriptor(updatedSddl, 0);
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] Could not grant Builtin\\Users execute permission on cleanup task '{taskName}': {ex.Message}");
            }
            finally
            {
                if (taskObj != null && Marshal.IsComObject(taskObj)) Marshal.ReleaseComObject(taskObj);
                if (folderObj != null && Marshal.IsComObject(folderObj)) Marshal.ReleaseComObject(folderObj);
                if (serviceObj != null && Marshal.IsComObject(serviceObj)) Marshal.ReleaseComObject(serviceObj);
            }
        }

        private static MigrationConfig? LoadBackupConfig(string backupDir)
        {
            string jsonConfig = Path.Combine(backupDir, "Migration.json");
            string yamlConfig = Path.Combine(backupDir, "Migration.yaml");
            string cfg = File.Exists(jsonConfig) ? jsonConfig : yamlConfig;
            return File.Exists(cfg) ? ConfigManager.LoadAutoConfig(cfg) : null;
        }

        private static string? ResolveSourceUserForTarget(RestoreOptions options, MigrationConfig config, string targetUser)
        {
            foreach (var kvp in options.UserMapping)
            {
                if (string.Equals(kvp.Value, targetUser, StringComparison.OrdinalIgnoreCase))
                    return kvp.Key;
            }

            foreach (var src in options.SelectedSourceUsers)
            {
                if (string.Equals(src, targetUser, StringComparison.OrdinalIgnoreCase))
                    return src;
            }

            foreach (var src in config.SelectedUsers)
            {
                if (string.Equals(src, targetUser, StringComparison.OrdinalIgnoreCase))
                    return src;
            }

            return null;
        }

        private static void CopyOptionalDirectory(string src, string dst)
        {
            if (!Directory.Exists(src)) return;
            Directory.CreateDirectory(dst);
            foreach (var file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(src, file);
                string dstFile = PathSafety.EnsureChildPath(dst, rel);
                string? parent = Path.GetDirectoryName(dstFile);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                File.Copy(file, dstFile, true);
            }
        }

        private void OnLog(string msg) => LogMessage?.Invoke(this, msg);
        private void OnProgress(int pct) => ProgressChanged?.Invoke(this, pct);
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ProfileShift.Models;

namespace ProfileShift.Core
{
    public class BackupProgressEventArgs : EventArgs
    {
        public string CurrentStatus { get; set; } = string.Empty;
        public int Percentage { get; set; }
        public long BytesCopied { get; set; }
        public long TotalBytes { get; set; }
        public double SpeedMbps { get; set; }
        public TimeSpan ElapsedTime { get; set; }
        public TimeSpan EstimatedTimeRemaining { get; set; }
        public string CurrentFileName { get; set; } = string.Empty;
    }

    public class BackupRunResult
    {
        public bool Success { get; set; }
        public bool Cancelled { get; set; }
        public bool HadCopyErrors { get; set; }
        public string BackupFolderPath { get; set; } = string.Empty;
        public string ArchivePath { get; set; } = string.Empty;
        public int CredentialsExportedCount { get; set; }
        public int BrowserPasswordsExportedCount { get; set; }
        public List<string> V20BlockedBrowsers { get; set; } = new List<string>();
        public List<string> DiscoveredPsts { get; set; } = new List<string>();
    }

    public class BackupEngine
    {
        public event EventHandler<BackupProgressEventArgs>? ProgressChanged;
        public event EventHandler<string>? LogMessage;

        private static readonly Regex RobocopyFileLineRegex = new Regex(
            @"^\s*(?:New File|Newer|Modified|Older|Same|Extra File)\s+(\d+)\s+(.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public async Task<BackupRunResult> RunBackupAsync(
            string destinationFolder,
            List<UserProfile> selectedUsers,
            List<string> rootFolders,
            Dictionary<string, List<string>> userFoldersMap,
            Dictionary<string, List<string>> userBrowsersMap,
            CancellationToken cancellationToken,
            BackupOptions? options = null,
            Dictionary<string, List<string>>? userExcludedFoldersMap = null,
            List<string>? excludedRootFolders = null,
            DateTime? assistedExportStartedUtc = null)
        {
            options ??= new BackupOptions();
            var runResult = new BackupRunResult();

            // Pre-backup hook
            if (!string.IsNullOrWhiteSpace(options.PreBackupHookScript))
            {
                if (!options.AllowHooks)
                {
                    OnLog("[Warning] PreBackupHookScript configured but skipped (hooks require explicit authorization).");
                }
                else
                {
                    OnLog($"Running Pre-Backup Hook: {options.PreBackupHookScript}");
                    var (hookOk, hookOutput) = await ScriptHookEngine.RunScriptHookAsync(options.PreBackupHookScript, cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(hookOutput)) OnLog(hookOutput);
                    if (!hookOk)
                    {
                        OnLog("[Error] Pre-Backup Hook failed — aborting backup.");
                        return runResult;
                    }
                }
            }

            // Determine backup directory (reuse existing folder in Differential mode if present)
            string backupDir = DetermineBackupDirectory(destinationFolder, options);
            runResult.BackupFolderPath = backupDir;
            string cDriveDir = Path.Combine(backupDir, "C_Drive");

            if (!options.DryRun)
            {
                Directory.CreateDirectory(cDriveDir);
            }

            OnLog(options.DryRun
                ? $"[DRY RUN] Simulating backup target: {backupDir}"
                : $"Initializing backup destination: {backupDir} ({(options.DifferentialMode ? "Differential" : "Full")})");

            string systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            var config = new MigrationConfig
            {
                SchemaVersion = "1.5.0",
                OSBuild = Environment.OSVersion.Version.ToString(),
                SourceMachineName = Environment.MachineName,
                SourceDomain = Environment.UserDomainName,
                SourceSystemDrive = systemDrive,
                MigrationTime = DateTime.Now,
                RobocopyThreads = Math.Clamp(options.RobocopyThreads, 1, 128),
                RobocopyInterPacketGapMs = Math.Max(0, options.RobocopyInterPacketGapMs),
                PreBackupHookScript = options.PreBackupHookScript,
                PostRestoreHookScript = options.PostRestoreHookScript,
                IncludeRootData = options.IncludeRootData,
                IncludeUserProfiles = options.IncludeUserProfiles,
                IncludeBrowsers = options.IncludeBrowsers,
                IncludeSettings = options.IncludeSettings,
                IncludeSoftwareInventory = options.IncludeSoftwareInventory,
                IncludePowerApps = options.IncludePowerApps,
                ExportWingetList = options.ExportWingetList,
                VerifyIntegrity = options.VerifyIntegrity,
                DifferentialMode = options.DifferentialMode,
                CompressBackup = options.CompressBackup,
                UseVss = options.UseVss,
                IncludeDrivers = options.IncludeDrivers,
                DryRun = options.DryRun,
                CustomExcludedExtensions = new List<string>(options.CustomExcludedExtensions),
                CustomExcludedDirectories = new List<string>(options.CustomExcludedDirectories),
                BrowserComponents = new List<string>(options.BrowserComponents),
                SelectedRootFolders = options.IncludeRootData ? new List<string>(rootFolders) : new List<string>(),
                ExcludedRootFolders = excludedRootFolders != null ? new List<string>(excludedRootFolders) : new List<string>(),
                UserSelections = new Dictionary<string, UserSelection>(StringComparer.OrdinalIgnoreCase),
                UserSoftware = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            };

            var copyJobs = new List<(string SourceDir, string TargetRelativeDir, bool IsBrowserDir)>();
            var allExcludedFolders = new List<string>(options.CustomExcludedDirectories);
            if (excludedRootFolders != null) allExcludedFolders.AddRange(excludedRootFolders);

            if (options.IncludeRootData)
            {
                foreach (var rf in rootFolders)
                {
                    if (Directory.Exists(rf))
                    {
                        copyJobs.Add((rf, GetRelativePathFromDriveRoot(rf), false));
                    }
                }
            }

            if (options.IncludeSoftwareInventory && !options.DryRun)
            {
                OnLog("Extracting system software inventory (HKLM)...");
                config.SystemSoftware = SettingsMigrator.ExtractSystemSoftware();
                if (options.ExportWingetList)
                {
                    config.WingetExported = PowerAppsMigrator.ExportWingetList(backupDir, msg => OnLog(msg));
                }
            }

            if (options.IncludeSettings && !options.DryRun)
            {
                config.Printers = PrinterMigrator.ExtractPrintersDeduplicated(msg => OnLog(msg));
            }

            foreach (var user in selectedUsers)
            {
                if (!user.IsSelected) continue;
                config.SelectedUsers.Add(user.Username);

                var uSelection = new UserSelection();

                if (options.IncludeSettings && !options.DryRun)
                {
                    uSelection.Settings = SettingsMigrator.ExtractUserSettings(user.Username, user.ProfilePath, backupDir, uSelection, msg => OnLog(msg));
                    var (plainEnv, typedEnv) = EnvironmentMigrator.ExtractUserEnvironmentVariables(user.Username, user.ProfilePath, msg => OnLog(msg));
                    uSelection.EnvironmentVariables = plainEnv;
                    uSelection.EnvironmentVariablesTyped = typedEnv;
                    StartMenuMigrator.BackupStartMenuPins(user.Username, user.ProfilePath, backupDir, msg => OnLog(msg));
                    uSelection.TaskbarPins = TaskbarPinMigrator.BackupTaskbarPins(user.Username, user.ProfilePath, backupDir, msg => OnLog(msg));
                    uSelection.SelectedPrinterNames = config.Printers.Select(p => p.Name).ToList();
                }

                if (options.IncludePowerApps && !options.DryRun)
                {
                    var psts = PowerAppsMigrator.BackupUserPowerApps(
                        user.Username, user.ProfilePath, backupDir, options.CredentialPassphrase, uSelection, msg => OnLog(msg));
                    runResult.DiscoveredPsts.AddRange(psts);
                }

                if (options.IncludeUserProfiles && TryGetCaseInsensitive(userFoldersMap, user.Username, out var uFolders) && uFolders != null)
                {
                    uSelection.Folders = new List<string>(uFolders);
                    foreach (var folder in uFolders)
                    {
                        if (Directory.Exists(folder))
                            copyJobs.Add((folder, GetRelativePathFromDriveRoot(folder), false));
                    }
                }

                if (userExcludedFoldersMap != null && TryGetCaseInsensitive(userExcludedFoldersMap, user.Username, out var uExcluded) && uExcluded != null)
                {
                    uSelection.ExcludedFolders = new List<string>(uExcluded);
                    allExcludedFolders.AddRange(uExcluded);
                }

                if (options.IncludeBrowsers && TryGetCaseInsensitive(userBrowsersMap, user.Username, out var uBrowsers) && uBrowsers != null)
                {
                    uSelection.Browsers = new List<string>(uBrowsers);
                    foreach (var bPath in uBrowsers)
                    {
                        string fullBPath = Path.Combine(user.ProfilePath, bPath);
                        if (Directory.Exists(fullBPath))
                        {
                            copyJobs.Add((fullBPath, GetRelativePathFromDriveRoot(fullBPath), true));
                        }
                    }
                }

                config.UserSelections[user.Username] = uSelection;

                if (options.IncludeSoftwareInventory && !options.DryRun)
                {
                    config.UserSoftware[user.Username] = SettingsMigrator.ExtractUserSoftware(user.Username, user.ProfilePath, msg => OnLog(msg));
                }
            }

            // --- Credential Manager & Windows Vault (Current User Context) ---
            string currentUser = Environment.UserName;
            if (options.ExportCredentialManager && !options.DryRun)
            {
                if (string.IsNullOrEmpty(options.CredentialPassphrase))
                {
                    OnLog("[Error] Credential Manager export skipped — no vault passphrase provided.");
                }
                else
                {
                    OnLog("Exporting Windows Credential Manager & Vault entries...");
                    OnProgress("Exporting Credential Manager & Vault...", 2, 0, 0);
                    int credCount = CredentialManagerExporter.ExportCredentials(backupDir, options.CredentialPassphrase, msg => OnLog(msg));
                    runResult.CredentialsExportedCount = credCount;

                    if (config.TryGetUserSelection(currentUser, out var curSel) && curSel != null)
                        curSel.CredentialManagerExported = credCount > 0;
                }
            }

            // --- Browser Password Export (BEFORE Robocopy so assisted CSVs are shredded before Downloads copy!) ---
            if (options.ExportBrowserPasswords && !options.DryRun)
            {
                if (string.IsNullOrEmpty(options.CredentialPassphrase))
                {
                    OnLog("[Error] Browser password export skipped — no vault passphrase provided.");
                }
                else
                {
                    string currentUserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

                    if (options.BrowserPasswordMode == "native")
                    {
                        OnLog("Exporting browser passwords (native mode)...");
                        OnProgress("Exporting browser passwords...", 4, 0, 0);
                        var pwRes = BrowserPasswordExporter.ExportPasswordsNativeDetailed(
                            currentUserProfile, backupDir, options.CredentialPassphrase, msg => OnLog(msg));

                        runResult.BrowserPasswordsExportedCount = pwRes.ExportedCount;
                        runResult.V20BlockedBrowsers = pwRes.V20BlockedBrowsers;

                        if (config.TryGetUserSelection(currentUser, out var curSel) && curSel != null)
                        {
                            curSel.BrowserPasswordsExported = pwRes.ExportedCount > 0;
                            curSel.BrowserPasswordExportMode = "native";
                        }
                    }
                    else if (options.BrowserPasswordMode == "browser-assisted")
                    {
                        OnLog("Collecting & encrypting browser-assisted password CSVs...");
                        OnProgress("Collecting browser password CSVs...", 4, 0, 0);
                        int pwCount = BrowserPasswordExporter.CollectAssistedExportCSVs(
                            backupDir, options.CredentialPassphrase, msg => OnLog(msg), assistedExportStartedUtc);

                        runResult.BrowserPasswordsExportedCount = pwCount;
                        if (config.TryGetUserSelection(currentUser, out var curSel) && curSel != null)
                        {
                            curSel.BrowserPasswordsExported = pwCount > 0;
                            curSel.BrowserPasswordExportMode = "browser-assisted";
                        }
                    }
                }
            }

            // --- Admin-requiring tasks (only run when actually needed!) ---
            bool needsElevatedBackup = !options.DryRun && (options.IncludeSettings || options.IncludeDrivers);
            if (needsElevatedBackup)
            {
                OnLog("Running system-level exports (DISM, Wi-Fi, optional drivers)...");
                OnProgress("Running elevated system exports...", 6, 0, 0);
                var elevRes = ElevatedHelper.RunElevatedBackupTasks(
                    backupDir,
                    includeSettings: options.IncludeSettings,
                    includeDrivers: options.IncludeDrivers,
                    passphrase: options.CredentialPassphrase,
                    log: msg => OnLog(msg));

                config.WifiProfilesEncrypted = elevRes.WifiEncrypted;
                config.DriversExported = elevRes.DriversExported;
            }

            // --- Size Estimate & Space Check ---
            long totalBytes;
            if (options.PreCalculatedBytes >= 0)
            {
                totalBytes = options.PreCalculatedBytes;
            }
            else
            {
                OnLog("Calculating backup total size...");
                var scanPaths = copyJobs.Select(j => j.SourceDir).ToList();
                var scanExcl = new List<string>(allExcludedFolders);
                if (!string.IsNullOrWhiteSpace(backupDir) && !scanPaths.Any(sp => PathsEqual(sp, backupDir)))
                    scanExcl.Add(backupDir);
                if (!string.IsNullOrWhiteSpace(destinationFolder) &&
                    scanPaths.Any(sp => !PathsEqual(sp, destinationFolder) && ExclusionFilter.IsSameOrSubdirectory(sp, destinationFolder)))
                {
                    scanExcl.Add(destinationFolder);
                }

                var (bytes, count) = await FolderScanner.CalculateTotalStatsAsync(
                    scanPaths, scanExcl, options.CustomExcludedExtensions, cancellationToken).ConfigureAwait(false);
                totalBytes = bytes;
                OnLog($"Estimated backup payload: {count:N0} files ({Math.Round(totalBytes / 1073741824.0, 2)} GB)");
            }

            if (!options.DryRun)
            {
                var spaceCheck = PreFlightChecker.CheckDestinationSpace(destinationFolder, totalBytes);
                OnLog(spaceCheck.WarningMessage);
                if (!spaceCheck.IsValid)
                {
                    OnLog("[Error] Backup halted: Insufficient destination space.");
                    return runResult;
                }

                // Save migration config files
                if (options.ConfigFormat.Equals("json", StringComparison.OrdinalIgnoreCase) ||
                    options.ConfigFormat.Equals("both", StringComparison.OrdinalIgnoreCase))
                {
                    ConfigManager.SaveConfigJson(config, Path.Combine(backupDir, "Migration.json"));
                }
                if (options.ConfigFormat.Equals("yaml", StringComparison.OrdinalIgnoreCase) ||
                    options.ConfigFormat.Equals("both", StringComparison.OrdinalIgnoreCase))
                {
                    ConfigManager.SaveConfigYaml(config, Path.Combine(backupDir, "Migration.yaml"));
                }
                OnLog("Saved Migration.json & Migration.yaml.");
            }

            // --- File Copy Phase (with real-time Robocopy streaming telemetry) ---
            long copiedBytes = 0;
            var sw = Stopwatch.StartNew();
            DateTime lastTelemetryTick = DateTime.MinValue;
            var lockedOrFailedFiles = new List<(string SourceFile, string TargetFile)>();

            int jobIndex = 0;
            foreach (var (sourceDir, targetRelDir, isBrowserDir) in copyJobs)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    OnLog("[Warning] Backup operation cancelled by user.");
                    runResult.Cancelled = true;
                    return runResult;
                }

                jobIndex++;
                string targetPath = Path.Combine(cDriveDir, targetRelDir);
                int basePct = 10 + (int)((double)(jobIndex - 1) / Math.Max(1, copyJobs.Count) * 80);

                OnProgress(
                    $"{(options.DryRun ? "[DRY RUN] " : "")}Copying ({jobIndex}/{copyJobs.Count}): {Path.GetFileName(sourceDir)}",
                    basePct, copiedBytes, totalBytes, sw.Elapsed, string.Empty);

                var jobResult = await CopyDirectoryRobocopyAsync(
                    sourceDir,
                    targetPath,
                    destinationFolder,
                    backupDir,
                    allExcludedFolders,
                    options,
                    isBrowserDir,
                    (fileBytes, fileName) =>
                    {
                        Interlocked.Add(ref copiedBytes, fileBytes);
                        DateTime now = DateTime.UtcNow;
                        if ((now - lastTelemetryTick).TotalMilliseconds >= 150)
                        {
                            lastTelemetryTick = now;
                            long currentCopied = Interlocked.Read(ref copiedBytes);
                            double elapsedSec = Math.Max(0.1, sw.Elapsed.TotalSeconds);
                            double speedMbps = currentCopied / 1048576.0 / elapsedSec;
                            TimeSpan eta = speedMbps > 0.01 && totalBytes > currentCopied
                                ? TimeSpan.FromSeconds((totalBytes - currentCopied) / (speedMbps * 1048576.0))
                                : TimeSpan.Zero;

                            int pct = totalBytes > 0
                                ? Math.Min(90, 10 + (int)((double)currentCopied / totalBytes * 80))
                                : basePct;

                            OnProgress(
                                $"{(options.DryRun ? "[DRY RUN] " : "")}Copying ({jobIndex}/{copyJobs.Count}): {Path.GetFileName(sourceDir)}",
                                pct, currentCopied, totalBytes, sw.Elapsed, fileName, speedMbps, eta);
                        }
                    },
                    cancellationToken).ConfigureAwait(false);

                if (jobResult.Cancelled)
                {
                    runResult.Cancelled = true;
                    return runResult;
                }

                if (jobResult.ExitCode >= 8)
                {
                    runResult.HadCopyErrors = true;
                    OnLog($"[Warning] Robocopy reported errors (exit code {jobResult.ExitCode}) on '{sourceDir}'.");
                    if (options.UseVss && jobResult.LockedSourceFiles.Count > 0)
                    {
                        foreach (var locked in jobResult.LockedSourceFiles)
                        {
                            string relFromSrc = Path.GetRelativePath(sourceDir, locked);
                            lockedOrFailedFiles.Add((locked, Path.Combine(targetPath, relFromSrc)));
                        }
                    }
                }
            }

            // --- VSS Snapshot Retry for Locked Files ---
            if (options.UseVss && !options.DryRun && (lockedOrFailedFiles.Count > 0 || runResult.DiscoveredPsts.Count > 0))
            {
                await TryCopyLockedFilesViaVssAsync(systemDrive, lockedOrFailedFiles, runResult.DiscoveredPsts, cDriveDir, cancellationToken).ConfigureAwait(false);
            }

            // --- Integrity Manifest (write final Migration configs BEFORE hashing so every file matches) ---
            bool manifestAlreadyPresent = !options.DryRun && File.Exists(Path.Combine(backupDir, IntegrityVerifier.ManifestFileName));
            if ((options.VerifyIntegrity || (options.DifferentialMode && manifestAlreadyPresent)) && !options.DryRun)
            {
                config.IntegrityManifestGenerated = true;
                if (options.ConfigFormat.Equals("json", StringComparison.OrdinalIgnoreCase) ||
                    options.ConfigFormat.Equals("both", StringComparison.OrdinalIgnoreCase))
                {
                    ConfigManager.SaveConfigJson(config, Path.Combine(backupDir, "Migration.json"));
                }
                if (options.ConfigFormat.Equals("yaml", StringComparison.OrdinalIgnoreCase) ||
                    options.ConfigFormat.Equals("both", StringComparison.OrdinalIgnoreCase))
                {
                    ConfigManager.SaveConfigYaml(config, Path.Combine(backupDir, "Migration.yaml"));
                }

                OnProgress("Generating SHA-256 integrity manifest...", 92, totalBytes, totalBytes, sw.Elapsed, string.Empty);
                await IntegrityVerifier.GenerateManifestAsync(backupDir, msg => OnLog(msg), cancellationToken).ConfigureAwait(false);
            }

            // --- Optional Zip Archive ---
            if (options.CompressBackup && !options.DryRun)
            {
                string zipPath = backupDir.TrimEnd('\\', '/') + ".zip";
                OnLog($"Compressing backup into archive: {zipPath}");
                var zipProgress = new Progress<int>(pct =>
                    OnProgress($"Compressing backup ({pct}%)...", 94 + (int)(pct * 0.05), totalBytes, totalBytes, sw.Elapsed, Path.GetFileName(zipPath)));

                await CompressionManager.CompressDirectoryAsync(backupDir, zipPath, cancellationToken, zipProgress, msg => OnLog(msg)).ConfigureAwait(false);
                runResult.ArchivePath = zipPath;
                OnLog($"Compressed archive created: {zipPath}");
            }

            runResult.Success = !runResult.Cancelled;
            OnLog(options.DryRun
                ? "[DRY RUN] Simulation completed — no files were modified."
                : (runResult.HadCopyErrors
                    ? "[Warning] Backup completed with one or more file copy warnings/errors (see log details)."
                    : "Backup completed successfully!"));
            OnProgress("Backup Complete!", 100, totalBytes, totalBytes, sw.Elapsed, string.Empty);
            return runResult;
        }

        private string DetermineBackupDirectory(string destinationFolder, BackupOptions options)
        {
            if (options.DifferentialMode)
            {
                if (!string.IsNullOrWhiteSpace(options.ExistingBackupFolder) && Directory.Exists(options.ExistingBackupFolder))
                    return options.ExistingBackupFolder;

                try
                {
                    var latest = Directory.GetDirectories(destinationFolder, "ProfileShift_Backup_*")
                        .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(latest))
                        return latest;
                }
                catch { }
            }

            string timeStamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            return Path.Combine(destinationFolder, $"ProfileShift_Backup_{timeStamp}");
        }

        private async Task<(int ExitCode, bool Cancelled, List<string> LockedSourceFiles)> CopyDirectoryRobocopyAsync(
            string sourceDir,
            string targetDir,
            string destinationFolder,
            string backupDir,
            List<string> specificExcludedDirs,
            BackupOptions options,
            bool isBrowserDir,
            Action<long, string> onFileCopied,
            CancellationToken cancellationToken)
        {
            var lockedFiles = new List<string>();
            string? tempRcjFile = null;

            try
            {
                if (PathsEqual(sourceDir, backupDir))
                    return (0, false, lockedFiles);

                if (!options.DryRun)
                    Directory.CreateDirectory(targetDir);

                var xdList = new List<string>
                {
                    "OneDrive*",
                    "SharePoint*",
                    "Dropbox*",
                    "Google Drive*",
                    "node_modules",
                    ".git",
                    "Cache",
                    "GPUCache",
                    "Crashpad",
                    "Code Cache",
                    "ProfileShift_Backup*",
                    "System_ProfileShift_Staging*"
                };

                if (!string.IsNullOrWhiteSpace(backupDir) && !PathsEqual(sourceDir, backupDir))
                {
                    xdList.Add(PathSafety.FormatDirectoryForRobocopy(backupDir));
                }

                // Exclude destinationFolder ONLY when it sits strictly inside sourceDir (so setting dest = Desktop still backs up sibling Desktop files)
                if (!string.IsNullOrWhiteSpace(destinationFolder) &&
                    !PathsEqual(sourceDir, destinationFolder) &&
                    ExclusionFilter.IsSameOrSubdirectory(sourceDir, destinationFolder))
                {
                    xdList.Add(PathSafety.FormatDirectoryForRobocopy(destinationFolder));
                }

                foreach (var excl in specificExcludedDirs)
                {
                    if (!string.IsNullOrWhiteSpace(excl))
                    {
                        xdList.Add(excl.Contains('\\') || excl.Contains('/')
                            ? PathSafety.FormatDirectoryForRobocopy(excl)
                            : excl.Trim());
                    }
                }

                var distinctXd = xdList.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                var xfList = new List<string>
                {
                    "*.tmp", "*.bak", "*.iso", "*.vhd", "*.vhdx", "*.sys", "*.dmp", "desktop.ini", "Thumbs.db"
                };
                foreach (var ext in options.CustomExcludedExtensions)
                {
                    if (!string.IsNullOrWhiteSpace(ext))
                        xfList.Add(ext.StartsWith("*.") ? ext : (ext.StartsWith('.') ? "*" + ext : "*." + ext));
                }

                var args = new List<string>
                {
                    PathSafety.FormatDirectoryForRobocopy(sourceDir),
                    PathSafety.FormatDirectoryForRobocopy(targetDir)
                };

                if (isBrowserDir && options.BrowserComponents.Count > 0)
                {
                    var fileFilters = BrowserDetector.GetRobocopyFileIncludePatternsForComponents(options.BrowserComponents);
                    foreach (var pat in fileFilters)
                        args.Add(pat);
                }

                args.Add("/E");
                args.Add("/COPY:DAT");
                args.Add("/DCOPY:DAT");
                args.Add("/XJ");
                args.Add("/R:1");
                args.Add("/W:2");
                args.Add($"/MT:{Math.Clamp(options.RobocopyThreads, 1, 128)}");

                if (options.RobocopyInterPacketGapMs > 0)
                    args.Add($"/IPG:{options.RobocopyInterPacketGapMs}");
                if (options.DifferentialMode)
                {
                    args.Add("/XO");
                    args.Add("/FFT");
                }
                if (options.DryRun)
                {
                    args.Add("/L");
                }

                args.Add("/BYTES");
                args.Add("/FP");
                args.Add("/NP");
                args.Add("/NJH");
                args.Add("/NJS");
                args.Add("/NDL");

                int estimatedFilterLen = distinctXd.Sum(x => x.Length + 4) + xfList.Sum(x => x.Length + 3);
                if (estimatedFilterLen > 6000)
                {
                    tempRcjFile = Path.Combine(Path.GetTempPath(), $"ProfileShift_RC_{Guid.NewGuid():N}.rcj");
                    var rcj = new StringBuilder();
                    rcj.AppendLine("/XD");
                    foreach (var xd in distinctXd) rcj.AppendLine($"\t\"{xd}\"");
                    rcj.AppendLine("/XF");
                    foreach (var xf in xfList.Distinct(StringComparer.OrdinalIgnoreCase)) rcj.AppendLine($"\t{xf}");
                    File.WriteAllText(tempRcjFile, rcj.ToString(), Encoding.UTF8);
                    args.Add($"/JOB:{tempRcjFile}");
                }
                else
                {
                    args.Add("/XD");
                    args.AddRange(distinctXd);
                    args.Add("/XF");
                    args.AddRange(xfList.Distinct(StringComparer.OrdinalIgnoreCase));
                }

                var procResult = await ProcessRunner.RunAsync(
                    "robocopy.exe",
                    args,
                    timeout: null,
                    onStdOut: line =>
                    {
                        var m = RobocopyFileLineRegex.Match(line);
                        if (m.Success && long.TryParse(m.Groups[1].Value, out long bytes))
                        {
                            onFileCopied(bytes, Path.GetFileName(m.Groups[2].Value.Trim()));
                        }
                        else if (line.Contains("ERROR 32", StringComparison.OrdinalIgnoreCase) ||
                                 line.Contains("sharing violation", StringComparison.OrdinalIgnoreCase))
                        {
                            // Extract path if present for VSS retry
                            int idx = line.IndexOf(@":\", StringComparison.Ordinal);
                            if (idx > 0)
                            {
                                string candidate = line.Substring(idx - 1).Trim();
                                if (File.Exists(candidate)) lockedFiles.Add(candidate);
                            }
                        }
                    },
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                return (procResult.ExitCode, procResult.Cancelled, lockedFiles);
            }
            catch (Exception ex)
            {
                OnLog($"[Error] Error copying directory {sourceDir}: {ex.Message}");
                return (16, cancellationToken.IsCancellationRequested, lockedFiles);
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempRcjFile))
                {
                    try { File.Delete(tempRcjFile); } catch { }
                }
            }
        }

        private async Task TryCopyLockedFilesViaVssAsync(
            string systemDrive,
            List<(string SourceFile, string TargetFile)> lockedFiles,
            List<string> discoveredPsts,
            string cDriveDir,
            CancellationToken cancellationToken)
        {
            var copyItems = new List<VssCopyItem>();
            var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (src, dst) in lockedFiles)
            {
                if (!string.IsNullOrWhiteSpace(src) && seenSources.Add(src))
                    copyItems.Add(new VssCopyItem { SourceFile = src, TargetFile = dst });
            }

            foreach (var pst in discoveredPsts)
            {
                if (!string.IsNullOrWhiteSpace(pst) && seenSources.Add(pst))
                {
                    string rel = GetRelativePathFromDriveRoot(pst);
                    copyItems.Add(new VssCopyItem { SourceFile = pst, TargetFile = Path.Combine(cDriveDir, rel) });
                }
            }

            if (copyItems.Count == 0)
                return;

            await Task.Run(() =>
            {
                if (!ElevatedHelper.IsAlreadyElevated())
                {
                    OnLog($"Requesting administrator privileges for VSS snapshot copy of {copyItems.Count} locked/PST file(s)...");
                    int recoveredElev = ElevatedHelper.RunElevatedVssCopy(systemDrive, copyItems, msg => OnLog(msg));
                    if (recoveredElev > 0)
                        OnLog($"VSS: Successfully captured {recoveredElev} locked/open file(s) from shadow snapshot.");
                    return;
                }

                OnLog("Creating WMI Volume Shadow Copy snapshot for locked files...");
                if (!VssBackupManager.CreateShadowCopy(systemDrive, out var shadow, out string err) || shadow == null)
                {
                    OnLog($"[Warning] VSS snapshot unavailable: {err}");
                    return;
                }

                using (shadow)
                {
                    int recovered = 0;
                    foreach (var item in copyItems)
                    {
                        if (cancellationToken.IsCancellationRequested) break;
                        if (shadow.TryCopyLockedFile(item.SourceFile, item.TargetFile, msg => OnLog(msg)))
                            recovered++;
                    }

                    if (recovered > 0)
                        OnLog($"VSS: Successfully captured {recovered} locked/open file(s) from shadow snapshot.");
                }
            }, cancellationToken).ConfigureAwait(false);
        }

        private static bool PathsEqual(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            try
            {
                string na = Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string nb = Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string GetRelativePathFromDriveRoot(string fullPath)
        {
            string driveRoot = Path.GetPathRoot(fullPath) ?? @"C:\";
            return fullPath.StartsWith(driveRoot, StringComparison.OrdinalIgnoreCase)
                ? fullPath.Substring(driveRoot.Length)
                : Path.GetFileName(fullPath);
        }

        private static bool TryGetCaseInsensitive<T>(Dictionary<string, T> dict, string key, out T? value)
        {
            if (dict.TryGetValue(key, out value)) return true;
            foreach (var kvp in dict)
            {
                if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = kvp.Value;
                    return true;
                }
            }
            value = default;
            return false;
        }

        private void OnLog(string message) => LogMessage?.Invoke(this, message);

        private void OnProgress(
            string status, int pct, long copied, long total,
            TimeSpan elapsed = default, string currentFile = "",
            double speedMbps = 0, TimeSpan eta = default) =>
            ProgressChanged?.Invoke(this, new BackupProgressEventArgs
            {
                CurrentStatus = status,
                Percentage = pct,
                BytesCopied = copied,
                TotalBytes = total,
                ElapsedTime = elapsed,
                CurrentFileName = currentFile,
                SpeedMbps = speedMbps,
                EstimatedTimeRemaining = eta
            });
    }
}

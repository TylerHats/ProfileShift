using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ProfileShift.Core;
using ProfileShift.Models;
using ProfileShift.UI;

namespace ProfileShift
{
    public class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            if (args != null && args.Length > 0)
            {
                var argList = new List<string>(args);

                if (argList.Contains("--stage-restore"))
                {
                    var app = new Application();
                    app.Run(new StagingOverlayWindow());
                    return;
                }

                if (argList.Contains("--cleanup-staging"))
                {
                    int.TryParse(GetArgValue(argList, "--wait-pid"), out int waitPid);
                    RestoreEngine.CleanupStagingIfEmpty(waitPid);
                    return;
                }

                if (argList.Contains("--elevated-helper"))
                {
                    string backupDir = GetArgValue(argList, "--backup-dir");
                    if (string.IsNullOrEmpty(backupDir))
                    {
                        Console.Error.WriteLine("[ELEVATED] Error: --backup-dir required.");
                        Environment.Exit(1);
                        return;
                    }
                    bool includeSettings = !argList.Contains("--no-settings");
                    bool includeDrivers = argList.Contains("--include-drivers");
                    string passphraseFile = GetArgValue(argList, "--passphrase-file");
                    int exitCode = ElevatedHelper.RunElevatedHelperCli(backupDir, includeSettings, includeDrivers, passphraseFile);
                    Environment.Exit(exitCode);
                    return;
                }

                if (argList.Contains("--elevated-vss-copy"))
                {
                    string manifestPath = GetArgValue(argList, "--manifest");
                    int recovered = ElevatedHelper.RunElevatedVssCopyCli(manifestPath);
                    Environment.Exit(recovered);
                    return;
                }

                if (argList.Contains("--elevated-restore") || argList.Contains("--elevated-system-restore"))
                {
                    bool systemOnly = argList.Contains("--elevated-system-restore");
                    string srcPath = GetArgValue(argList, "--src");
                    string optionsFile = GetArgValue(argList, "--options-file");

                    if (string.IsNullOrEmpty(srcPath))
                    {
                        Console.Error.WriteLine("[ELEVATED] Error: --src required.");
                        Environment.Exit(1);
                        return;
                    }

                    RestoreOptions opts;
                    if (!string.IsNullOrEmpty(optionsFile) && File.Exists(optionsFile))
                    {
                        opts = JsonSerializer.Deserialize<RestoreOptions>(File.ReadAllText(optionsFile)) ?? new RestoreOptions();
                        PortableEncryption.SecureDeleteFile(optionsFile);
                    }
                    else
                    {
                        string usersArg = GetArgValue(argList, "--users");
                        opts = new RestoreOptions
                        {
                            BackupSourcePath = srcPath,
                            SelectedSourceUsers = new List<string>(usersArg.Split('|', StringSplitOptions.RemoveEmptyEntries))
                        };
                    }

                    if (systemOnly)
                    {
                        bool sysOk = RestoreEngine.RunMachineWideRestoreTasks(srcPath, opts, msg => Console.WriteLine($"[ELEVATED] {msg}"));
                        Environment.Exit(sysOk ? 0 : 1);
                        return;
                    }

                    var restoreEngine = new RestoreEngine();
                    restoreEngine.LogMessage += (s, msg) => Console.WriteLine($"[ELEVATED] {msg}");
                    bool ok = restoreEngine.StageRestoreAsync(opts).GetAwaiter().GetResult();
                    Environment.Exit(ok ? 0 : 1);
                    return;
                }

                if (argList.Contains("--silent") ||
                    argList.Contains("--backup") ||
                    argList.Contains("--restore") ||
                    argList.Contains("--restore-now") ||
                    argList.Contains("--export-credentials") ||
                    argList.Contains("--export-browser-passwords"))
                {
                    try
                    {
                        int cliExit = RunCliAsync(argList).GetAwaiter().GetResult();
                        Environment.Exit(cliExit);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"Error: {ex.Message}");
                        Environment.Exit(1);
                    }
                    return;
                }
            }

            var guiApp = new Application();
            try
            {
                guiApp.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/UI/Themes/DarkTheme.xaml", UriKind.RelativeOrAbsolute)
                });
            }
            catch { }
            guiApp.Run(new MainWindow());
        }

        private static async Task<int> RunCliAsync(List<string> args)
        {
            Console.WriteLine("=== ProfileShift v1.5.1 CLI Engine ===");

            string configPath = GetArgValue(args, "--config");
            string destPath = GetArgValue(args, "--dest");
            string srcPath = GetArgValue(args, "--src");
            string passphrase = ResolveCliPassphrase(args);

            if (args.Contains("--backup"))
            {
                if (string.IsNullOrEmpty(destPath))
                {
                    Console.Error.WriteLine("Error: Destination path (--dest) required for backup mode.");
                    return 1;
                }

                MigrationConfig? config = null;
                if (!string.IsNullOrEmpty(configPath))
                {
                    if (!File.Exists(configPath))
                    {
                        Console.Error.WriteLine($"Error: Config file not found: {configPath}");
                        return 1;
                    }
                    config = ConfigManager.LoadAutoConfig(configPath);
                }

                bool exportCreds = args.Contains("--export-credentials");
                bool exportBrowserPw = args.Contains("--export-browser-passwords");
                bool dryRun = args.Contains("--dry-run") || (config?.DryRun ?? false);

                if ((exportCreds || exportBrowserPw) && !dryRun && string.IsNullOrEmpty(passphrase))
                {
                    Console.Error.WriteLine("Error: A vault passphrase is required when using --export-credentials or --export-browser-passwords. Provide one via --passphrase-stdin, PROFILESHIFT_PASSPHRASE, or --passphrase.");
                    return 1;
                }

                var allLocalUsers = UserDetection.GetLocalUserProfiles();
                var selectedUsers = new List<UserProfile>();
                var userFoldersMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var userExcludedFoldersMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var userBrowsersMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

                if (config != null && config.SelectedUsers.Count > 0)
                {
                    var wantedUsers = new HashSet<string>(config.SelectedUsers, StringComparer.OrdinalIgnoreCase);
                    foreach (var u in allLocalUsers)
                    {
                        u.IsSelected = wantedUsers.Contains(u.Username);
                        if (u.IsSelected) selectedUsers.Add(u);
                    }
                }
                else
                {
                    foreach (var u in allLocalUsers)
                    {
                        u.IsSelected = true;
                        selectedUsers.Add(u);
                    }
                }

                var rootFolders = (config?.SelectedRootFolders != null && config.SelectedRootFolders.Count > 0)
                    ? new List<string>(config.SelectedRootFolders)
                    : FolderScanner.GetRootDriveFolders(destPath);
                var excludedRootFolders = config?.ExcludedRootFolders != null
                    ? new List<string>(config.ExcludedRootFolders)
                    : new List<string>();

                foreach (var u in selectedUsers)
                {
                    if (config != null && config.TryGetUserSelection(u.Username, out var cfgSel) && cfgSel != null)
                    {
                        userFoldersMap[u.Username] = cfgSel.Folders.Count > 0
                            ? new List<string>(cfgSel.Folders)
                            : FolderScanner.GetUserSelectableFolders(u.ProfilePath);
                        userExcludedFoldersMap[u.Username] = new List<string>(cfgSel.ExcludedFolders);
                        userBrowsersMap[u.Username] = cfgSel.Browsers.Count > 0
                            ? new List<string>(cfgSel.Browsers)
                            : BrowserDetector.GetAvailableBrowsers(u.ProfilePath).FindAll(b => b.IsInstalled).ConvertAll(b => b.RelativePath);
                    }
                    else
                    {
                        userFoldersMap[u.Username] = FolderScanner.GetUserSelectableFolders(u.ProfilePath);
                        userBrowsersMap[u.Username] = BrowserDetector.GetAvailableBrowsers(u.ProfilePath).FindAll(b => b.IsInstalled).ConvertAll(b => b.RelativePath);
                    }
                }

                var options = new BackupOptions
                {
                    IncludeRootData = config?.IncludeRootData ?? true,
                    IncludeUserProfiles = config?.IncludeUserProfiles ?? true,
                    IncludeBrowsers = config?.IncludeBrowsers ?? true,
                    IncludeSettings = config?.IncludeSettings ?? true,
                    IncludeSoftwareInventory = config?.IncludeSoftwareInventory ?? true,
                    IncludePowerApps = config?.IncludePowerApps ?? true,
                    ExportWingetList = config?.ExportWingetList ?? true,
                    VerifyIntegrity = args.Contains("--verify-integrity") || (config?.VerifyIntegrity ?? false),
                    DifferentialMode = args.Contains("--differential") || (config?.DifferentialMode ?? false),
                    CompressBackup = args.Contains("--compress") || (config?.CompressBackup ?? false),
                    UseVss = args.Contains("--vss") || (config?.UseVss ?? false),
                    IncludeDrivers = args.Contains("--include-drivers") || (config?.IncludeDrivers ?? false),
                    DryRun = dryRun,
                    RobocopyThreads = config?.RobocopyThreads ?? 16,
                    RobocopyInterPacketGapMs = config?.RobocopyInterPacketGapMs ?? 0,
                    PreBackupHookScript = config?.PreBackupHookScript ?? string.Empty,
                    PostRestoreHookScript = config?.PostRestoreHookScript ?? string.Empty,
                    AllowHooks = args.Contains("--allow-hooks"),
                    ExportCredentialManager = exportCreds,
                    ExportBrowserPasswords = exportBrowserPw,
                    BrowserPasswordMode = "native",
                    CredentialPassphrase = passphrase,
                    CustomExcludedExtensions = config?.CustomExcludedExtensions ?? new List<string>(),
                    CustomExcludedDirectories = config?.CustomExcludedDirectories ?? new List<string>(),
                    BrowserComponents = config?.BrowserComponents ?? new List<string>()
                };

                var engine = new BackupEngine();
                engine.LogMessage += (s, msg) => Console.WriteLine($"[LOG] {msg}");

                var result = await engine.RunBackupAsync(
                    destPath, selectedUsers, rootFolders, userFoldersMap, userBrowsersMap,
                    CancellationToken.None, options, userExcludedFoldersMap, excludedRootFolders).ConfigureAwait(false);

                return result.Success ? 0 : 1;
            }
            else if (args.Contains("--restore") || args.Contains("--restore-now"))
            {
                if (string.IsNullOrEmpty(srcPath))
                {
                    Console.Error.WriteLine("Error: Source path (--src) required for restore mode.");
                    return 1;
                }

                var userMapping = ParseUserMappings(args);
                bool restoreNow = args.Contains("--restore-now");

                var restoreEngine = new RestoreEngine();
                restoreEngine.LogMessage += (s, msg) => Console.WriteLine($"[LOG] {msg}");

                var (resolvedSrc, tempExtracted) = RestoreEngine.ResolveBackupDirectory(srcPath, msg => Console.WriteLine($"[LOG] {msg}"));
                try
                {
                    string cfg = Path.Combine(resolvedSrc, "Migration.json");
                    if (!File.Exists(cfg)) cfg = Path.Combine(resolvedSrc, "Migration.yaml");

                    MigrationConfig? loaded = File.Exists(cfg) ? ConfigManager.LoadAutoConfig(cfg) : null;
                    if (loaded == null)
                    {
                        Console.Error.WriteLine("Error: Migration.json / Migration.yaml not found in source backup.");
                        return 1;
                    }

                    var opts = new RestoreOptions
                    {
                        BackupSourcePath = resolvedSrc,
                        SelectedSourceUsers = loaded.SelectedUsers,
                        UserMapping = userMapping,
                        VerifyIntegrity = args.Contains("--verify-integrity") || File.Exists(Path.Combine(resolvedSrc, IntegrityVerifier.ManifestFileName)),
                        IncludeDrivers = args.Contains("--include-drivers"),
                        AllowPostRestoreHook = args.Contains("--allow-hooks"),
                        Passphrase = passphrase
                    };

                    if (restoreNow)
                    {
                        var res = await restoreEngine.RunImmediateActiveUserRestoreAsync(opts).ConfigureAwait(false);
                        if (res.PasswordImportResult != null && !string.IsNullOrEmpty(res.PasswordImportResult.TempCsvDirectory))
                        {
                            // In headless CLI mode, shred decrypted temporary CSVs once execution finishes
                            PortableEncryption.SecureDeleteDirectory(res.PasswordImportResult.TempCsvDirectory);
                        }
                        return res.Success ? 0 : 1;
                    }
                    else
                    {
                        // Also restore active user credentials immediately if current user is among targets and passphrase was provided
                        string currentUser = Environment.UserName;
                        bool currentUserMapped = opts.SelectedSourceUsers.Any(u => string.Equals(u, currentUser, StringComparison.OrdinalIgnoreCase)) ||
                                                 opts.UserMapping.Values.Any(v => string.Equals(v, currentUser, StringComparison.OrdinalIgnoreCase));

                        if (!string.IsNullOrEmpty(passphrase) && currentUserMapped)
                        {
                            string credManagerFile = Path.Combine(resolvedSrc, "CredentialManager.dat");
                            string browserPwFile = Path.Combine(resolvedSrc, "BrowserPasswords.dat");
                            if (File.Exists(credManagerFile)) CredentialManagerExporter.ImportCredentials(resolvedSrc, passphrase, msg => Console.WriteLine($"[LOG] {msg}"));
                            if (File.Exists(browserPwFile))
                            {
                                var pwRes = BrowserPasswordExporter.ImportBrowserPasswords(resolvedSrc, passphrase, msg => Console.WriteLine($"[LOG] {msg}"), autoOpenBrowsers: false);
                                if (!string.IsNullOrEmpty(pwRes.TempCsvDirectory))
                                    PortableEncryption.SecureDeleteDirectory(pwRes.TempCsvDirectory);
                            }
                        }

                        bool staged = await restoreEngine.StageRestoreAsync(opts).ConfigureAwait(false);
                        return staged ? 0 : 1;
                    }
                }
                finally
                {
                    if (!string.IsNullOrEmpty(tempExtracted))
                    {
                        try { Directory.Delete(tempExtracted, true); } catch { }
                    }
                }
            }

            Console.Error.WriteLine("Error: Specify --backup, --restore, or --restore-now.");
            return 1;
        }

        private static string ResolveCliPassphrase(List<string> args)
        {
            if (args.Contains("--passphrase-stdin"))
            {
                return Console.In.ReadLine() ?? string.Empty;
            }

            string? envPass = Environment.GetEnvironmentVariable("PROFILESHIFT_PASSPHRASE");
            if (!string.IsNullOrEmpty(envPass))
            {
                return envPass;
            }

            string cliPass = GetArgValue(args, "--passphrase");
            if (!string.IsNullOrEmpty(cliPass))
            {
                Console.WriteLine("[Warning] --passphrase exposes secrets in process logs. Prefer --passphrase-stdin or PROFILESHIFT_PASSPHRASE.");
            }
            return cliPass;
        }

        private static Dictionary<string, string> ParseUserMappings(List<string> args)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < args.Count - 1; i++)
            {
                if (args[i] == "--map-user")
                {
                    string val = args[i + 1];
                    int eq = val.IndexOf('=');
                    if (eq > 0 && eq < val.Length - 1)
                    {
                        map[val.Substring(0, eq).Trim()] = val.Substring(eq + 1).Trim();
                    }
                }
            }
            return map;
        }

        private static string GetArgValue(List<string> args, string key)
        {
            int idx = args.IndexOf(key);
            if (idx >= 0 && idx + 1 < args.Count)
            {
                return args[idx + 1];
            }
            return string.Empty;
        }
    }
}

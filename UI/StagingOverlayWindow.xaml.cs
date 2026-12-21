using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using ProfileShift.Core;
using ProfileShift.Models;

namespace ProfileShift.UI
{
    public partial class StagingOverlayWindow : Window
    {
        public StagingOverlayWindow()
        {
            InitializeComponent();
            Loaded += StagingOverlayWindow_Loaded;
        }

        private async void StagingOverlayWindow_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                await RunStagingProcessAsync();
            }
            catch (Exception ex)
            {
                try
                {
                    UpdateStatus($"Setup encountered an error: {ex.Message}");
                    await Task.Delay(2500);
                }
                catch { }
            }
            finally
            {
                try { Close(); } catch { }
            }
        }

        private async Task RunStagingProcessAsync()
        {
            string publicStaging = RestoreEngine.GetPublicStagingPath();
            string jsonConfigPath = Path.Combine(publicStaging, "Migration.json");
            string yamlConfigPath = Path.Combine(publicStaging, "Migration.yaml");
            string configPath = File.Exists(jsonConfigPath) ? jsonConfigPath : yamlConfigPath;

            if (!File.Exists(configPath))
            {
                UpdateStatus("No migration configuration found. Closing...");
                await Task.Delay(1500);
                return;
            }

            MigrationConfig? config = ConfigManager.LoadAutoConfig(configPath);
            if (config == null)
            {
                UpdateStatus("Failed to parse migration configuration.");
                await Task.Delay(1500);
                return;
            }

            string currentUsername = Environment.UserName;
            string sourceUser = ResolveSourceUser(config, currentUsername);

            string stagedUserDir = string.Empty;
            if (!string.IsNullOrEmpty(sourceUser) && PathSafety.IsSafeSingleSegment(currentUsername))
            {
                stagedUserDir = PathSafety.EnsureChildPath(Path.Combine(publicStaging, "StagedFiles"), currentUsername);
            }

            if (string.IsNullOrEmpty(sourceUser) || (!Directory.Exists(stagedUserDir) && !config.TryGetUserSelection(sourceUser, out _)))
            {
                UpdateStatus("No staged migration tasks for this user account.");
                await Task.Delay(1500);
                return;
            }

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var warnings = new List<string>();

            UpdateStatus("Copying files and documents...");
            if (Directory.Exists(stagedUserDir))
            {
                var copyRes = await ProcessRunner.RunAsync(
                    "robocopy.exe",
                    new[]
                    {
                        PathSafety.FormatDirectoryForRobocopy(stagedUserDir),
                        PathSafety.FormatDirectoryForRobocopy(userProfile),
                        "/E", "/COPY:DAT", "/DCOPY:DAT", "/XJ", "/IS", "/IT", "/MT:16",
                        "/NFL", "/NDL", "/NJH", "/NJS", "/nc", "/ns", "/np"
                    },
                    timeout: null).ConfigureAwait(true);

                if (copyRes.ExitCode >= 8)
                {
                    warnings.Add($"Some files could not be copied (robocopy exit code {copyRes.ExitCode}).");
                }
            }

            UpdateStatus("Applying personalization, wallpaper, desktop icons & environment settings...");
            config.TryGetUserSelection(sourceUser, out var uSelection);
            string? restoredWallpaperPath = null;
            if (uSelection != null)
            {
                restoredWallpaperPath = SettingsMigrator.ApplyUserSettings(
                    uSelection.Settings, sourceUser, userProfile, publicStaging, uSelection, msg => warnings.AddIfWarning(msg));

                if (uSelection.EnvironmentVariablesTyped.Count > 0 || uSelection.EnvironmentVariables.Count > 0)
                {
                    EnvironmentMigrator.ApplyUserEnvironmentVariables(uSelection.EnvironmentVariables, uSelection.EnvironmentVariablesTyped);
                }
            }

            StartMenuMigrator.RestoreStartMenuPins(sourceUser, userProfile, publicStaging);
            PowerAppsMigrator.RestoreUserPowerApps(sourceUser, userProfile, publicStaging, string.Empty, uSelection, msg => warnings.AddIfWarning(msg));

            UpdateStatus("Finalizing staged user cleanup...");
            // Delete ONLY this user's StagedFiles subfolder so additional staged users stay intact!
            try
            {
                if (Directory.Exists(stagedUserDir))
                {
                    RestoreEngine.ClearReadOnlyAttributes(stagedUserDir);
                    Directory.Delete(stagedUserDir, true);
                }
            }
            catch { }

            // Check if any other users remain in StagedFiles (may throw UnauthorizedAccessException for LeastPrivilege;
            // SYSTEM's CleanupStagingIfEmpty performs the authoritative check before removing anything).
            string filesStaging = Path.Combine(publicStaging, "StagedFiles");
            bool otherUsersRemaining = false;
            try
            {
                if (Directory.Exists(filesStaging))
                    otherUsersRemaining = Directory.GetDirectories(filesStaging).Length > 0;
            }
            catch { }

            UpdateStatus("Refreshing desktop and shell...");
            await Task.Delay(500);

            // Transition fullscreen overlay into a compact, visible, on-screen foreground status banner
            // so the desktop/taskbar are unobstructed AND WinRT TaskbarManager prompts remain anchored on-screen.
            var workArea = SystemParameters.WorkArea;
            WindowState = WindowState.Normal;
            Topmost = false;
            ShowInTaskbar = true;
            Width = 480;
            Height = 150;
            Left = workArea.Left + Math.Max(0, (workArea.Width - 480) / 2);
            Top = workArea.Top + 36;
            TitleLabel.FontSize = 18;
            TitleLabel.Margin = new Thickness(0, 0, 0, 6);
            StatusLabel.FontSize = 13;
            StatusLabel.Margin = new Thickness(0, 0, 0, 12);
            OverlayProgressBar.Width = 380;
            UpdateStatus("Restoring taskbar pins — confirm any Windows prompts if shown...");

            ShellRefreshHelper.RefreshShell(restoredWallpaperPath);

            TaskbarPinRestoreResult? taskbarResult = null;
            if (uSelection?.TaskbarPins != null && uSelection.TaskbarPins.Count > 0)
            {
                taskbarResult = await TaskbarPinMigrator.RestoreTaskbarPinsAsync(
                    uSelection.TaskbarPins,
                    sourceUser,
                    userProfile,
                    publicStaging,
                    msg => warnings.AddIfWarning(msg),
                    () => Dispatcher.Invoke(() => { try { Activate(); } catch { } }),
                    fn => Dispatcher.InvokeAsync(fn).Task.Unwrap(),
                    () => Dispatcher.Invoke(() => new WindowInteropHelper(this).EnsureHandle())).ConfigureAwait(true);
            }

            // Generate Desktop HTML Summary Report with Missing Software & Taskbar status
            var missingSoftware = SettingsMigrator.GetMissingSoftwareOnTarget(config, sourceUser);
            var reportCtx = new RestoreReportContext
            {
                TargetUsername = currentUsername,
                MissingSoftware = missingSoftware,
                WingetManifestAvailable = File.Exists(Path.Combine(publicStaging, "winget_apps.json")),
                TaskbarResult = taskbarResult,
                Warnings = warnings
            };
            ReportGenerator.SaveReportToDesktop(config, sourceUser, reportCtx);

            // Trigger SYSTEM-owned cleanup task (CleanupStagingIfEmpty checks StagedFiles authoritatively as SYSTEM).
            if (!otherUsersRemaining)
            {
                bool cleanupTriggered = TriggerCleanupTask();

                // Only fall back to direct --cleanup-staging when already elevated (unprivileged invocations hit Access Denied & lock ProfileShift.exe)
                if (!cleanupTriggered && ElevatedHelper.IsAlreadyElevated())
                {
                    try
                    {
                        string stagedExe = Path.Combine(publicStaging, "ProfileShift.exe");
                        if (File.Exists(stagedExe))
                        {
                            var psi = new System.Diagnostics.ProcessStartInfo
                            {
                                FileName = stagedExe,
                                CreateNoWindow = true,
                                UseShellExecute = false
                            };
                            psi.ArgumentList.Add("--cleanup-staging");
                            psi.ArgumentList.Add("--wait-pid");
                            psi.ArgumentList.Add(Environment.ProcessId.ToString());
                            System.Diagnostics.Process.Start(psi);
                        }
                    }
                    catch { }
                }
            }
        }

        private static bool TriggerCleanupTask()
        {
            var cleanupRun = ProcessRunner.Run(
                "schtasks.exe",
                new[] { "/run", "/tn", RestoreEngine.CleanupTaskName },
                TimeSpan.FromSeconds(5));
            if (cleanupRun.ExitCode == 0)
                return true;

            // Fallback via Schedule.Service COM API
            object? serviceObj = null;
            object? folderObj = null;
            object? taskObj = null;
            try
            {
                Type? schedType = Type.GetTypeFromProgID("Schedule.Service");
                if (schedType == null) return false;

                serviceObj = Activator.CreateInstance(schedType);
                if (serviceObj == null) return false;

                dynamic service = serviceObj;
                service.Connect();
                folderObj = service.GetFolder("\\");
                dynamic folder = folderObj;
                taskObj = folder.GetTask(RestoreEngine.CleanupTaskName);
                dynamic task = taskObj;
                task.Run(null);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (taskObj != null && Marshal.IsComObject(taskObj)) Marshal.ReleaseComObject(taskObj);
                if (folderObj != null && Marshal.IsComObject(folderObj)) Marshal.ReleaseComObject(folderObj);
                if (serviceObj != null && Marshal.IsComObject(serviceObj)) Marshal.ReleaseComObject(serviceObj);
            }
        }

        private static string ResolveSourceUser(MigrationConfig config, string currentUsername)
        {
            if (config.UserNameMapping != null)
            {
                foreach (var kvp in config.UserNameMapping)
                {
                    if (string.Equals(kvp.Value, currentUsername, StringComparison.OrdinalIgnoreCase))
                        return kvp.Key;
                }
            }

            foreach (var user in config.SelectedUsers)
            {
                if (string.Equals(user, currentUsername, StringComparison.OrdinalIgnoreCase))
                    return user;
            }

            return string.Empty;
        }

        private void UpdateStatus(string message)
        {
            Dispatcher.Invoke(() =>
            {
                StatusLabel.Text = message;
            });
        }
    }

    internal static class WarningListExtensions
    {
        public static void AddIfWarning(this List<string> warnings, string message)
        {
            if (message.Contains("[Warning]", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("[Error]", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add(message);
            }
        }
    }
}

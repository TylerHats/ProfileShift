using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using ProfileShift.Core;
using ProfileShift.Models;
using ProfileShift.UI.Views;
using ProfileShift.Utilities;

namespace ProfileShift.UI
{
    public partial class MainWindow : Window
    {
        private List<UserProfile> _userProfiles = new List<UserProfile>();
        private ObservableCollection<BrowserOption> _browserOptions = new ObservableCollection<BrowserOption>();
        private ObservableCollection<RestoreUserMappingItem> _restoreUsers = new ObservableCollection<RestoreUserMappingItem>();

        public ObservableCollection<string> AvailableTargetUsernames { get; } = new ObservableCollection<string>();

        private CancellationTokenSource? _cts;
        private readonly BackupEngine _backupEngine = new BackupEngine();
        private readonly RestoreEngine _restoreEngine = new RestoreEngine();

        private Dictionary<string, List<string>>? _customUserFolders;
        private Dictionary<string, List<string>>? _customUserExcludedFolders;
        private List<string>? _customRootFolders;
        private List<string>? _customExcludedRootFolders;

        private CancellationTokenSource? _estimateCts;
        private readonly DispatcherTimer _estimateDebounceTimer;
        private long _lastEstimatedBytes = -1;
        private bool _isAlreadyElevated;

        private ReleaseInfo? _availableUpdate;
        private string? _pendingTempCsvDirToShred;
        private bool _restoreBackupHasMachineAdminTasks;
        private bool _isUiReady;

        public MainWindow()
        {
            _estimateDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _estimateDebounceTimer.Tick += async (_, _) =>
            {
                _estimateDebounceTimer.Stop();
                await UpdateLiveEstimateAsync();
            };

            InitializeComponent();
            DataContext = this;

            Loaded += MainWindow_Loaded;
            Closed += MainWindow_Closed;

            _backupEngine.LogMessage += (s, msg) => Log(msg);
            _backupEngine.ProgressChanged += (s, e) =>
            {
                if (Dispatcher.HasShutdownStarted) return;
                Dispatcher.Invoke(() =>
                {
                    TxtStatus.Text = e.CurrentStatus;
                    MainProgressBar.Value = e.Percentage;
                    if (e.SpeedMbps > 0)
                    {
                        string fileHint = string.IsNullOrEmpty(e.CurrentFileName) ? "" : $" | {e.CurrentFileName}";
                        TxtTelemetry.Text = $"{e.SpeedMbps:N2} MB/s | ETA: {e.EstimatedTimeRemaining:hh\\:mm\\:ss}{fileHint}";
                    }
                    else
                    {
                        TxtTelemetry.Text = string.Empty;
                    }
                });
            };

            _restoreEngine.LogMessage += (s, msg) => Log(msg);
            _restoreEngine.ProgressChanged += (s, pct) =>
            {
                if (Dispatcher.HasShutdownStarted) return;
                Dispatcher.Invoke(() => MainProgressBar.Value = pct);
            };
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            DwmHelper.EnableDarkModeTitleBar(this);
            LoadUserProfiles();
            LoadDetectedBrowsersForUi();
            PopulateCredentialSummary();

            LstRestoreUsers.ItemsSource = _restoreUsers;

            if (TxtBackupPath != null)
            {
                TxtBackupPath.TextChanged += (_, _) =>
                {
                    UpdateMediaWarning(TxtBackupPath.Text);
                    ScheduleLiveEstimate();
                };
            }

            await UpdateLiveEstimateAsync();

            _isAlreadyElevated = ElevatedHelper.IsAlreadyElevated();
            _isUiReady = true;
            UpdateUacShieldVisibility();

            _availableUpdate = await UpdateChecker.CheckForUpdatesAsync();
            if (_availableUpdate != null && _availableUpdate.IsNewer)
            {
                LblUpdateBanner.Text = $"Update available: {_availableUpdate.TagName} (current {_availableUpdate.CurrentVersion})";
                UpdateBanner.Visibility = Visibility.Visible;
                Log($"Update Available: {_availableUpdate.TagName} — {_availableUpdate.HtmlUrl}");
            }
        }

        private void MainWindow_Closed(object? sender, EventArgs e)
        {
            if (!string.IsNullOrEmpty(_pendingTempCsvDirToShred))
            {
                PortableEncryption.SecureDeleteDirectory(_pendingTempCsvDirToShred);
                _pendingTempCsvDirToShred = null;
            }
        }

        // --- Initialization & Live Estimate ---

        private void LoadUserProfiles()
        {
            _userProfiles = UserDetection.GetLocalUserProfiles();
            AvailableTargetUsernames.Clear();
            foreach (var up in _userProfiles)
            {
                AvailableTargetUsernames.Add(up.Username);
                up.PropertyChanged += (_, ev) =>
                {
                    if (ev.PropertyName == nameof(UserProfile.IsSelected))
                    {
                        LoadDetectedBrowsersForUi();
                        UpdateUacShieldVisibility();
                        ScheduleLiveEstimate();
                    }
                };
            }
            LstUsers.ItemsSource = _userProfiles;
        }

        private void LoadDetectedBrowsersForUi()
        {
            var previouslyChecked = new HashSet<string>(
                _browserOptions.Where(b => b.IsSelected).Select(b => b.Name),
                StringComparer.OrdinalIgnoreCase);
            bool hasPreviousState = _browserOptions.Count > 0;

            var aggregated = new Dictionary<string, BrowserOption>(StringComparer.OrdinalIgnoreCase);
            var selectedUsers = _userProfiles.Where(u => u.IsSelected).ToList();
            if (selectedUsers.Count == 0) selectedUsers = _userProfiles;

            foreach (var user in selectedUsers)
            {
                foreach (var opt in BrowserDetector.GetAvailableBrowsers(user.ProfilePath))
                {
                    if (!opt.IsInstalled) continue;
                    if (!aggregated.ContainsKey(opt.Name))
                    {
                        if (hasPreviousState)
                            opt.IsSelected = previouslyChecked.Contains(opt.Name);

                        opt.PropertyChanged += (_, ev) =>
                        {
                            if (ev.PropertyName == nameof(BrowserOption.IsSelected))
                                ScheduleLiveEstimate();
                        };
                        aggregated[opt.Name] = opt;
                    }
                }
            }

            _browserOptions = new ObservableCollection<BrowserOption>(aggregated.Values);
            LstBrowsers.ItemsSource = _browserOptions;
        }

        private void PopulateCredentialSummary()
        {
            try
            {
                var (rdp, net, gen, vault) = CredentialManagerExporter.GetCredentialSummary();
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var pwBrowsers = BrowserPasswordExporter.GetDetectedBrowsersWithPasswords(profile);
                string browserText = pwBrowsers.Count > 0 ? string.Join(", ", pwBrowsers) : "None detected";
                LblCredentialSummary.Text = $"Current session: {rdp} RDP, {net} Network, {gen} Generic, {vault} Vault | Browser password DBs: {browserText}";
            }
            catch
            {
                LblCredentialSummary.Text = string.Empty;
            }
        }

        private void UpdateMediaWarning(string destPath)
        {
            var info = FolderScanner.DetectMediaInfo(destPath);
            if (string.IsNullOrWhiteSpace(info.Message))
            {
                LblMediaWarning.Visibility = Visibility.Collapsed;
                return;
            }

            LblMediaWarning.Text = info.Message;
            LblMediaWarning.Foreground = (Brush)FindResource(info.IsWarning ? "AccentWarningBrush" : "AccentSuccessBrush");
            LblMediaWarning.Visibility = Visibility.Visible;
        }

        private void ScheduleLiveEstimate()
        {
            if (!_isUiReady || _estimateDebounceTimer == null) return;
            _lastEstimatedBytes = -1;
            _estimateDebounceTimer.Stop();
            _estimateDebounceTimer.Start();
        }

        private async Task UpdateLiveEstimateAsync()
        {
            _estimateCts?.Cancel();
            _estimateCts = new CancellationTokenSource();
            var token = _estimateCts.Token;

            LblLiveEstimate.Text = "Selected: Calculating...";

            var selectedUsers = _userProfiles.Where(u => u.IsSelected).ToList();
            var foldersToScan = new List<string>();
            var allExclusions = new List<string>();

            if (ChkRootData?.IsChecked == true)
            {
                var roots = _customRootFolders ?? FolderScanner.GetRootDriveFolders(TxtBackupPath?.Text);
                foldersToScan.AddRange(roots);
                if (_customExcludedRootFolders != null)
                    allExclusions.AddRange(_customExcludedRootFolders);
            }

            var checkedBrowserNames = new HashSet<string>(
                _browserOptions.Where(b => b.IsSelected).Select(b => b.Name),
                StringComparer.OrdinalIgnoreCase);

            foreach (var user in selectedUsers)
            {
                if (ChkUserProfiles?.IsChecked == true)
                {
                    var uFolders = _customUserFolders != null && _customUserFolders.TryGetValue(user.Username, out var cf)
                        ? cf
                        : FolderScanner.GetUserSelectableFolders(user.ProfilePath);
                    foldersToScan.AddRange(uFolders);

                    if (_customUserExcludedFolders != null && _customUserExcludedFolders.TryGetValue(user.Username, out var ce))
                        allExclusions.AddRange(ce);
                }

                if (ChkBrowsers?.IsChecked == true)
                {
                    foreach (var b in BrowserDetector.GetAvailableBrowsers(user.ProfilePath).Where(b => b.IsInstalled && checkedBrowserNames.Contains(b.Name)))
                    {
                        string fullBPath = Path.Combine(user.ProfilePath, b.RelativePath);
                        if (Directory.Exists(fullBPath))
                            foldersToScan.Add(fullBPath);
                    }
                }
            }

            string destPath = TxtBackupPath?.Text?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(destPath) &&
                foldersToScan.Any(f =>
                {
                    try
                    {
                        string nf = Path.GetFullPath(f).TrimEnd('\\', '/');
                        string nd = Path.GetFullPath(destPath).TrimEnd('\\', '/');
                        return !string.Equals(nf, nd, StringComparison.OrdinalIgnoreCase) &&
                               ExclusionFilter.IsSameOrSubdirectory(f, destPath);
                    }
                    catch { return false; }
                }))
            {
                allExclusions.Add(destPath);
            }

            try
            {
                var (bytes, count) = await FolderScanner.CalculateTotalStatsAsync(foldersToScan, allExclusions, token);
                if (!token.IsCancellationRequested)
                {
                    _lastEstimatedBytes = bytes;
                    double gb = Math.Round(bytes / 1073741824.0, 2);
                    LblLiveEstimate.Text = $"Selected: {count:N0} files ({gb} GB)";
                }
            }
            catch (OperationCanceledException)
            {
                // Normal cancellation while typing/clicking; leave calculating state cleanly
            }
            catch
            {
                LblLiveEstimate.Text = "Selected: Calculation Error";
            }
        }

        // --- Navigation & Updates ---

        private void BtnBackupTab_Click(object sender, RoutedEventArgs e)
        {
            PanelBackup.Visibility = Visibility.Visible;
            PanelRestore.Visibility = Visibility.Collapsed;
            BtnBackupTab.Background = (Brush)FindResource("BgPanelBrush");
            BtnBackupTab.Foreground = (Brush)FindResource("TextMainBrush");
            BtnRestoreTab.Background = (Brush)FindResource("BgDarkBrush");
            BtnRestoreTab.Foreground = (Brush)FindResource("TextMutedBrush");
        }

        private void BtnRestoreTab_Click(object sender, RoutedEventArgs e)
        {
            PanelRestore.Visibility = Visibility.Visible;
            PanelBackup.Visibility = Visibility.Collapsed;
            BtnRestoreTab.Background = (Brush)FindResource("BgPanelBrush");
            BtnRestoreTab.Foreground = (Brush)FindResource("TextMainBrush");
            BtnBackupTab.Background = (Brush)FindResource("BgDarkBrush");
            BtnBackupTab.Foreground = (Brush)FindResource("TextMutedBrush");
        }

        private async void BtnDownloadUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (_availableUpdate == null) return;

            if (string.IsNullOrEmpty(_availableUpdate.DownloadUrl))
            {
                if (!string.IsNullOrEmpty(_availableUpdate.HtmlUrl))
                    Process.Start(new ProcessStartInfo { FileName = _availableUpdate.HtmlUrl, UseShellExecute = true });
                return;
            }

            var sfd = new SaveFileDialog
            {
                Filter = "Executable (*.exe)|*.exe",
                FileName = $"ProfileShift_{_availableUpdate.TagName}.exe"
            };
            if (sfd.ShowDialog() != true) return;

            BtnDownloadUpdate.IsEnabled = false;
            try
            {
                var progress = new Progress<int>(p => Dispatcher.Invoke(() => MainProgressBar.Value = p));
                bool ok = await UpdateChecker.DownloadUpdateAsync(_availableUpdate.DownloadUrl, sfd.FileName, progress);
                if (ok)
                {
                    Log($"Update downloaded to: {sfd.FileName}");
                    MessageBox.Show($"Downloaded {_availableUpdate.TagName} to:\n{sfd.FileName}", "Update Downloaded", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    MessageBox.Show("Download failed. Opening release page instead.", "Update Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    Process.Start(new ProcessStartInfo { FileName = _availableUpdate.HtmlUrl, UseShellExecute = true });
                }
            }
            finally
            {
                BtnDownloadUpdate.IsEnabled = true;
            }
        }

        private void BtnDismissUpdate_Click(object sender, RoutedEventArgs e)
        {
            UpdateBanner.Visibility = Visibility.Collapsed;
        }

        // --- Browse & Network Share ---

        private void BtnBrowseBackup_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog();
            if (dialog.ShowDialog() == true)
                TxtBackupPath.Text = dialog.FolderName;
        }

        private void BtnBrowseRestore_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog();
            if (dialog.ShowDialog() == true)
                TxtRestorePath.Text = dialog.FolderName;
        }

        private void BtnBrowseRestoreZip_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog { Filter = "ProfileShift Zip Backup (*.zip)|*.zip|All Files (*.*)|*.*" };
            if (dialog.ShowDialog() == true)
                TxtRestorePath.Text = dialog.FileName;
        }

        private void BtnNetworkAuthBackup_Click(object sender, RoutedEventArgs e)
        {
            var modal = new NetworkAuthModal(TxtBackupPath.Text) { Owner = this };
            if (modal.ShowDialog() == true && !string.IsNullOrEmpty(modal.ConnectedUncPath))
            {
                TxtBackupPath.Text = modal.ConnectedUncPath;
                Log($"Connected to network share: {modal.ConnectedUncPath}");
            }
        }

        private void BtnNetworkAuthRestore_Click(object sender, RoutedEventArgs e)
        {
            var modal = new NetworkAuthModal(TxtRestorePath.Text) { Owner = this };
            if (modal.ShowDialog() == true && !string.IsNullOrEmpty(modal.ConnectedUncPath))
            {
                TxtRestorePath.Text = modal.ConnectedUncPath;
                Log($"Connected to network share: {modal.ConnectedUncPath}");
            }
        }

        private void BtnBrowsePreHook_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "Script Files (*.ps1;*.bat;*.cmd)|*.ps1;*.bat;*.cmd|All Files (*.*)|*.*" };
            if (dlg.ShowDialog() == true) TxtPreBackupHook.Text = dlg.FileName;
        }

        private void BtnBrowsePostHook_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "Script Files (*.ps1;*.bat;*.cmd)|*.ps1;*.bat;*.cmd|All Files (*.*)|*.*" };
            if (dlg.ShowDialog() == true) TxtPostRestoreHook.Text = dlg.FileName;
        }

        // --- Presets ---

        private void BtnSavePreset_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                Filter = "YAML Config (*.yaml)|*.yaml|JSON Config (*.json)|*.json",
                FileName = "ProfileShift_Preset.yaml"
            };
            if (dlg.ShowDialog() != true) return;

            var selectedUsers = _userProfiles.Where(u => u.IsSelected).ToList();
            var checkedBrowserNames = new HashSet<string>(
                _browserOptions.Where(b => b.IsSelected).Select(b => b.Name),
                StringComparer.OrdinalIgnoreCase);

            var userSelections = new Dictionary<string, UserSelection>(StringComparer.OrdinalIgnoreCase);
            foreach (var u in selectedUsers)
            {
                var uFolders = _customUserFolders != null && _customUserFolders.TryGetValue(u.Username, out var cf)
                    ? new List<string>(cf)
                    : FolderScanner.GetUserSelectableFolders(u.ProfilePath);
                var uExcluded = _customUserExcludedFolders != null && _customUserExcludedFolders.TryGetValue(u.Username, out var ce)
                    ? new List<string>(ce)
                    : new List<string>();
                var uBrowsers = BrowserDetector.GetAvailableBrowsers(u.ProfilePath)
                    .Where(b => b.IsInstalled && checkedBrowserNames.Contains(b.Name))
                    .Select(b => b.RelativePath)
                    .ToList();

                userSelections[u.Username] = new UserSelection
                {
                    Folders = uFolders,
                    ExcludedFolders = uExcluded,
                    Browsers = uBrowsers
                };
            }

            var cfg = new MigrationConfig
            {
                RobocopyThreads = ParseInt(TxtRobocopyThreads.Text, 16),
                RobocopyInterPacketGapMs = ParseInt(TxtRobocopyIpg.Text, 0),
                PreBackupHookScript = TxtPreBackupHook.Text.Trim(),
                PostRestoreHookScript = TxtPostRestoreHook.Text.Trim(),
                IncludeRootData = ChkRootData.IsChecked == true,
                IncludeUserProfiles = ChkUserProfiles.IsChecked == true,
                IncludeBrowsers = ChkBrowsers.IsChecked == true,
                IncludeSettings = ChkSettings.IsChecked == true,
                IncludePowerApps = ChkPowerApps.IsChecked == true,
                IncludeSoftwareInventory = ChkSoftware.IsChecked == true,
                ExportWingetList = ChkSoftware.IsChecked == true,
                VerifyIntegrity = ChkIntegrity.IsChecked == true,
                DifferentialMode = ChkDifferential.IsChecked == true,
                CompressBackup = ChkCompress.IsChecked == true,
                UseVss = ChkVss.IsChecked == true,
                IncludeDrivers = ChkDrivers.IsChecked == true,
                SelectedUsers = selectedUsers.Select(u => u.Username).ToList(),
                SelectedRootFolders = _customRootFolders ?? new List<string>(),
                ExcludedRootFolders = _customExcludedRootFolders ?? new List<string>(),
                UserSelections = userSelections
            };

            if (dlg.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                ConfigManager.SaveConfigJson(cfg, dlg.FileName);
            else
                ConfigManager.SaveConfigYaml(cfg, dlg.FileName);

            Log($"Saved config preset: {dlg.FileName}");
        }

        private void BtnLoadPreset_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "Config Files (*.yaml;*.yml;*.json)|*.yaml;*.yml;*.json" };
            if (dlg.ShowDialog() != true) return;

            try
            {
                var cfg = ConfigManager.LoadAutoConfig(dlg.FileName);
                if (cfg == null)
                {
                    MessageBox.Show("Failed to parse preset file.", "Preset Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                TxtRobocopyThreads.Text = Math.Clamp(cfg.RobocopyThreads, 1, 128).ToString();
                TxtRobocopyIpg.Text = Math.Max(0, cfg.RobocopyInterPacketGapMs).ToString();
                TxtPreBackupHook.Text = cfg.PreBackupHookScript;
                TxtPostRestoreHook.Text = cfg.PostRestoreHookScript;

                ChkRootData.IsChecked = cfg.IncludeRootData;
                ChkUserProfiles.IsChecked = cfg.IncludeUserProfiles;
                ChkBrowsers.IsChecked = cfg.IncludeBrowsers;
                ChkSettings.IsChecked = cfg.IncludeSettings;
                ChkPowerApps.IsChecked = cfg.IncludePowerApps;
                ChkSoftware.IsChecked = cfg.IncludeSoftwareInventory;
                ChkIntegrity.IsChecked = cfg.VerifyIntegrity;
                ChkDifferential.IsChecked = cfg.DifferentialMode;
                ChkCompress.IsChecked = cfg.CompressBackup;
                ChkVss.IsChecked = cfg.UseVss;
                ChkDrivers.IsChecked = cfg.IncludeDrivers;

                if (cfg.SelectedUsers.Count > 0)
                {
                    var wanted = new HashSet<string>(cfg.SelectedUsers, StringComparer.OrdinalIgnoreCase);
                    foreach (var up in _userProfiles)
                        up.IsSelected = wanted.Contains(up.Username);
                }

                // Refresh available browsers for the newly selected users before applying per-user browser selections
                LoadDetectedBrowsersForUi();

                _customRootFolders = cfg.SelectedRootFolders.Count > 0 ? new List<string>(cfg.SelectedRootFolders) : null;
                _customExcludedRootFolders = cfg.ExcludedRootFolders.Count > 0 ? new List<string>(cfg.ExcludedRootFolders) : null;

                var loadedUserFolders = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var loadedUserExcluded = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var selectedBrowserRelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool hasExplicitBrowserSelection = false;

                var activeSelectedUsers = _userProfiles.Where(u => u.IsSelected).ToList();
                var selectionTargets = activeSelectedUsers.Count > 0
                    ? activeSelectedUsers.Select(u => u.Username).ToList()
                    : cfg.UserSelections.Keys.ToList();

                foreach (var username in selectionTargets)
                {
                    if (!cfg.TryGetUserSelection(username, out var sel) || sel == null)
                        continue;

                    if (sel.Folders != null && sel.Folders.Count > 0)
                        loadedUserFolders[username] = new List<string>(sel.Folders);
                    if (sel.ExcludedFolders != null && sel.ExcludedFolders.Count > 0)
                        loadedUserExcluded[username] = new List<string>(sel.ExcludedFolders);
                    if (sel.Browsers != null)
                    {
                        hasExplicitBrowserSelection = true;
                        foreach (var relPath in sel.Browsers)
                        {
                            if (!string.IsNullOrWhiteSpace(relPath))
                                selectedBrowserRelPaths.Add(relPath);
                        }
                    }
                }

                _customUserFolders = loadedUserFolders.Count > 0 ? loadedUserFolders : null;
                _customUserExcludedFolders = loadedUserExcluded.Count > 0 ? loadedUserExcluded : null;

                if (hasExplicitBrowserSelection && (selectedBrowserRelPaths.Count > 0 || cfg.IncludeBrowsers))
                {
                    foreach (var b in _browserOptions)
                    {
                        b.IsSelected = selectedBrowserRelPaths.Contains(b.RelativePath);
                    }
                }

                UpdateUacShieldVisibility();
                ScheduleLiveEstimate();
                Log($"Loaded config preset: {dlg.FileName}");
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error loading preset: {ex.Message}", "Preset Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // --- Restore Source Inspection ---

        private void TxtRestorePath_TextChanged(object sender, TextChangedEventArgs e)
        {
            _restoreUsers.Clear();
            _restoreBackupHasMachineAdminTasks = false;
            LblRestoreCredentialInfo.Visibility = Visibility.Collapsed;
            ChkIncludeDriversOnRestore.Visibility = Visibility.Collapsed;
            ChkAllowPostRestoreHook.Visibility = Visibility.Collapsed;

            string path = TxtRestorePath.Text.Trim();
            if (string.IsNullOrWhiteSpace(path))
            {
                UpdateUacShieldVisibility();
                return;
            }

            try
            {
                if (File.Exists(path) && path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    using var archive = ZipFile.OpenRead(path);
                    var entryNames = new List<string>(archive.Entries.Count);
                    var entryLookup = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);

                    foreach (var entry in archive.Entries)
                    {
                        string norm = entry.FullName.Replace('\\', '/').TrimStart('/');
                        if (string.IsNullOrEmpty(norm)) continue;
                        entryNames.Add(norm);
                        if (!string.IsNullOrEmpty(entry.Name))
                            entryLookup[norm] = entry;
                    }

                    ZipArchiveEntry? cfgEntry = null;
                    bool isYaml = false;
                    if (entryLookup.TryGetValue("Migration.json", out var jsonEntry))
                    {
                        cfgEntry = jsonEntry;
                    }
                    else if (entryLookup.TryGetValue("Migration.yaml", out var yamlEntry))
                    {
                        cfgEntry = yamlEntry;
                        isYaml = true;
                    }

                    if (cfgEntry == null)
                    {
                        LblRestoreCredentialInfo.Text = "Compressed .zip selected, but no Migration.json or Migration.yaml was found at the archive root.";
                        LblRestoreCredentialInfo.Visibility = Visibility.Visible;
                        UpdateUacShieldVisibility();
                        return;
                    }

                    string cfgText;
                    using (var stream = cfgEntry.Open())
                    using (var reader = new StreamReader(stream))
                    {
                        cfgText = reader.ReadToEnd();
                    }

                    MigrationConfig? zipConfig = isYaml
                        ? ConfigManager.LoadConfigYamlFromString(cfgText)
                        : ConfigManager.LoadConfigJsonFromString(cfgText);
                    if (zipConfig == null)
                    {
                        LblRestoreCredentialInfo.Text = "Failed to parse Migration configuration inside .zip archive.";
                        LblRestoreCredentialInfo.Visibility = Visibility.Visible;
                        UpdateUacShieldVisibility();
                        return;
                    }

                    bool hasCred = entryLookup.ContainsKey("CredentialManager.dat");
                    bool hasBrowserPw = entryLookup.ContainsKey("BrowserPasswords.dat");
                    bool hasWifiDat = entryLookup.ContainsKey("WifiProfiles.dat");
                    bool hasManifest = entryLookup.ContainsKey(IntegrityVerifier.ManifestFileName);
                    bool hasDrivers = entryNames.Any(n => n.StartsWith("ExportedDrivers/", StringComparison.OrdinalIgnoreCase));
                    bool hasMachineTasks = RestoreEngine.HasMachineWideRestoreTasksFromPaths(entryNames, zipConfig);

                    PopulateRestoreUiFromInspection(zipConfig, hasCred, hasBrowserPw, hasWifiDat, hasManifest, hasDrivers, hasMachineTasks, isZipArchive: true);
                    return;
                }

                if (!Directory.Exists(path))
                {
                    UpdateUacShieldVisibility();
                    return;
                }

                string jsonConfig = Path.Combine(path, "Migration.json");
                string yamlConfig = Path.Combine(path, "Migration.yaml");
                string cfgPath = File.Exists(jsonConfig) ? jsonConfig : yamlConfig;
                if (!File.Exists(cfgPath)) return;

                MigrationConfig? config = ConfigManager.LoadAutoConfig(cfgPath);
                if (config == null) return;

                PopulateRestoreUiFromInspection(
                    config,
                    File.Exists(Path.Combine(path, "CredentialManager.dat")),
                    File.Exists(Path.Combine(path, "BrowserPasswords.dat")),
                    File.Exists(Path.Combine(path, "WifiProfiles.dat")),
                    File.Exists(Path.Combine(path, IntegrityVerifier.ManifestFileName)),
                    Directory.Exists(Path.Combine(path, "ExportedDrivers")),
                    RestoreEngine.HasMachineWideRestoreTasks(path, config),
                    isZipArchive: false);
            }
            catch (Exception ex)
            {
                Log($"[Warning] Could not inspect backup config: {ex.Message}");
            }
        }

        private void PopulateRestoreUiFromInspection(
            MigrationConfig config,
            bool hasCredManager,
            bool hasBrowserPw,
            bool hasWifiDat,
            bool hasManifest,
            bool hasDrivers,
            bool hasMachineAdminTasks,
            bool isZipArchive)
        {
            string currentUser = Environment.UserName;
            foreach (var srcUser in config.SelectedUsers)
            {
                string mappedTarget = config.UserNameMapping.TryGetValue(srcUser, out var m) && !string.IsNullOrWhiteSpace(m)
                    ? m
                    : (AvailableTargetUsernames.Any(a => string.Equals(a, srcUser, StringComparison.OrdinalIgnoreCase)) ? srcUser : currentUser);

                _restoreUsers.Add(new RestoreUserMappingItem
                {
                    SourceUsername = srcUser,
                    TargetUsername = mappedTarget,
                    IsSelected = true
                });
            }

            var credInfo = new List<string>();
            if (hasCredManager) credInfo.Add("✓ Credential Manager & Vault");
            if (hasBrowserPw) credInfo.Add("✓ Browser Passwords");
            if (hasWifiDat) credInfo.Add("✓ Encrypted Wi-Fi Keys");
            if (hasManifest)
            {
                credInfo.Add("✓ SHA-256 Manifest");
                ChkVerifyIntegrityOnRestore.IsChecked = true;
            }

            if (hasDrivers)
            {
                ChkIncludeDriversOnRestore.Visibility = Visibility.Visible;
            }

            if (!string.IsNullOrWhiteSpace(config.PostRestoreHookScript))
            {
                ChkAllowPostRestoreHook.Content = $"Run Post-Restore Hook: {Path.GetFileName(config.PostRestoreHookScript)}";
                ChkAllowPostRestoreHook.Visibility = Visibility.Visible;
            }

            if (credInfo.Count > 0)
            {
                string prefix = isZipArchive ? "Archive includes: " : "Backup includes: ";
                LblRestoreCredentialInfo.Text = prefix + string.Join(", ", credInfo);
                LblRestoreCredentialInfo.Visibility = Visibility.Visible;
            }
            else if (isZipArchive)
            {
                LblRestoreCredentialInfo.Text = "Compressed .zip backup archive loaded — will extract automatically on restore.";
                LblRestoreCredentialInfo.Visibility = Visibility.Visible;
            }

            _restoreBackupHasMachineAdminTasks = hasMachineAdminTasks;
            UpdateUacShieldVisibility();
        }

        // --- Folder Customizer ---

        private async void BtnCustomizeFolders_Click(object sender, RoutedEventArgs e)
        {
            var selectedUsers = _userProfiles.Where(u => u.IsSelected).ToList();
            if (selectedUsers.Count == 0)
            {
                MessageBox.Show("Please select at least one user profile first.", "No Users Selected", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            bool includeRoot = ChkRootData.IsChecked == true;

            var modal = new FolderPickerModal(
                selectedUsers,
                includeRoot,
                _customUserFolders,
                _customUserExcludedFolders,
                _customRootFolders,
                _customExcludedRootFolders,
                TxtBackupPath.Text)
            {
                Owner = this
            };

            if (modal.ShowDialog() == true)
            {
                _customUserFolders = new Dictionary<string, List<string>>(modal.UserFoldersMap, StringComparer.OrdinalIgnoreCase);
                _customUserExcludedFolders = new Dictionary<string, List<string>>(modal.UserExcludedFoldersMap, StringComparer.OrdinalIgnoreCase);

                if (includeRoot)
                {
                    _customRootFolders = new List<string>(modal.SelectedRootFolders);
                    _customExcludedRootFolders = new List<string>(modal.ExcludedRootFolders);
                }

                int totalIncluded = _customUserFolders.Values.Sum(v => v.Count) + (_customRootFolders?.Count ?? 0);
                int totalExcluded = _customUserExcludedFolders.Values.Sum(v => v.Count) + (_customExcludedRootFolders?.Count ?? 0);

                Log($"Custom folder selection updated: {totalIncluded} top-level folders included, {totalExcluded} subfolders excluded.");
                await UpdateLiveEstimateAsync();
            }
        }

        // --- Option Handlers & UAC Shield Visibility ---

        private void EstimateOption_Changed(object sender, RoutedEventArgs e)
        {
            if (!_isUiReady) return;
            ScheduleLiveEstimate();
        }

        private void ChkBrowsers_Changed(object sender, RoutedEventArgs e)
        {
            if (BrowserChecklistBorder != null)
                BrowserChecklistBorder.IsEnabled = ChkBrowsers?.IsChecked == true;
            if (!_isUiReady) return;
            ScheduleLiveEstimate();
        }

        private void ElevationOption_Changed(object sender, RoutedEventArgs e)
        {
            if (!_isUiReady) return;
            UpdateUacShieldVisibility();
        }

        private void CredentialOption_Changed(object sender, RoutedEventArgs e)
        {
            if (!_isUiReady) return;
            UpdateUacShieldVisibility();

            if (PasswordWarningBanner != null)
            {
                bool showWarning = ChkBrowserPasswords?.IsChecked == true || ChkCredentialManager?.IsChecked == true;
                PasswordWarningBanner.Visibility = showWarning ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private void RestoreMode_Changed(object sender, RoutedEventArgs e)
        {
            if (LblRestoreButton != null)
            {
                LblRestoreButton.Text = RadRestoreNow?.IsChecked == true
                    ? "Restore Migration Data Now"
                    : "Stage Migration Data for First Logon";
            }
            if (!_isUiReady) return;
            UpdateUacShieldVisibility();
        }

        private void UpdateUacShieldVisibility()
        {
            if (UacShieldBackup == null || UacShieldRestore == null) return;

            if (_isAlreadyElevated)
            {
                UacShieldBackup.Visibility = Visibility.Collapsed;
                UacShieldRestore.Visibility = Visibility.Collapsed;
                return;
            }

            bool backupNeedsAdmin =
                ChkSettings?.IsChecked == true ||
                ChkVss?.IsChecked == true ||
                ChkDrivers?.IsChecked == true ||
                _userProfiles.Any(u => u.IsSelected && !string.Equals(u.Username, Environment.UserName, StringComparison.OrdinalIgnoreCase));

            UacShieldBackup.Visibility = backupNeedsAdmin ? Visibility.Visible : Visibility.Collapsed;

            bool restoreNeedsAdmin = RadStageLogon?.IsChecked == true ||
                                     ChkIncludeDriversOnRestore?.IsChecked == true ||
                                     _restoreBackupHasMachineAdminTasks;
            UacShieldRestore.Visibility = restoreNeedsAdmin ? Visibility.Visible : Visibility.Collapsed;
        }

        // --- Backup Execution ---

        private void BtnDryRun_Click(object sender, RoutedEventArgs e) => ExecuteBackupAsync(dryRun: true);
        private void BtnStartBackup_Click(object sender, RoutedEventArgs e) => ExecuteBackupAsync(dryRun: false);

        private async void ExecuteBackupAsync(bool dryRun)
        {
            string dest = TxtBackupPath.Text.Trim();
            if (string.IsNullOrWhiteSpace(dest))
            {
                MessageBox.Show("Please select a valid destination folder.", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!Directory.Exists(dest))
            {
                bool rootExists = false;
                try
                {
                    string? root = Path.GetPathRoot(Path.GetFullPath(dest));
                    rootExists = !string.IsNullOrEmpty(root) && Directory.Exists(root);
                }
                catch { }

                if (dryRun && rootExists)
                {
                    // Dry-run simulation never writes files, so allow non-existent target folder on an existing volume
                }
                else if (!dryRun && rootExists && MessageBox.Show(
                    $"Destination folder does not exist:\n{dest}\n\nCreate this folder now?",
                    "Create Destination Folder",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question) == MessageBoxResult.Yes)
                {
                    Directory.CreateDirectory(dest);
                }
                else
                {
                    MessageBox.Show("Please select a valid destination folder.", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            var selectedUsers = _userProfiles.Where(u => u.IsSelected).ToList();
            if (selectedUsers.Count == 0)
            {
                MessageBox.Show("Please select at least one user profile.", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string browserPasswordMode = "native";
            bool exportBrowserPasswords = !dryRun && ChkBrowserPasswords?.IsChecked == true;
            DateTime? assistedStartUtc = null;

            if (exportBrowserPasswords)
            {
                var modeResult = MessageBox.Show(
                    "How would you like to export browser passwords?\n\n" +
                    "YES — Automated (Native)\n" +
                    "Reads browser password databases directly. Faster, but Chrome/Edge v20 App-Bound keys or behavior-based AV may require Browser-Assisted export.\n\n" +
                    "NO — Browser-Assisted (Manual)\n" +
                    "Opens each browser to its password manager page so you can export CSVs manually (zero AV risk; works for all v20 entries).\n\n" +
                    "CANCEL — Skip browser password export",
                    "Browser Password Export Mode",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);

                if (modeResult == MessageBoxResult.Cancel)
                {
                    exportBrowserPasswords = false;
                }
                else if (modeResult == MessageBoxResult.No)
                {
                    browserPasswordMode = "browser-assisted";
                    assistedStartUtc = DateTime.UtcNow.AddSeconds(-5);

                    string currentUserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    var browserProfiles = BrowserPasswordExporter.GetBrowserProfilesForAssistedExport(currentUserProfile);

                    if (browserProfiles.Count > 0)
                    {
                        foreach (var (browser, profile, exePath) in browserProfiles)
                        {
                            Log($"Opening {browser} ({profile}) to password manager page...");
                            BrowserPasswordExporter.OpenBrowserPasswordPage(browser, profile, exePath);
                        }

                        MessageBox.Show(
                            $"ProfileShift has opened {browserProfiles.Count} browser profile(s).\n\n" +
                            "For each browser:\n" +
                            "1. Click Export passwords\n" +
                            "2. Confirm with your Windows PIN/password\n" +
                            "3. Save the CSV to your Downloads folder\n\n" +
                            "Click OK when finished — ProfileShift will encrypt and shred the CSVs before copying Downloads.",
                            "Export Browser Passwords",
                            MessageBoxButton.OK,
                            MessageBoxImage.Information);
                    }
                }
            }

            bool exportCredentialManager = !dryRun && ChkCredentialManager?.IsChecked == true;
            bool needsPassphrase = exportCredentialManager || exportBrowserPasswords;
            string credentialPassphrase = string.Empty;

            if (needsPassphrase)
            {
                credentialPassphrase = PromptForPassphrase(
                    "Set Backup Vault Passphrase",
                    "Enter and confirm a passphrase to encrypt credentials, Wi-Fi keys, and SSH private keys with AES-256-GCM.",
                    requireConfirmation: true);

                if (string.IsNullOrEmpty(credentialPassphrase))
                {
                    Log("[Warning] Credential export cancelled — no passphrase provided.");
                    exportCredentialManager = false;
                    exportBrowserPasswords = false;
                }
            }

            BtnStartBackup.IsEnabled = false;
            BtnDryRun.IsEnabled = false;
            BtnCancelBackup.IsEnabled = true;
            _cts = new CancellationTokenSource();

            try
            {
                var rootFolders = ChkRootData.IsChecked == true
                    ? (_customRootFolders ?? FolderScanner.GetRootDriveFolders(dest))
                    : new List<string>();

                var userFoldersMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var userBrowsersMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var checkedBrowserNames = new HashSet<string>(
                    _browserOptions.Where(b => b.IsSelected).Select(b => b.Name),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var user in selectedUsers)
                {
                    if (ChkUserProfiles.IsChecked == true)
                    {
                        userFoldersMap[user.Username] = _customUserFolders != null && _customUserFolders.TryGetValue(user.Username, out var uFolders)
                            ? uFolders
                            : FolderScanner.GetUserSelectableFolders(user.ProfilePath);
                    }

                    if (ChkBrowsers.IsChecked == true)
                    {
                        var available = BrowserDetector.GetAvailableBrowsers(user.ProfilePath);
                        userBrowsersMap[user.Username] = available
                            .Where(b => b.IsInstalled && checkedBrowserNames.Contains(b.Name))
                            .Select(b => b.RelativePath)
                            .ToList();
                    }
                }

                var options = new BackupOptions
                {
                    IncludeRootData = ChkRootData.IsChecked == true,
                    IncludeUserProfiles = ChkUserProfiles.IsChecked == true,
                    IncludeBrowsers = ChkBrowsers.IsChecked == true,
                    IncludeSettings = ChkSettings.IsChecked == true,
                    IncludePowerApps = ChkPowerApps.IsChecked == true,
                    IncludeSoftwareInventory = ChkSoftware.IsChecked == true,
                    ExportWingetList = ChkSoftware.IsChecked == true,
                    VerifyIntegrity = ChkIntegrity.IsChecked == true,
                    DifferentialMode = ChkDifferential.IsChecked == true,
                    CompressBackup = ChkCompress.IsChecked == true,
                    UseVss = ChkVss.IsChecked == true,
                    IncludeDrivers = ChkDrivers.IsChecked == true,
                    DryRun = dryRun,
                    RobocopyThreads = ParseInt(TxtRobocopyThreads.Text, 16),
                    RobocopyInterPacketGapMs = ParseInt(TxtRobocopyIpg.Text, 0),
                    PreBackupHookScript = TxtPreBackupHook.Text.Trim(),
                    PostRestoreHookScript = TxtPostRestoreHook.Text.Trim(),
                    AllowHooks = true,
                    ExportCredentialManager = exportCredentialManager,
                    ExportBrowserPasswords = exportBrowserPasswords,
                    BrowserPasswordMode = browserPasswordMode,
                    CredentialPassphrase = credentialPassphrase,
                    PreCalculatedBytes = dryRun ? -1 : _lastEstimatedBytes
                };

                var result = await _backupEngine.RunBackupAsync(
                    dest, selectedUsers, rootFolders, userFoldersMap, userBrowsersMap,
                    _cts.Token, options, _customUserExcludedFolders, _customExcludedRootFolders, assistedStartUtc);

                if (result.V20BlockedBrowsers.Count > 0)
                {
                    MessageBox.Show(
                        "Some browsers use Windows App-Bound Encryption (v20) which blocks native extraction:\n\n" +
                        string.Join(", ", result.V20BlockedBrowsers) +
                        "\n\nTip: Re-run browser password export using 'Browser-Assisted (Manual)' mode to export v20 passwords cleanly.",
                        "App-Bound Password Notice",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }

                if (result.Success)
                {
                    string summary = dryRun
                        ? "Dry-run simulation finished cleanly! Check the log output for details."
                        : $"Backup completed!\nFolder: {result.BackupFolderPath}" +
                          (string.IsNullOrEmpty(result.ArchivePath) ? "" : $"\nArchive: {result.ArchivePath}") +
                          (result.HadCopyErrors ? "\n\nNote: One or more locked/inaccessible files raised Robocopy warnings — review Logs." : "");

                    MessageBox.Show(summary, dryRun ? "Dry Run Complete" : "Backup Complete", MessageBoxButton.OK,
                        result.HadCopyErrors ? MessageBoxImage.Warning : MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                Log($"[Error] Unexpected backup failure: {ex.Message}");
                MessageBox.Show($"Backup failed: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                BtnStartBackup.IsEnabled = true;
                BtnDryRun.IsEnabled = true;
                BtnCancelBackup.IsEnabled = false;
                TxtTelemetry.Text = string.Empty;
            }
        }

        private void BtnCancelBackup_Click(object sender, RoutedEventArgs e)
        {
            _cts?.Cancel();
            Log("[Warning] Cancelling operation...");
        }

        // --- Restore Execution ---

        private async void BtnStartRestore_Click(object sender, RoutedEventArgs e)
        {
            string src = TxtRestorePath.Text.Trim();
            bool validDir = Directory.Exists(src);
            bool validZip = File.Exists(src) && src.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(src) || (!validDir && !validZip))
            {
                MessageBox.Show("Please select a valid backup folder or .zip archive.", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            BtnStartRestore.IsEnabled = false;
            try
            {
                string? tempZipExtracted = null;
                string resolvedSrc = src;

                if (validZip)
                {
                    var (resPath, extRoot) = RestoreEngine.ResolveBackupDirectory(src, msg => Log(msg));
                    resolvedSrc = resPath;
                    tempZipExtracted = extRoot;
                }

                try
                {
                    string cfgPath = Path.Combine(resolvedSrc, "Migration.json");
                    if (!File.Exists(cfgPath)) cfgPath = Path.Combine(resolvedSrc, "Migration.yaml");
                    MigrationConfig? loadedCfg = File.Exists(cfgPath) ? ConfigManager.LoadAutoConfig(cfgPath) : null;

                    var selectedMappings = _restoreUsers.Where(u => u.IsSelected).ToList();
                    var selectedSourceUsers = _restoreUsers.Count > 0
                        ? selectedMappings.Select(m => m.SourceUsername).ToList()
                        : (loadedCfg?.SelectedUsers ?? new List<string>());

                    if (selectedSourceUsers.Count == 0)
                    {
                        MessageBox.Show("No users selected to restore.", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    var userMapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var m in selectedMappings)
                    {
                        if (!string.IsNullOrWhiteSpace(m.TargetUsername))
                            userMapping[m.SourceUsername] = m.TargetUsername.Trim();
                    }

                    // Prompt once for passphrase if backup has encrypted files
                    bool hasSecrets =
                        File.Exists(Path.Combine(resolvedSrc, "CredentialManager.dat")) ||
                        File.Exists(Path.Combine(resolvedSrc, "BrowserPasswords.dat")) ||
                        File.Exists(Path.Combine(resolvedSrc, "WifiProfiles.dat")) ||
                        Directory.GetFiles(resolvedSrc, "SshVault.dat", SearchOption.AllDirectories).Length > 0;

                    string passphrase = string.Empty;
                    if (hasSecrets)
                    {
                        passphrase = PromptForPassphrase(
                            "Enter Backup Vault Passphrase",
                            "Encrypted credentials, Wi-Fi profiles, or SSH keys were found in this backup.\nEnter the passphrase set during backup (or Cancel to restore files/settings without secrets).",
                            requireConfirmation: false);
                    }

                    var options = new RestoreOptions
                    {
                        BackupSourcePath = resolvedSrc,
                        SelectedSourceUsers = selectedSourceUsers,
                        UserMapping = userMapping,
                        VerifyIntegrity = ChkVerifyIntegrityOnRestore.IsChecked == true,
                        IncludeDrivers = ChkIncludeDriversOnRestore.IsChecked == true,
                        AllowPostRestoreHook = ChkAllowPostRestoreHook.IsChecked == true,
                        Passphrase = passphrase
                    };

                    if (RadRestoreNow.IsChecked == true)
                    {
                        var res = await _restoreEngine.RunImmediateActiveUserRestoreAsync(
                            options,
                            () => Dispatcher.Invoke(() => { try { Activate(); } catch { } }),
                            fn => Dispatcher.InvokeAsync(fn).Task.Unwrap(),
                            () => Dispatcher.Invoke(() => new WindowInteropHelper(this).EnsureHandle()));

                        if (res.PasswordImportResult != null && !string.IsNullOrEmpty(res.PasswordImportResult.TempCsvDirectory))
                        {
                            _pendingTempCsvDirToShred = res.PasswordImportResult.TempCsvDirectory;
                            var shredChoice = MessageBox.Show(
                                $"Browser passwords have been prepared in temporary CSV files:\n{_pendingTempCsvDirToShred}\n\n" +
                                "Import them in the opened browser password manager pages now.\n\n" +
                                "Click OK once finished to securely SHRED the temporary CSV files from disk!",
                                "Import Browser Passwords & Shred Temp CSVs",
                                MessageBoxButton.OKCancel,
                                MessageBoxImage.Information);

                            if (shredChoice == MessageBoxResult.OK)
                            {
                                PortableEncryption.SecureDeleteDirectory(_pendingTempCsvDirToShred);
                                _pendingTempCsvDirToShred = null;
                                Log("Temporary browser password CSV files shredded securely.");
                            }
                        }

                        if (res.Success)
                        {
                            MessageBox.Show("Active-user migration restore completed! A summary report has been placed on your Desktop.", "Restore Complete", MessageBoxButton.OK, MessageBoxImage.Information);
                        }
                    }
                    else
                    {
                        // Staged mode: also restore active user credentials immediately if current user is targeted
                        string currentUser = Environment.UserName;
                        bool currentUserTargeted = selectedSourceUsers.Any(u => string.Equals(u, currentUser, StringComparison.OrdinalIgnoreCase)) ||
                                                   userMapping.Values.Any(v => string.Equals(v, currentUser, StringComparison.OrdinalIgnoreCase));

                        if (!string.IsNullOrEmpty(passphrase) && currentUserTargeted)
                        {
                            if (File.Exists(Path.Combine(resolvedSrc, "CredentialManager.dat")))
                                CredentialManagerExporter.ImportCredentials(resolvedSrc, passphrase, msg => Log(msg));

                            if (File.Exists(Path.Combine(resolvedSrc, "BrowserPasswords.dat")))
                            {
                                var pwRes = BrowserPasswordExporter.ImportBrowserPasswords(resolvedSrc, passphrase, msg => Log(msg));
                                if (!string.IsNullOrEmpty(pwRes.TempCsvDirectory))
                                    _pendingTempCsvDirToShred = pwRes.TempCsvDirectory;
                            }
                        }

                        bool stagedOk;
                        if (!_isAlreadyElevated)
                        {
                            // Run elevated staging ONCE asynchronously so GUI stays responsive
                            stagedOk = await Task.Run(() => ElevatedHelper.RunElevatedRestoreStage(resolvedSrc, options, msg => Log(msg)));
                        }
                        else
                        {
                            stagedOk = await _restoreEngine.StageRestoreAsync(options);
                        }

                        if (stagedOk)
                        {
                            MessageBox.Show(
                                "Profile staging completed successfully!\nWhen target user(s) log in, interactive integration will run automatically and clean up afterward.",
                                "Staging Complete",
                                MessageBoxButton.OK,
                                MessageBoxImage.Information);
                        }
                        else
                        {
                            MessageBox.Show("Staging failed or UAC was cancelled. Review the logs for details.", "Staging Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                        }
                    }
                }
                finally
                {
                    if (!string.IsNullOrEmpty(tempZipExtracted))
                    {
                        try { Directory.Delete(tempZipExtracted, true); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"[Error] Unexpected restore failure: {ex.Message}");
                MessageBox.Show($"Restore error: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                BtnStartRestore.IsEnabled = true;
            }
        }

        // --- Logs & Helpers ---

        private void BtnViewLogs_Click(object sender, RoutedEventArgs e)
        {
            var lines = TxtLog.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var modal = new LogViewerModal(lines) { Owner = this };
            modal.ShowDialog();
        }

        private void Log(string message)
        {
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.Invoke(() =>
            {
                string timestamp = DateTime.Now.ToString("HH:mm:ss");
                string formatted = message.StartsWith("[Info]", StringComparison.OrdinalIgnoreCase) ||
                                   message.StartsWith("[Warning]", StringComparison.OrdinalIgnoreCase) ||
                                   message.StartsWith("[Error]", StringComparison.OrdinalIgnoreCase)
                    ? $"[{timestamp}] {message}"
                    : $"[{timestamp}] [Info] {message}";

                TxtLog.AppendText(formatted + "\n");
                TxtLog.ScrollToEnd();
            });
        }

        private static int ParseInt(string? text, int fallback) =>
            int.TryParse(text?.Trim(), out int val) ? val : fallback;

        private string PromptForPassphrase(string title, string message, bool requireConfirmation)
        {
            var dialog = new Window
            {
                Title = title,
                Width = 440,
                MinHeight = requireConfirmation ? 260 : 210,
                SizeToContent = SizeToContent.Height,
                Icon = Icon,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                ResizeMode = ResizeMode.NoResize,
                Background = (Brush)FindResource("BgDarkBrush"),
                Foreground = (Brush)FindResource("TextMainBrush"),
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 13
            };
            dialog.SourceInitialized += (_, _) => DwmHelper.EnableDarkModeTitleBar(dialog);

            var stack = new StackPanel { Margin = new Thickness(16) };
            stack.Children.Add(new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)FindResource("TextMainBrush"),
                Margin = new Thickness(0, 0, 0, 12)
            });

            var pwBox = new PasswordBox
            {
                Height = 32,
                Margin = new Thickness(0, 0, 0, 10)
            };
            stack.Children.Add(pwBox);

            PasswordBox? confirmBox = null;
            if (requireConfirmation)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = "Confirm Passphrase:",
                    Foreground = (Brush)FindResource("TextMutedBrush"),
                    FontSize = 12,
                    Margin = new Thickness(0, 0, 0, 4)
                });
                confirmBox = new PasswordBox
                {
                    Height = 32,
                    Margin = new Thickness(0, 0, 0, 10)
                };
                stack.Children.Add(confirmBox);
            }

            var errText = new TextBlock
            {
                Text = string.Empty,
                Foreground = (Brush)FindResource("AccentDangerBrush"),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 0, 6)
            };
            stack.Children.Add(errText);

            var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var btnOk = new Button
            {
                Content = "OK",
                Width = 84,
                Height = 30,
                Background = (Brush)FindResource("AccentPrimaryBrush"),
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 8, 0),
                IsDefault = true
            };
            btnOk.Click += (_, _) =>
            {
                if (string.IsNullOrEmpty(pwBox.Password))
                {
                    errText.Text = "Passphrase cannot be empty.";
                    return;
                }
                if (requireConfirmation && pwBox.Password.Length < 4)
                {
                    errText.Text = "Please enter at least 4 characters.";
                    return;
                }
                if (requireConfirmation && confirmBox != null && pwBox.Password != confirmBox.Password)
                {
                    errText.Text = "Passphrases do not match.";
                    return;
                }
                dialog.DialogResult = true;
                dialog.Close();
            };

            var btnCancel = new Button
            {
                Content = "Cancel",
                Width = 84,
                Height = 30,
                Background = (Brush)FindResource("BgInputBrush"),
                Foreground = (Brush)FindResource("TextMainBrush"),
                IsCancel = true
            };

            btnPanel.Children.Add(btnOk);
            btnPanel.Children.Add(btnCancel);
            stack.Children.Add(btnPanel);
            dialog.Content = stack;

            return dialog.ShowDialog() == true ? pwBox.Password : string.Empty;
        }
    }
}

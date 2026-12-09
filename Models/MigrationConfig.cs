using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace ProfileShift.Models
{
    public class MigrationConfig
    {
        public string SchemaVersion { get; set; } = "1.5.0";
        public string OSBuild { get; set; } = string.Empty;
        public string SourceMachineName { get; set; } = string.Empty;
        public string SourceDomain { get; set; } = string.Empty;
        public string SourceSystemDrive { get; set; } = @"C:\";
        public DateTime MigrationTime { get; set; } = DateTime.Now;

        // Performance & Automation
        public int RobocopyThreads { get; set; } = 16;
        public int RobocopyInterPacketGapMs { get; set; } = 0;
        public string PreBackupHookScript { get; set; } = string.Empty;
        public string PostRestoreHookScript { get; set; } = string.Empty;

        // Scope & Feature Toggles recorded in backup
        public bool IncludeRootData { get; set; } = true;
        public bool IncludeUserProfiles { get; set; } = true;
        public bool IncludeBrowsers { get; set; } = true;
        public bool IncludeSettings { get; set; } = true;
        public bool IncludeSoftwareInventory { get; set; } = true;
        public bool IncludePowerApps { get; set; } = true;
        public bool ExportWingetList { get; set; } = true;
        public bool VerifyIntegrity { get; set; } = false;
        public bool DifferentialMode { get; set; } = false;
        public bool CompressBackup { get; set; } = false;
        public bool UseVss { get; set; } = false;
        public bool IncludeDrivers { get; set; } = false;
        public bool DryRun { get; set; } = false;

        // Security & Integrity State
        public bool WifiProfilesEncrypted { get; set; } = false;
        public bool IntegrityManifestGenerated { get; set; } = false;
        public bool WingetExported { get; set; } = false;
        public bool DriversExported { get; set; } = false;

        // Custom Filter Overrides
        public List<string> CustomExcludedExtensions { get; set; } = new List<string>();
        public List<string> CustomExcludedDirectories { get; set; } = new List<string>();
        public List<string> BrowserComponents { get; set; } = new List<string>();

        // Selections
        public List<string> SelectedUsers { get; set; } = new List<string>();
        public List<string> SelectedRootFolders { get; set; } = new List<string>();
        public List<string> ExcludedRootFolders { get; set; } = new List<string>();
        public Dictionary<string, UserSelection> UserSelections { get; set; } = new Dictionary<string, UserSelection>();
        public Dictionary<string, string> UserNameMapping { get; set; } = new Dictionary<string, string>();

        // Inventory & Printers
        public List<PrinterInfo> Printers { get; set; } = new List<PrinterInfo>();
        public List<string> SystemSoftware { get; set; } = new List<string>();
        public Dictionary<string, List<string>> UserSoftware { get; set; } = new Dictionary<string, List<string>>();

        public bool TryGetUserSelection(string username, out UserSelection? selection)
        {
            if (UserSelections.TryGetValue(username, out selection))
                return true;

            foreach (var kvp in UserSelections)
            {
                if (string.Equals(kvp.Key, username, StringComparison.OrdinalIgnoreCase))
                {
                    selection = kvp.Value;
                    return true;
                }
            }

            selection = null;
            return false;
        }
    }

    public class UserSelection
    {
        public List<string> Folders { get; set; } = new List<string>();
        public List<string> ExcludedFolders { get; set; } = new List<string>();
        public List<string> Browsers { get; set; } = new List<string>();
        public UserSettings Settings { get; set; } = new UserSettings();
        public Dictionary<string, string> EnvironmentVariables { get; set; } = new Dictionary<string, string>();
        public Dictionary<string, EnvVarEntry> EnvironmentVariablesTyped { get; set; } = new Dictionary<string, EnvVarEntry>();
        public List<TaskbarPinInfo> TaskbarPins { get; set; } = new List<TaskbarPinInfo>();
        public List<string> SelectedPrinterNames { get; set; } = new List<string>();
        public List<string> VsCodeExtensions { get; set; } = new List<string>();

        public bool CredentialManagerExported { get; set; }
        public bool BrowserPasswordsExported { get; set; }
        public string BrowserPasswordExportMode { get; set; } = string.Empty;
        public bool DesktopIconsExported { get; set; }
        public bool WallpaperCopied { get; set; }
        public string WallpaperBackupFileName { get; set; } = string.Empty;
        public bool PowerAppsExported { get; set; }
        public bool SshKeysEncrypted { get; set; }
    }

    public class EnvVarEntry
    {
        public string Value { get; set; } = string.Empty;
        public bool IsExpandable { get; set; }
    }

    public class TaskbarPinInfo
    {
        public int Order { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public string ShortcutFileName { get; set; } = string.Empty;
        public string TargetPath { get; set; } = string.Empty;
        public string Arguments { get; set; } = string.Empty;
        public string AppUserModelId { get; set; } = string.Empty;
        public bool IsPackagedApp { get; set; }
    }

    public class UserSettings
    {
        public int? AppsUseLightTheme { get; set; }
        public int? SystemUsesLightTheme { get; set; }
        public int? ColorPrevalence { get; set; }
        public int? TaskbarAl { get; set; }
        public int? ShowTaskViewButton { get; set; }
        public int? TaskbarDa { get; set; }
        public int? SearchboxTaskbarMode { get; set; }
        public string WallpaperPath { get; set; } = string.Empty;
        public List<DriveMapInfo> MappedDrives { get; set; } = new List<DriveMapInfo>();
    }

    public class DriveMapInfo
    {
        public string DriveLetter { get; set; } = string.Empty;
        public string RemotePath { get; set; } = string.Empty;
    }

    public class PrinterInfo
    {
        public string Name { get; set; } = string.Empty;
        public string DriverName { get; set; } = string.Empty;
        public string PortName { get; set; } = string.Empty;
        public string PortHostAddress { get; set; } = string.Empty;
        public int PortNumber { get; set; } = 9100;
        public bool IsNetworkPrinter { get; set; }
        public bool Shared { get; set; }
    }

    public class BrowserOption : INotifyPropertyChanged
    {
        private bool _isSelected = true;

        public string Name { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public bool IsInstalled { get; set; }
        public bool SupportsNativePasswordExport { get; set; }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public class RestoreUserMappingItem : INotifyPropertyChanged
    {
        private bool _isSelected = true;
        private string _targetUsername = string.Empty;

        public string SourceUsername { get; set; } = string.Empty;

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                }
            }
        }

        public string TargetUsername
        {
            get => _targetUsername;
            set
            {
                if (_targetUsername != value)
                {
                    _targetUsername = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TargetUsername)));
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public class ExportedCredential
    {
        public string TargetName { get; set; } = string.Empty;
        public string UserName { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public string CredentialBlobBase64 { get; set; } = string.Empty;
        public string TargetAlias { get; set; } = string.Empty;
        public string Comment { get; set; } = string.Empty;
        public int CredentialType { get; set; }
        public int Persistence { get; set; }

        // Windows Vault support
        public bool IsVaultCredential { get; set; }
        public string VaultResource { get; set; } = string.Empty;
        public string VaultSchemaGuid { get; set; } = string.Empty;
    }

    public class BrowserPasswordEntry
    {
        public string Browser { get; set; } = string.Empty;
        public string ProfileName { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string Username { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
    }

    public class BackupOptions
    {
        public string ConfigFormat { get; set; } = "both";
        public bool IncludeRootData { get; set; } = true;
        public bool IncludeUserProfiles { get; set; } = true;
        public bool IncludeBrowsers { get; set; } = true;
        public bool IncludeSettings { get; set; } = true;
        public bool IncludeSoftwareInventory { get; set; } = true;
        public bool IncludePowerApps { get; set; } = true;
        public bool ExportWingetList { get; set; } = true;
        public bool VerifyIntegrity { get; set; } = false;
        public bool DifferentialMode { get; set; } = false;
        public bool CompressBackup { get; set; } = false;
        public bool UseVss { get; set; } = false;
        public bool IncludeDrivers { get; set; } = false;
        public bool DryRun { get; set; } = false;

        public int RobocopyThreads { get; set; } = 16;
        public int RobocopyInterPacketGapMs { get; set; } = 0;
        public string PreBackupHookScript { get; set; } = string.Empty;
        public string PostRestoreHookScript { get; set; } = string.Empty;
        public bool AllowHooks { get; set; } = false;

        public bool ExportCredentialManager { get; set; } = false;
        public bool ExportBrowserPasswords { get; set; } = false;
        public string BrowserPasswordMode { get; set; } = "native";
        public string CredentialPassphrase { get; set; } = string.Empty;

        public List<string> CustomExcludedExtensions { get; set; } = new List<string>();
        public List<string> CustomExcludedDirectories { get; set; } = new List<string>();
        public List<string> BrowserComponents { get; set; } = new List<string>();
        public long PreCalculatedBytes { get; set; } = -1;
        public string? ExistingBackupFolder { get; set; }
    }
}

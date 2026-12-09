using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace ProfileShift.Core
{
    public class UserProfile : INotifyPropertyChanged
    {
        private bool _isSelected;
        public string Username { get; set; } = string.Empty;
        public string ProfilePath { get; set; } = string.Empty;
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

    public static class UserDetection
    {
        private static readonly string[] SystemUsers = new[]
        {
            "Public", "Default", "Default User", "All Users", "desktop.ini",
            "systemprofile", "LocalService", "NetworkService", "DefaultAppPool"
        };

        public static List<UserProfile> GetLocalUserProfiles()
        {
            var profiles = new List<UserProfile>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Prefer authoritative Windows ProfileList registry entries (local, AD domain, and S-1-12 Entra ID accounts)
            try
            {
                using RegistryKey? profileList = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
                if (profileList != null)
                {
                    foreach (string sid in profileList.GetSubKeyNames())
                    {
                        if (!sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) &&
                            !sid.StartsWith("S-1-12-1-", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        using RegistryKey? sub = profileList.OpenSubKey(sid);
                        string? profilePath = sub?.GetValue("ProfileImagePath")?.ToString();
                        if (string.IsNullOrWhiteSpace(profilePath) || !Directory.Exists(profilePath))
                            continue;

                        string folderName = Path.GetFileName(profilePath.TrimEnd('\\', '/'));
                        if (SystemUsers.Contains(folderName, StringComparer.OrdinalIgnoreCase))
                            continue;

                        if (seenPaths.Add(profilePath))
                        {
                            profiles.Add(new UserProfile
                            {
                                Username = folderName,
                                ProfilePath = profilePath,
                                IsSelected = string.Equals(folderName, Environment.UserName, StringComparison.OrdinalIgnoreCase)
                            });
                        }
                    }
                }
            }
            catch { }

            // 2. Fallback / supplement from %SystemDrive%\Users if ProfileList missed any or wasn't readable
            if (profiles.Count == 0)
            {
                string systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
                string usersDir = Path.Combine(systemDrive, "Users");

                if (Directory.Exists(usersDir))
                {
                    foreach (var dir in Directory.GetDirectories(usersDir))
                    {
                        string folderName = Path.GetFileName(dir);
                        if (!SystemUsers.Contains(folderName, StringComparer.OrdinalIgnoreCase) && seenPaths.Add(dir))
                        {
                            profiles.Add(new UserProfile
                            {
                                Username = folderName,
                                ProfilePath = dir,
                                IsSelected = string.Equals(folderName, Environment.UserName, StringComparison.OrdinalIgnoreCase)
                            });
                        }
                    }
                }
            }

            if (profiles.Count == 0)
            {
                profiles.Add(new UserProfile
                {
                    Username = Environment.UserName,
                    ProfilePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    IsSelected = true
                });
            }

            return profiles.OrderByDescending(p => p.IsSelected).ThenBy(p => p.Username, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }
}

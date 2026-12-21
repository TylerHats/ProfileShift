using System;
using System.IO;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace ProfileShift.Core
{
    public static class RegistryHiveHelper
    {
        /// <summary>
        /// Executes an action against the specified user's registry hive (HKCU).
        /// Uses Registry.CurrentUser when matching the active user, checks HKU\{SID} if already loaded,
        /// and temporarily loads NTUSER.DAT via reg.exe when running elevated for offline profiles.
        /// </summary>
        public static bool WithUserHive(
            string username,
            string userProfilePath,
            Action<RegistryKey> action,
            Action<string>? log = null)
        {
            if (string.IsNullOrWhiteSpace(username))
                return false;

            if (IsCurrentUser(username, userProfilePath))
            {
                action(Registry.CurrentUser);
                return true;
            }

            string? sid = TryResolveUserSid(username, userProfilePath);
            if (!string.IsNullOrEmpty(sid))
            {
                using RegistryKey? loadedUserKey = Registry.Users.OpenSubKey(sid, writable: false);
                if (loadedUserKey != null)
                {
                    action(loadedUserKey);
                    return true;
                }
            }

            string ntUserDat = Path.Combine(userProfilePath, "NTUSER.DAT");
            if (!File.Exists(ntUserDat))
            {
                log?.Invoke($"[Warning] Cannot read registry hive for '{username}' (NTUSER.DAT not found).");
                return false;
            }

            if (!ElevatedHelper.IsAlreadyElevated())
            {
                log?.Invoke($"[Warning] Skipping offline registry extraction for '{username}' (requires administrator privileges).");
                return false;
            }

            string tempSubKey = $"ProfileShift_Temp_{PathSafety.SanitizeFileName(username)}_{Guid.NewGuid():N}";
            string loadTarget = $@"HKU\{tempSubKey}";

            var loadRes = ProcessRunner.Run("reg.exe", new[] { "load", loadTarget, ntUserDat }, TimeSpan.FromSeconds(15));
            if (loadRes.ExitCode != 0)
            {
                log?.Invoke($"[Warning] Failed to load offline hive for '{username}': {loadRes.StdErr.Trim()}");
                return false;
            }

            try
            {
                using RegistryKey? tempKey = Registry.Users.OpenSubKey(tempSubKey, writable: false);
                if (tempKey != null)
                {
                    action(tempKey);
                    return true;
                }
                return false;
            }
            finally
            {
                // Release any open registry handles before unloading hive
                GC.Collect();
                GC.WaitForPendingFinalizers();
                ProcessRunner.Run("reg.exe", new[] { "unload", loadTarget }, TimeSpan.FromSeconds(15));
            }
        }

        public static string? TryGetRegistryRootNameForUser(string username)
        {
            if (string.Equals(username, Environment.UserName, StringComparison.OrdinalIgnoreCase))
                return "HKEY_CURRENT_USER";

            string? sid = TryResolveUserSid(username);
            if (!string.IsNullOrEmpty(sid))
            {
                using var key = Registry.Users.OpenSubKey(sid, false);
                if (key != null) return $@"HKEY_USERS\{sid}";
            }

            return null;
        }

        public static bool ExportSubKeyToRegFile(string username, string userProfilePath, string relativeSubKey, string outputRegPath, Action<string>? log = null)
        {
            if (IsCurrentUser(username, userProfilePath))
            {
                var res = ProcessRunner.Run("reg.exe", new[] { "export", $@"HKEY_CURRENT_USER\{relativeSubKey}", outputRegPath, "/y" }, TimeSpan.FromSeconds(15));
                return res.ExitCode == 0;
            }

            string? sid = TryResolveUserSid(username, userProfilePath);
            if (!string.IsNullOrEmpty(sid))
            {
                using var loaded = Registry.Users.OpenSubKey(sid, false);
                if (loaded != null)
                {
                    var res = ProcessRunner.Run("reg.exe", new[] { "export", $@"HKEY_USERS\{sid}\{relativeSubKey}", outputRegPath, "/y" }, TimeSpan.FromSeconds(15));
                    if (res.ExitCode == 0 && File.Exists(outputRegPath))
                    {
                        RewriteRegFileRootToHkcu(outputRegPath, $@"HKEY_USERS\{sid}");
                        return true;
                    }
                    return false;
                }
            }

            string ntUserDat = Path.Combine(userProfilePath, "NTUSER.DAT");
            if (!File.Exists(ntUserDat) || !ElevatedHelper.IsAlreadyElevated())
                return false;

            string tempSubKey = $"ProfileShift_Exp_{PathSafety.SanitizeFileName(username)}_{Guid.NewGuid():N}";
            string loadTarget = $@"HKU\{tempSubKey}";

            var loadRes = ProcessRunner.Run("reg.exe", new[] { "load", loadTarget, ntUserDat }, TimeSpan.FromSeconds(15));
            if (loadRes.ExitCode != 0)
                return false;

            try
            {
                var expRes = ProcessRunner.Run("reg.exe", new[] { "export", $@"HKEY_USERS\{tempSubKey}\{relativeSubKey}", outputRegPath, "/y" }, TimeSpan.FromSeconds(15));
                if (expRes.ExitCode == 0 && File.Exists(outputRegPath))
                {
                    // Rewrite temp hive path inside exported .reg file to HKEY_CURRENT_USER so target import works cleanly!
                    RewriteRegFileRootToHkcu(outputRegPath, $@"HKEY_USERS\{tempSubKey}");
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] Registry export failed for '{username}\\{relativeSubKey}': {ex.Message}");
                return false;
            }
            finally
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                ProcessRunner.Run("reg.exe", new[] { "unload", loadTarget }, TimeSpan.FromSeconds(15));
            }
        }

        private static void RewriteRegFileRootToHkcu(string regFilePath, string oldRootPrefix)
        {
            string content;
            using (var reader = new StreamReader(regFilePath, detectEncodingFromByteOrderMarks: true))
            {
                content = reader.ReadToEnd();
            }
            content = content.Replace(oldRootPrefix, "HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase);
            // reg.exe export produces UTF-16LE with BOM; preserve UTF-16LE BOM for reg.exe import
            File.WriteAllText(regFilePath, content, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
        }

        public static bool IsCurrentUser(string username, string? userProfilePath = null)
        {
            if (string.Equals(username, Environment.UserName, StringComparison.OrdinalIgnoreCase))
                return true;

            if (!string.IsNullOrWhiteSpace(userProfilePath))
            {
                string currentProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(currentProfile) &&
                    string.Equals(NormalizePath(userProfilePath), NormalizePath(currentProfile), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static string? TryResolveUserSid(string username, string? userProfilePath = null)
        {
            if (string.IsNullOrWhiteSpace(username) && string.IsNullOrWhiteSpace(userProfilePath))
                return null;

            string trimmedUser = (username ?? string.Empty).Trim();
            string? normalizedProfile = !string.IsNullOrWhiteSpace(userProfilePath) ? NormalizePath(userProfilePath) : null;

            // 1. Authoritative HKLM ProfileList lookup (supports local, AD domain, MSA, and S-1-12-1-* Entra ID accounts)
            try
            {
                using RegistryKey? profileList = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
                if (profileList != null)
                {
                    string? folderNameMatch = null;
                    string? translatedNameMatch = null;

                    foreach (string sid in profileList.GetSubKeyNames())
                    {
                        if (!sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) &&
                            !sid.StartsWith("S-1-12-1-", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (!IsValidSid(sid))
                            continue;

                        using RegistryKey? sub = profileList.OpenSubKey(sid);
                        string? rawPath = sub?.GetValue("ProfileImagePath")?.ToString();
                        if (!string.IsNullOrWhiteSpace(rawPath))
                        {
                            string expanded = NormalizePath(Environment.ExpandEnvironmentVariables(rawPath));
                            if (normalizedProfile != null &&
                                string.Equals(expanded, normalizedProfile, StringComparison.OrdinalIgnoreCase))
                            {
                                return sid;
                            }

                            if (!string.IsNullOrEmpty(trimmedUser))
                            {
                                string folderName = Path.GetFileName(expanded);
                                if (folderNameMatch == null &&
                                    string.Equals(folderName, trimmedUser, StringComparison.OrdinalIgnoreCase))
                                {
                                    folderNameMatch = sid;
                                }
                            }
                        }

                        if (translatedNameMatch == null && !string.IsNullOrEmpty(trimmedUser))
                        {
                            try
                            {
                                var ntAccount = new SecurityIdentifier(sid).Translate(typeof(NTAccount));
                                string accountValue = ntAccount.Value ?? string.Empty;
                                int slashIdx = accountValue.IndexOf('\\');
                                string leaf = slashIdx >= 0 ? accountValue.Substring(slashIdx + 1) : accountValue;

                                if (string.Equals(accountValue, trimmedUser, StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(leaf, trimmedUser, StringComparison.OrdinalIgnoreCase))
                                {
                                    translatedNameMatch = sid;
                                }
                            }
                            catch { }
                        }
                    }

                    if (folderNameMatch != null) return folderNameMatch;
                    if (translatedNameMatch != null) return translatedNameMatch;
                }
            }
            catch { }

            // 2. NTAccount fallback candidates (for accounts not yet in ProfileList)
            if (string.IsNullOrEmpty(trimmedUser))
                return null;

            var candidates = new List<string> { trimmedUser };
            bool hasDomainSlash = trimmedUser.Contains('\\');
            bool hasAtSign = trimmedUser.Contains('@');

            if (!hasDomainSlash && !hasAtSign)
            {
                candidates.Add($@"{Environment.MachineName}\{trimmedUser}");
                candidates.Add($@"AzureAD\{trimmedUser}");
                if (!string.IsNullOrWhiteSpace(Environment.UserDomainName) &&
                    !string.Equals(Environment.UserDomainName, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add($@"{Environment.UserDomainName}\{trimmedUser}");
                }
            }
            else if (hasAtSign && !hasDomainSlash)
            {
                candidates.Add($@"MicrosoftAccount\{trimmedUser}");
                candidates.Add($@"AzureAD\{trimmedUser}");
            }

            foreach (var candidate in candidates)
            {
                try
                {
                    var account = new NTAccount(candidate);
                    var sid = (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));
                    if (IsValidSid(sid.Value))
                        return sid.Value;
                }
                catch { }
            }

            return null;
        }

        private static bool IsValidSid(string? sid)
        {
            if (string.IsNullOrWhiteSpace(sid) || !sid.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
                return false;

            try
            {
                _ = new SecurityIdentifier(sid);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string NormalizePath(string path)
        {
            try
            {
                return Path.GetFullPath(path).TrimEnd('\\', '/');
            }
            catch
            {
                return path.TrimEnd('\\', '/');
            }
        }
    }
}

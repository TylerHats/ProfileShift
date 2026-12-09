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

            if (string.Equals(username, Environment.UserName, StringComparison.OrdinalIgnoreCase))
            {
                action(Registry.CurrentUser);
                return true;
            }

            string? sid = TryResolveUserSid(username);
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
            if (string.Equals(username, Environment.UserName, StringComparison.OrdinalIgnoreCase))
            {
                var res = ProcessRunner.Run("reg.exe", new[] { "export", $@"HKEY_CURRENT_USER\{relativeSubKey}", outputRegPath, "/y" }, TimeSpan.FromSeconds(15));
                return res.ExitCode == 0;
            }

            string? sid = TryResolveUserSid(username);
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

        private static string? TryResolveUserSid(string username)
        {
            try
            {
                var account = new NTAccount(username);
                var sid = (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));
                return sid.Value;
            }
            catch
            {
                return null;
            }
        }
    }
}

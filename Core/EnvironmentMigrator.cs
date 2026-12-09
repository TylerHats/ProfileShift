using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using ProfileShift.Models;

namespace ProfileShift.Core
{
    public static class EnvironmentMigrator
    {
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd, uint Msg, UIntPtr wParam, string lParam,
            uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

        private const uint WM_SETTINGCHANGE = 0x001A;
        private const uint SMTO_ABORTIFHUNG = 0x0002;

        public static (Dictionary<string, string> PlainMap, Dictionary<string, EnvVarEntry> TypedMap) ExtractUserEnvironmentVariables(
            string username,
            string userProfilePath,
            Action<string>? log = null)
        {
            var plainMap = new Dictionary<string, string>();
            var typedMap = new Dictionary<string, EnvVarEntry>();

            RegistryHiveHelper.WithUserHive(username, userProfilePath, hive =>
            {
                try
                {
                    using RegistryKey? key = hive.OpenSubKey("Environment");
                    if (key == null) return;

                    foreach (string valueName in key.GetValueNames())
                    {
                        // DoNotExpandEnvironmentNames keeps %USERPROFILE% / %LOCALAPPDATA% portable across username changes!
                        string? raw = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString();
                        if (string.IsNullOrEmpty(raw)) continue;

                        var kind = key.GetValueKind(valueName);
                        bool isExpandable = kind == RegistryValueKind.ExpandString;

                        plainMap[valueName] = raw;
                        typedMap[valueName] = new EnvVarEntry
                        {
                            Value = raw,
                            IsExpandable = isExpandable
                        };
                    }
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[Warning] Environment variable export warning for '{username}': {ex.Message}");
                }
            }, log);

            return (plainMap, typedMap);
        }

        public static void ApplyUserEnvironmentVariables(
            Dictionary<string, string>? plainVars,
            Dictionary<string, EnvVarEntry>? typedVars = null,
            Action<string>? log = null)
        {
            try
            {
                bool anyApplied = false;
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey("Environment"))
                {
                    if (typedVars != null && typedVars.Count > 0)
                    {
                        foreach (var kvp in typedVars)
                        {
                            key.SetValue(
                                kvp.Key,
                                kvp.Value.Value,
                                kvp.Value.IsExpandable ? RegistryValueKind.ExpandString : RegistryValueKind.String);
                            anyApplied = true;
                        }
                    }
                    else if (plainVars != null && plainVars.Count > 0)
                    {
                        foreach (var kvp in plainVars)
                        {
                            bool looksExpandable = kvp.Value.Contains('%');
                            key.SetValue(
                                kvp.Key,
                                kvp.Value,
                                looksExpandable ? RegistryValueKind.ExpandString : RegistryValueKind.String);
                            anyApplied = true;
                        }
                    }
                }

                if (anyApplied)
                {
                    SendMessageTimeout((IntPtr)0xffff, WM_SETTINGCHANGE, UIntPtr.Zero, "Environment", SMTO_ABORTIFHUNG, 2000, out _);
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] Failed to apply environment variables: {ex.Message}");
            }
        }
    }
}

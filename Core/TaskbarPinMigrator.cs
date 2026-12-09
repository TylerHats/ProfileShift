using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Tasks;
using ProfileShift.Models;

namespace ProfileShift.Core
{
    public class TaskbarPinRestoreResult
    {
        public int UnpinnedCount { get; set; }
        public int RestoredDirectCount { get; set; }
        public int PromptedCount { get; set; }
        public List<string> ManualPinNeededShortcuts { get; set; } = new List<string>();
    }

    public static class TaskbarPinMigrator
    {
        private const int PLMC_EXPLORER = 4;

        // CLSID_TaskbandPin: {90AA3A4E-1CBA-4233-B8BB-535773D48449}
        private static readonly Guid CLSID_TaskbandPin = new Guid("90AA3A4E-1CBA-4233-B8BB-535773D48449");
        // IID_IPinnedList3: {0DD79AE2-D156-45D4-9EEB-3B549769E940}
        private static readonly Guid IID_IPinnedList3 = new Guid("0DD79AE2-D156-45D4-9EEB-3B549769E940");

        [ComImport]
        [Guid("D0191542-7954-4908-BC06-B2360BBE45BA")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IEnumFullIDList
        {
            [PreserveSig]
            int Next(uint celt, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] rgelt, out uint pceltFetched);
            [PreserveSig]
            int Skip(uint celt);
            [PreserveSig]
            int Reset();
            [PreserveSig]
            int Clone(out IEnumFullIDList ppenum);
        }

        [ComImport]
        [Guid("0DD79AE2-D156-45D4-9EEB-3B549769E940")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPinnedList3
        {
            [PreserveSig] int EnumObjects(out IEnumFullIDList ppenum);
            [PreserveSig] int GetPinnableInfo(IntPtr pdo, uint pinFlags, out IntPtr ppsz, out IntPtr ppsz2, out ushort pus);
            [PreserveSig] int IsPinnable(IntPtr pdo, uint pinFlags);
            [PreserveSig] int Resolve(IntPtr hwnd, uint flags, IntPtr pidl, out IntPtr pidlResolved);
            [PreserveSig] int LegacyModify(IntPtr pidlUnpin, IntPtr pidlPin);
            [PreserveSig] int GetChangeCount(out uint uCount);
            [PreserveSig] int IsPinned(IntPtr pidl);
            [PreserveSig] int GetPinnedItem(IntPtr pidl, out IntPtr pidlOut);
            [PreserveSig] int GetAppIDForPinnedItem(IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] out string ppszAppID);
            [PreserveSig] int ItemChangeNotify(IntPtr pidlOld, IntPtr pidlNew);
            [PreserveSig] int UpdateForRemovedItemsAsNecessary();
            [PreserveSig] int PinShellLink(uint flags, IntPtr pShellLink);
            [PreserveSig] int GetPinnedItemForAppID([MarshalAs(UnmanagedType.LPWStr)] string pszAppID, out IntPtr pidlOut);
            [PreserveSig] int Modify(IntPtr pidlUnpin, IntPtr pidlPin, int caller);
        }

        [ComImport]
        [Guid("000214F9-0000-0000-C000-000000000046")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            void GetHotkey(out short pwHotkey);
            void SetHotkey(short wHotkey);
            void GetShowCmd(out int piShowCmd);
            void SetShowCmd(int iShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
            void Resolve(IntPtr hwnd, uint fFlags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }

        [ComImport]
        [Guid("0000010b-0000-0000-C000-000000000046")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPersistFile
        {
            void GetClassID(out Guid pClassID);
            [PreserveSig] int IsDirty();
            void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
            void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
            void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
            void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
        }

        [ComImport]
        [Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLink { }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr ILCreateFromPathW(string pszPath);

        [DllImport("shell32.dll")]
        private static extern void ILFree(IntPtr pidl);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SHGetPathFromIDListW(IntPtr pidl, StringBuilder pszPath);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHGetNameFromIDList(IntPtr pidl, uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);

        private static IPinnedList3? CreatePinnedList()
        {
            try
            {
                Type? t = Type.GetTypeFromCLSID(CLSID_TaskbandPin);
                if (t == null) return null;
                return Activator.CreateInstance(t) as IPinnedList3;
            }
            catch
            {
                return null;
            }
        }

        public static List<TaskbarPinInfo> BackupTaskbarPins(string username, string userProfilePath, string backupDir, Action<string>? log = null)
        {
            var pins = new List<TaskbarPinInfo>();
            string userPinBackupDir = PathSafety.EnsureChildPath(Path.Combine(backupDir, "TaskbarPins"), PathSafety.SanitizeFileName(username));
            Directory.CreateDirectory(userPinBackupDir);

            string taskbarFolder = Path.Combine(userProfilePath, @"AppData\Roaming\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");

            // Copy all .lnk shortcuts so Win32 targets & icons remain available
            if (Directory.Exists(taskbarFolder))
            {
                foreach (var lnk in Directory.GetFiles(taskbarFolder, "*.lnk"))
                {
                    try
                    {
                        File.Copy(lnk, Path.Combine(userPinBackupDir, Path.GetFileName(lnk)), true);
                    }
                    catch { }
                }
            }

            // If extracting for the active interactive user, enumerate exact left-to-right order via IPinnedList3
            if (string.Equals(username, Environment.UserName, StringComparison.OrdinalIgnoreCase))
            {
                var pinnedList = CreatePinnedList();
                if (pinnedList != null)
                {
                    try
                    {
                        if (pinnedList.EnumObjects(out var enumList) == 0 && enumList != null)
                        {
                            try
                            {
                                var pidls = new IntPtr[1];
                                int order = 0;
                                while (enumList.Next(1, pidls, out uint fetched) == 0 && fetched == 1)
                                {
                                    IntPtr pidl = pidls[0];
                                    if (pidl == IntPtr.Zero) continue;
                                    try
                                    {
                                        var pin = InspectPinnedPidl(pinnedList, pidl, order++, userPinBackupDir);
                                        if (pin != null)
                                        {
                                            pins.Add(pin);
                                        }
                                    }
                                    finally
                                    {
                                        ILFree(pidl);
                                    }
                                }
                            }
                            finally
                            {
                                Marshal.ReleaseComObject(enumList);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"[Warning] Taskbar COM enumeration fallback: {ex.Message}");
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(pinnedList);
                    }
                }
            }

            // Fallback: enumerate .lnk files directly from User Pinned\TaskBar (offline profiles)
            if (pins.Count == 0 && Directory.Exists(taskbarFolder))
            {
                int order = 0;
                foreach (var lnk in Directory.GetFiles(taskbarFolder, "*.lnk").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var (target, args) = ReadShortcutInfo(lnk);
                    pins.Add(new TaskbarPinInfo
                    {
                        Order = order++,
                        DisplayName = Path.GetFileNameWithoutExtension(lnk),
                        ShortcutFileName = Path.GetFileName(lnk),
                        TargetPath = target,
                        Arguments = args,
                        IsPackagedApp = false
                    });
                }
            }

            if (pins.Count > 0)
                log?.Invoke($"Taskbar Pins: Captured {pins.Count} pinned shortcut(s) for '{username}' in display order.");

            return pins;
        }

        private static TaskbarPinInfo? InspectPinnedPidl(IPinnedList3 pinnedList, IntPtr pidl, int order, string userPinBackupDir)
        {
            var sbPath = new StringBuilder(1024);
            string filePath = SHGetPathFromIDListW(pidl, sbPath) ? sbPath.ToString() : string.Empty;

            string appId = string.Empty;
            try
            {
                pinnedList.GetAppIDForPinnedItem(pidl, out appId);
            }
            catch { }

            string displayName = string.Empty;
            try
            {
                if (SHGetNameFromIDList(pidl, 0 /* SIGDN_NORMALDISPLAY */, out var name) == 0 && !string.IsNullOrEmpty(name))
                    displayName = name;
            }
            catch { }

            string shortcutName = string.Empty;
            string targetPath = string.Empty;
            string args = string.Empty;
            bool isPackaged = string.IsNullOrEmpty(filePath) && !string.IsNullOrEmpty(appId);

            if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
            {
                shortcutName = Path.GetFileName(filePath);
                if (string.IsNullOrEmpty(displayName))
                    displayName = Path.GetFileNameWithoutExtension(filePath);

                try
                {
                    File.Copy(filePath, Path.Combine(userPinBackupDir, shortcutName), true);
                }
                catch { }

                if (filePath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    (targetPath, args) = ReadShortcutInfo(filePath);
                }
                else
                {
                    targetPath = filePath;
                }
            }
            else if (!string.IsNullOrEmpty(appId) && string.IsNullOrEmpty(displayName))
            {
                displayName = appId;
            }

            if (string.IsNullOrEmpty(displayName) && string.IsNullOrEmpty(appId) && string.IsNullOrEmpty(shortcutName))
                return null;

            return new TaskbarPinInfo
            {
                Order = order,
                DisplayName = displayName,
                ShortcutFileName = shortcutName,
                TargetPath = targetPath,
                Arguments = args,
                AppUserModelId = appId ?? string.Empty,
                IsPackagedApp = isPackaged
            };
        }

        public static async Task<TaskbarPinRestoreResult> RestoreTaskbarPinsAsync(
            List<TaskbarPinInfo> desiredPins,
            string sourceUsername,
            string targetUserProfilePath,
            string stagingOrBackupDir,
            Action<string>? log = null,
            Action? activateForegroundWindow = null,
            Func<Func<Task<bool>>, Task<bool>>? runOnUiThreadAsync = null)
        {
            var result = new TaskbarPinRestoreResult();
            if (desiredPins == null || desiredPins.Count == 0)
                return result;

            var orderedPins = desiredPins.OrderBy(p => p.Order).ToList();
            List<Windows.ApplicationModel.Core.AppListEntry>? cachedAppEntries = null;

            string srcPinDir = PathSafety.EnsureChildPath(Path.Combine(stagingOrBackupDir, "TaskbarPins"), PathSafety.SanitizeFileName(sourceUsername));
            string targetTaskbarFolder = Path.Combine(targetUserProfilePath, @"AppData\Roaming\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
            Directory.CreateDirectory(targetTaskbarFolder);

            string sourceUserPrefix = $@"\Users\{sourceUsername}\";
            string targetUsername = Path.GetFileName(targetUserProfilePath.TrimEnd('\\', '/'));

            // Copy & remap .lnk files first
            if (Directory.Exists(srcPinDir))
            {
                foreach (var srcLnk in Directory.GetFiles(srcPinDir, "*.lnk"))
                {
                    string dstLnk = Path.Combine(targetTaskbarFolder, Path.GetFileName(srcLnk));
                    try
                    {
                        File.Copy(srcLnk, dstLnk, true);
                        if (!string.Equals(sourceUsername, targetUsername, StringComparison.OrdinalIgnoreCase))
                        {
                            RemapShortcutUserPath(dstLnk, sourceUserPrefix, $@"\Users\{targetUsername}\");
                        }
                    }
                    catch { }
                }
            }

            // 1) Unpin default/unwanted taskbar icons that were NOT in the user's backup
            var pinnedList = CreatePinnedList();
            if (pinnedList != null)
            {
                try
                {
                    UnpinUnwantedItems(pinnedList, orderedPins, result, log);

                    // 2) Try restoring pins in exact saved order via IPinnedList3 -> WinRT TaskbarManager native toast prompt -> Shell verb
                    foreach (var pin in orderedPins)
                    {
                        string lnkPath = !string.IsNullOrEmpty(pin.ShortcutFileName)
                            ? Path.Combine(targetTaskbarFolder, pin.ShortcutFileName)
                            : string.Empty;

                        IntPtr pidl = !string.IsNullOrEmpty(lnkPath) && File.Exists(lnkPath)
                            ? ILCreateFromPathW(lnkPath)
                            : IntPtr.Zero;

                        try
                        {
                            // Check if already pinned (either via shortcut PIDL or AppUserModelId)
                            if (IsPinPresent(pinnedList, pidl, pin.AppUserModelId))
                            {
                                continue;
                            }

                            // Attempt direct COM pin first (succeeds on Windows 10 and Win11 <= 23H2)
                            if (pidl != IntPtr.Zero)
                            {
                                pinnedList.Modify(IntPtr.Zero, pidl, PLMC_EXPLORER);
                                if (IsPinPresent(pinnedList, pidl, pin.AppUserModelId))
                                {
                                    result.RestoredDirectCount++;
                                    log?.Invoke($"  Taskbar pinned directly: {pin.DisplayName}");
                                    continue;
                                }
                            }

                            // Windows 11 24H2+ native consent flow: use WinRT TaskbarManager.RequestPinAppListEntryAsync on UI thread
                            // so Windows displays its native "Do you want to pin [App] to the taskbar? (Yes / No)" prompt in order!
                            cachedAppEntries ??= await LoadInstalledAppEntriesAsync().ConfigureAwait(false);
                            activateForegroundWindow?.Invoke();
                            bool promptedPinned = await TryRequestWinRtPinAsync(pin, cachedAppEntries, runOnUiThreadAsync, log).ConfigureAwait(false);
                            if (promptedPinned)
                            {
                                result.PromptedCount++;
                                log?.Invoke($"  Taskbar pinned via Windows prompt (in order #{pin.Order + 1}): {pin.DisplayName}");
                                await Task.Delay(350).ConfigureAwait(false);
                                continue;
                            }

                            // Fallback: try Shell verb for classic Win32 .lnk shortcuts + verify
                            if (!string.IsNullOrEmpty(lnkPath) && File.Exists(lnkPath))
                            {
                                TryShellPinVerb(lnkPath);
                                await Task.Delay(250).ConfigureAwait(false);
                                if (IsPinPresent(pinnedList, pidl, pin.AppUserModelId))
                                {
                                    result.RestoredDirectCount++;
                                    log?.Invoke($"  Taskbar pinned via Shell verb: {pin.DisplayName}");
                                    continue;
                                }
                            }

                            result.ManualPinNeededShortcuts.Add(!string.IsNullOrEmpty(lnkPath) ? lnkPath : pin.DisplayName);
                            log?.Invoke($"[Warning]   Win11 blocked silent pin for '{pin.DisplayName}' — added to Desktop Summary checklist.");
                        }
                        finally
                        {
                            if (pidl != IntPtr.Zero) ILFree(pidl);
                        }
                    }
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[Warning] Taskbar pin restore error: {ex.Message}");
                }
                finally
                {
                    Marshal.ReleaseComObject(pinnedList);
                }
            }
            else
            {
                foreach (var pin in orderedPins)
                {
                    string lnkPath = !string.IsNullOrEmpty(pin.ShortcutFileName)
                        ? Path.Combine(targetTaskbarFolder, pin.ShortcutFileName)
                        : pin.DisplayName;
                    result.ManualPinNeededShortcuts.Add(lnkPath);
                }
            }

            return result;
        }

        private static void UnpinUnwantedItems(
            IPinnedList3 pinnedList,
            List<TaskbarPinInfo> desiredPins,
            TaskbarPinRestoreResult result,
            Action<string>? log)
        {
            var toUnpin = new List<(IntPtr Pidl, string Label)>();
            if (pinnedList.EnumObjects(out var enumList) != 0 || enumList == null)
                return;

            try
            {
                var buf = new IntPtr[1];
                while (enumList.Next(1, buf, out uint fetched) == 0 && fetched == 1)
                {
                    IntPtr pidl = buf[0];
                    if (pidl == IntPtr.Zero) continue;

                    var sb = new StringBuilder(1024);
                    string path = SHGetPathFromIDListW(pidl, sb) ? sb.ToString() : string.Empty;
                    string fileName = !string.IsNullOrEmpty(path) ? Path.GetFileName(path) : string.Empty;
                    string appId = string.Empty;
                    try { pinnedList.GetAppIDForPinnedItem(pidl, out appId); } catch { }

                    bool wanted = desiredPins.Any(d =>
                        (!string.IsNullOrEmpty(appId) && string.Equals(d.AppUserModelId, appId, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(fileName) && string.Equals(d.ShortcutFileName, fileName, StringComparison.OrdinalIgnoreCase)));

                    if (!wanted)
                    {
                        toUnpin.Add((pidl, string.IsNullOrEmpty(fileName) ? (appId ?? "Item") : fileName));
                    }
                    else
                    {
                        ILFree(pidl);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(enumList);
            }

            foreach (var (pidl, label) in toUnpin)
            {
                try
                {
                    int hr = pinnedList.Modify(pidl, IntPtr.Zero, PLMC_EXPLORER);
                    if (hr == 0)
                    {
                        result.UnpinnedCount++;
                        log?.Invoke($"  Unpinned non-migrated taskbar item: {label}");
                    }
                }
                catch { }
                finally
                {
                    ILFree(pidl);
                }
            }
        }

        private static bool IsPinPresent(IPinnedList3 pinnedList, IntPtr pidl, string appId)
        {
            try
            {
                if (pidl != IntPtr.Zero && pinnedList.IsPinned(pidl) == 0)
                    return true;
            }
            catch { }

            if (!string.IsNullOrEmpty(appId))
            {
                try
                {
                    if (pinnedList.GetPinnedItemForAppID(appId, out IntPtr foundPidl) == 0 && foundPidl != IntPtr.Zero)
                    {
                        ILFree(foundPidl);
                        return true;
                    }
                }
                catch { }
            }

            return false;
        }

        [SupportedOSPlatform("windows10.0.17763.0")]
        private static async Task<List<Windows.ApplicationModel.Core.AppListEntry>> LoadInstalledAppEntriesAsync()
        {
            var list = new List<Windows.ApplicationModel.Core.AppListEntry>();
            try
            {
                if (!Windows.Foundation.Metadata.ApiInformation.IsTypePresent("Windows.UI.Shell.TaskbarManager"))
                    return list;

                var pm = new Windows.Management.Deployment.PackageManager();
                foreach (var pkg in pm.FindPackagesForUser(string.Empty))
                {
                    try
                    {
                        var entries = await pkg.GetAppListEntriesAsync().AsTask().ConfigureAwait(false);
                        list.AddRange(entries);
                    }
                    catch { }
                }
            }
            catch { }
            return list;
        }

        [SupportedOSPlatform("windows10.0.17763.0")]
        private static async Task<bool> TryRequestWinRtPinAsync(
            TaskbarPinInfo pin,
            List<Windows.ApplicationModel.Core.AppListEntry> appEntries,
            Func<Func<Task<bool>>, Task<bool>>? runOnUiThreadAsync,
            Action<string>? log)
        {
            try
            {
                if (!Windows.Foundation.Metadata.ApiInformation.IsTypePresent("Windows.UI.Shell.TaskbarManager"))
                    return false;

                var matchingEntry = appEntries.FirstOrDefault(entry =>
                    (!string.IsNullOrEmpty(pin.AppUserModelId) &&
                     string.Equals(entry.AppUserModelId, pin.AppUserModelId, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(pin.DisplayName) &&
                     string.Equals(entry.DisplayInfo.DisplayName, pin.DisplayName, StringComparison.OrdinalIgnoreCase)));

                if (matchingEntry == null)
                    return false;

                async Task<bool> InvokePinAsync()
                {
                    var taskbarManager = Windows.UI.Shell.TaskbarManager.GetDefault();
                    if (!taskbarManager.IsPinningAllowed)
                        return false;

                    bool already = await taskbarManager.IsAppListEntryPinnedAsync(matchingEntry).AsTask();
                    if (already) return true;

                    // RequestPinAppListEntryAsync displays Windows 11's native Yes/No prompt on the UI thread
                    return await taskbarManager.RequestPinAppListEntryAsync(matchingEntry).AsTask();
                }

                return runOnUiThreadAsync != null
                    ? await runOnUiThreadAsync(InvokePinAsync).ConfigureAwait(false)
                    : await InvokePinAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] WinRT TaskbarManager prompt unavailable for '{pin.DisplayName}': {ex.Message}");
                return false;
            }
        }

        private static void TryShellPinVerb(string lnkPath)
        {
            try
            {
                Type? shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null) return;
                dynamic? shell = Activator.CreateInstance(shellType);
                if (shell == null) return;

                string? dir = Path.GetDirectoryName(lnkPath);
                string file = Path.GetFileName(lnkPath);
                if (string.IsNullOrEmpty(dir)) return;

                dynamic? folder = shell.NameSpace(dir);
                dynamic? item = folder?.ParseName(file);
                item?.InvokeVerb("taskbarpin");
            }
            catch { }
        }

        private static (string Target, string Args) ReadShortcutInfo(string lnkPath)
        {
            try
            {
                var link = (IShellLinkW)new ShellLink();
                ((IPersistFile)link).Load(lnkPath, 0);
                var target = new StringBuilder(1024);
                var args = new StringBuilder(1024);
                link.GetPath(target, target.Capacity, IntPtr.Zero, 0);
                link.GetArguments(args, args.Capacity);
                Marshal.ReleaseComObject(link);
                return (target.ToString(), args.ToString());
            }
            catch
            {
                return (string.Empty, string.Empty);
            }
        }

        private static void RemapShortcutUserPath(string lnkPath, string oldUserSegment, string newUserSegment)
        {
            try
            {
                var link = (IShellLinkW)new ShellLink();
                var persist = (IPersistFile)link;
                persist.Load(lnkPath, 2 /* STGM_READWRITE */);

                var target = new StringBuilder(1024);
                var workDir = new StringBuilder(1024);
                var iconPath = new StringBuilder(1024);
                link.GetPath(target, target.Capacity, IntPtr.Zero, 0);
                link.GetWorkingDirectory(workDir, workDir.Capacity);
                link.GetIconLocation(iconPath, iconPath.Capacity, out int iconIdx);

                bool modified = false;
                string t = target.ToString();
                if (t.Contains(oldUserSegment, StringComparison.OrdinalIgnoreCase))
                {
                    link.SetPath(t.Replace(oldUserSegment, newUserSegment, StringComparison.OrdinalIgnoreCase));
                    modified = true;
                }

                string w = workDir.ToString();
                if (w.Contains(oldUserSegment, StringComparison.OrdinalIgnoreCase))
                {
                    link.SetWorkingDirectory(w.Replace(oldUserSegment, newUserSegment, StringComparison.OrdinalIgnoreCase));
                    modified = true;
                }

                string ic = iconPath.ToString();
                if (ic.Contains(oldUserSegment, StringComparison.OrdinalIgnoreCase))
                {
                    link.SetIconLocation(ic.Replace(oldUserSegment, newUserSegment, StringComparison.OrdinalIgnoreCase), iconIdx);
                    modified = true;
                }

                if (modified) persist.Save(lnkPath, true);
                Marshal.ReleaseComObject(link);
            }
            catch { }
        }
    }
}

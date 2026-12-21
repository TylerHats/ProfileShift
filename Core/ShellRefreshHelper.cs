using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace ProfileShift.Core
{
    public static class ShellRefreshHelper
    {
        [DllImport("shell32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool SystemParametersInfo(int uAction, int uParam, string lpvParam, int fuWinIni);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd, uint Msg, IntPtr wParam, string lParam,
            uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam,
            uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowW(string lpClassName, string? lpWindowName);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        private const int SHCNE_ASSOCCHANGED = 0x08000000;
        private const uint SHCNF_FLUSH = 0x1000;

        private const int SPI_SETDESKWALLPAPER = 0x0014;
        private const int SPIF_UPDATEINIFILE = 0x01;
        private const int SPIF_SENDCHANGE = 0x02;

        private static readonly IntPtr HWND_BROADCAST = new IntPtr(0xffff);
        private const uint WM_NULL = 0x0000;
        private const uint WM_SETTINGCHANGE = 0x001A;
        private const uint SMTO_ABORTIFHUNG = 0x0002;

        public static void RefreshShell(string? wallpaperPath = null)
        {
            try
            {
                if (string.IsNullOrEmpty(wallpaperPath))
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
                    wallpaperPath = key?.GetValue("Wallpaper")?.ToString();
                }

                if (!string.IsNullOrEmpty(wallpaperPath) && System.IO.File.Exists(wallpaperPath))
                {
                    SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, wallpaperPath, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
                }

                SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_FLUSH, IntPtr.Zero, IntPtr.Zero);
                SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero, "Environment", SMTO_ABORTIFHUNG, 2000, out _);
                SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero, "Policy", SMTO_ABORTIFHUNG, 2000, out _);
                SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero, "Personalize", SMTO_ABORTIFHUNG, 2000, out _);

                if (Environment.UserInteractive)
                {
                    RestartCurrentSessionExplorer();
                }
            }
            catch { }
        }

        private static void RestartCurrentSessionExplorer()
        {
            try
            {
                int currentSessionId = Process.GetCurrentProcess().SessionId;
                if (currentSessionId == 0)
                    return; // Never restart explorer from Session 0

                var processes = Process.GetProcessesByName("explorer");
                foreach (var p in processes)
                {
                    try
                    {
                        if (p.SessionId == currentSessionId)
                        {
                            p.Kill();
                            p.WaitForExit(3000);
                        }
                    }
                    catch { }
                    finally
                    {
                        p.Dispose();
                    }
                }

                Thread.Sleep(600);

                var remaining = Process.GetProcessesByName("explorer");
                bool activeInSession = false;
                foreach (var r in remaining)
                {
                    if (r.SessionId == currentSessionId)
                        activeInSession = true;
                    r.Dispose();
                }

                if (!activeInSession)
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        UseShellExecute = true
                    });
                }

                // Wait until the new Explorer taskbar (Shell_TrayWnd) is created & responsive
                var deadline = DateTime.UtcNow.AddSeconds(10);
                bool trayReady = false;
                while (DateTime.UtcNow < deadline)
                {
                    IntPtr trayHwnd = FindWindowW("Shell_TrayWnd", null);
                    if (trayHwnd != IntPtr.Zero &&
                        GetWindowThreadProcessId(trayHwnd, out uint trayPid) != 0 &&
                        IsProcessInSession(trayPid, currentSessionId) &&
                        SendMessageTimeout(trayHwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 1000, out _) != IntPtr.Zero)
                    {
                        trayReady = true;
                        break;
                    }
                    Thread.Sleep(200);
                }

                if (trayReady)
                {
                    Thread.Sleep(500);
                }
            }
            catch { }
        }
        private static bool IsProcessInSession(uint pid, int sessionId)
        {
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                return !proc.HasExited && proc.SessionId == sessionId;
            }
            catch
            {
                return false;
            }
        }
    }
}

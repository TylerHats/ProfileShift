using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ProfileShift.Core
{
    public static class DriverMigrator
    {
        public static async Task<bool> ExportThirdPartyDriversAsync(
            string backupDir,
            Action<string>? log = null,
            CancellationToken cancellationToken = default)
        {
            string driversDir = Path.Combine(backupDir, "ExportedDrivers");
            Directory.CreateDirectory(driversDir);

            log?.Invoke("Exporting third-party hardware drivers (pnputil)...");
            var res = await ProcessRunner.RunAsync(
                "pnputil.exe",
                new[] { "/export-driver", "*", driversDir },
                timeout: TimeSpan.FromMinutes(10),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            int infCount = 0;
            try
            {
                infCount = Directory.GetFiles(driversDir, "*.inf", SearchOption.AllDirectories).Length;
            }
            catch { }

            if (res.ExitCode == 0 || infCount > 0)
            {
                log?.Invoke($"Drivers: Exported {infCount} third-party driver package(s).");
                return true;
            }

            log?.Invoke($"[Warning] Drivers: pnputil export exited with code {res.ExitCode}.");
            return false;
        }

        public static async Task<bool> RestoreThirdPartyDriversAsync(
            string stagingOrBackupDir,
            Action<string>? log = null,
            CancellationToken cancellationToken = default)
        {
            string driversDir = Path.Combine(stagingOrBackupDir, "ExportedDrivers");
            if (!Directory.Exists(driversDir))
                return false;

            string[] infs = Directory.GetFiles(driversDir, "*.inf", SearchOption.AllDirectories);
            if (infs.Length == 0)
                return false;

            log?.Invoke($"Installing {infs.Length} third-party driver package(s) (pnputil)...");
            string pattern = Path.Combine(driversDir, "*.inf");

            var res = await ProcessRunner.RunAsync(
                "pnputil.exe",
                new[] { "/add-driver", pattern, "/subdirs", "/install" },
                timeout: TimeSpan.FromMinutes(10),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            log?.Invoke(res.ExitCode == 0
                ? "Drivers: Hardware driver installation completed."
                : $"[Warning] Drivers: pnputil install finished with exit code {res.ExitCode} (some drivers may already be present or require reboot).");

            return res.ExitCode == 0;
        }
    }
}

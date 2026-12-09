using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management;
using System.Threading;
using System.Threading.Tasks;

namespace ProfileShift.Core
{
    public class DestinationMediaInfo
    {
        public string Message { get; set; } = string.Empty;
        public bool IsWarning { get; set; }
    }

    public static class FolderScanner
    {
        public static readonly string[] SystemRootExclusions = new[]
        {
            "Windows", "Program Files", "Program Files (x86)", "ProgramData",
            "PerfLogs", "$Recycle.Bin", "System Volume Information", "Users",
            "pagefile.sys", "hiberfil.sys", "swapfile.sys", "System_ProfileShift_Staging",
            "Recovery", "$Windows.~BT", "$Windows.~WS", "$WinREAgent"
        };

        public static readonly string[] StandardUserFolders = new[]
        {
            "Desktop", "Documents", "Downloads", "Music", "Pictures", "Videos",
            "Favorites", "Contacts", "Links", "Searches", "Saved Games"
        };

        private static readonly System.IO.EnumerationOptions FastDirOptions = new System.IO.EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };

        private static readonly System.IO.EnumerationOptions FastFileOptions = new System.IO.EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        public static List<string> GetRootDriveFolders(string? destinationFolder = null)
        {
            var result = new List<string>();
            string rootPath = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            if (!Directory.Exists(rootPath)) return result;

            try
            {
                foreach (var dir in Directory.EnumerateDirectories(rootPath, "*", FastDirOptions))
                {
                    string name = Path.GetFileName(dir);
                    if (SystemRootExclusions.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                        ExclusionFilter.MatchesPattern(name, "ProfileShift_Backup*") ||
                        ExclusionFilter.MatchesPattern(name, "System_ProfileShift_Staging*"))
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(destinationFolder) &&
                        ExclusionFilter.IsSameOrSubdirectory(dir, destinationFolder))
                    {
                        continue;
                    }

                    result.Add(dir);
                }
            }
            catch { }

            return result;
        }

        public static List<string> GetUserSelectableFolders(string userProfilePath)
        {
            var folders = new List<string>();
            if (!Directory.Exists(userProfilePath)) return folders;

            foreach (var folderName in StandardUserFolders)
            {
                string fullPath = Path.Combine(userProfilePath, folderName);
                if (Directory.Exists(fullPath))
                {
                    folders.Add(fullPath);
                }
            }

            string autoDest = Path.Combine(userProfilePath, @"AppData\Roaming\Microsoft\Windows\Recent\AutomaticDestinations");
            if (Directory.Exists(autoDest)) folders.Add(autoDest);

            return folders;
        }

        public static long CalculateTotalSize(
            List<string> folderPaths,
            IEnumerable<string>? excludedDirs = null,
            IEnumerable<string>? customExcludedExtensions = null)
        {
            return CalculateTotalStatsAsync(folderPaths, excludedDirs, customExcludedExtensions, CancellationToken.None)
                .GetAwaiter().GetResult().TotalBytes;
        }

        public static Task<(long TotalBytes, long FileCount)> CalculateTotalStatsAsync(
            List<string> folderPaths,
            IEnumerable<string>? excludedDirs = null,
            CancellationToken cancellationToken = default)
        {
            return CalculateTotalStatsAsync(folderPaths, excludedDirs, null, cancellationToken);
        }

        public static Task<(long TotalBytes, long FileCount)> CalculateTotalStatsAsync(
            List<string> folderPaths,
            IEnumerable<string>? excludedDirs,
            IEnumerable<string>? customExcludedExtensions,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(() =>
            {
                long totalBytes = 0;
                long fileCount = 0;
                var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var path in folderPaths)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (File.Exists(path))
                    {
                        if (!ExclusionFilter.ShouldExcludeFile(path, customExcludedExtensions) && seenPaths.Add(path))
                        {
                            totalBytes += new FileInfo(path).Length;
                            fileCount++;
                        }
                    }
                    else if (Directory.Exists(path))
                    {
                        if (!ExclusionFilter.ShouldExcludeDirectory(path, excludedDirs) && seenPaths.Add(path))
                        {
                            var (bytes, count) = GetDirectoryStats(path, excludedDirs, customExcludedExtensions, cancellationToken);
                            totalBytes += bytes;
                            fileCount += count;
                        }
                    }
                }

                return (totalBytes, fileCount);
            }, cancellationToken);
        }

        private static (long Bytes, long Count) GetDirectoryStats(
            string directoryPath,
            IEnumerable<string>? excludedDirs,
            IEnumerable<string>? customExcludedExtensions,
            CancellationToken cancellationToken)
        {
            long size = 0;
            long count = 0;
            var dirQueue = new Queue<string>();
            dirQueue.Enqueue(directoryPath);

            while (dirQueue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string currentDir = dirQueue.Dequeue();

                try
                {
                    foreach (var subDir in Directory.EnumerateDirectories(currentDir, "*", FastDirOptions))
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        // Unified wildcard exclusion (OneDrive*, SharePoint*, Dropbox*, Google Drive*, custom exclusions)
                        if (!ExclusionFilter.ShouldExcludeDirectory(subDir, excludedDirs))
                        {
                            dirQueue.Enqueue(subDir);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }

                try
                {
                    var currentDirInfo = new DirectoryInfo(currentDir);
                    foreach (var fi in currentDirInfo.EnumerateFiles("*", FastFileOptions))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!ExclusionFilter.ShouldExcludeFile(fi.FullName, customExcludedExtensions))
                        {
                            size += fi.Length;
                            count++;
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            return (size, count);
        }

        public static DestinationMediaInfo DetectMediaInfo(string destinationPath)
        {
            if (string.IsNullOrWhiteSpace(destinationPath))
                return new DestinationMediaInfo();

            if (destinationPath.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return new DestinationMediaInfo
                {
                    Message = "Media: Network Share (UNC) — transfer speed depends on LAN/SMB throughput",
                    IsWarning = false
                };
            }

            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(destinationPath)) ?? string.Empty;
                if (string.IsNullOrEmpty(root))
                    return new DestinationMediaInfo();

                var drive = new DriveInfo(root);
                double freeGb = Math.Round(drive.AvailableFreeSpace / 1073741824.0, 1);

                if (drive.DriveType == DriveType.Network)
                {
                    return new DestinationMediaInfo
                    {
                        Message = $"Media: Mapped Network Drive ({root.TrimEnd('\\')}) — {freeGb} GB free",
                        IsWarning = false
                    };
                }

                if (drive.DriveType == DriveType.Removable)
                {
                    return new DestinationMediaInfo
                    {
                        Message = $"Media: Removable USB ({root.TrimEnd('\\')}) — Verify USB 3.0+ ({freeGb} GB free)",
                        IsWarning = true
                    };
                }

                string letter = root.TrimEnd('\\', ':');
                if (IsUsbBusDrive(letter))
                {
                    return new DestinationMediaInfo
                    {
                        Message = $"Media: External USB Drive ({letter}:) — Verify USB 3.0+ ({freeGb} GB free)",
                        IsWarning = true
                    };
                }

                return new DestinationMediaInfo
                {
                    Message = $"Media: Local Fixed Drive ({letter}:) — {freeGb} GB free",
                    IsWarning = false
                };
            }
            catch
            {
                return new DestinationMediaInfo();
            }
        }

        private static bool IsUsbBusDrive(string driveLetter)
        {
            try
            {
                string query = $"ASSOCIATORS OF {{Win32_LogicalDisk.DeviceID='{driveLetter}:'}} WHERE AssocClass=Win32_LogicalDiskToPartition";
                using var partSearcher = new ManagementObjectSearcher(query);
                using var partResults = partSearcher.Get();
                foreach (ManagementObject part in partResults)
                {
                    using (part)
                    {
                        string partId = part["DeviceID"]?.ToString() ?? "";
                        if (string.IsNullOrEmpty(partId)) continue;

                        string diskQuery = $"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{partId}'}} WHERE AssocClass=Win32_DiskDriveToDiskPartition";
                        using var diskSearcher = new ManagementObjectSearcher(diskQuery);
                        using var diskResults = diskSearcher.Get();
                        foreach (ManagementObject disk in diskResults)
                        {
                            using (disk)
                            {
                                string iface = disk["InterfaceType"]?.ToString() ?? "";
                                if (iface.Equals("USB", StringComparison.OrdinalIgnoreCase))
                                    return true;
                            }
                        }
                    }
                }
            }
            catch { }

            return false;
        }
    }
}

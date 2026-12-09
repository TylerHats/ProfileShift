using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ProfileShift.Core
{
    public static class CompressionManager
    {
        public static Task CompressDirectoryAsync(
            string sourceDir,
            string destinationZipFile,
            CancellationToken cancellationToken,
            IProgress<int>? progress = null,
            Action<string>? log = null)
        {
            return Task.Run(() =>
            {
                if (File.Exists(destinationZipFile))
                    File.Delete(destinationZipFile);

                var files = Directory.EnumerateFiles(sourceDir, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                }).ToList();

                int total = files.Count;
                int processed = 0;

                using var fs = new FileStream(destinationZipFile, FileMode.Create, FileAccess.Write, FileShare.None, 131072);
                using var archive = new ZipArchive(fs, ZipArchiveMode.Create);

                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    string relPath = Path.GetRelativePath(sourceDir, file).Replace('\\', '/');
                    try
                    {
                        archive.CreateEntryFromFile(file, relPath, CompressionLevel.Optimal);
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"[Warning] Zip skipped locked/inaccessible file '{relPath}': {ex.Message}");
                    }

                    processed++;
                    if (total > 0 && (processed % 25 == 0 || processed == total))
                    {
                        progress?.Report((int)((double)processed / total * 100));
                    }
                }
            }, cancellationToken);
        }

        public static Task ExtractZipArchiveAsync(
            string zipFilePath,
            string extractDir,
            CancellationToken cancellationToken,
            IProgress<int>? progress = null)
        {
            return Task.Run(() =>
            {
                Directory.CreateDirectory(extractDir);

                using var archive = ZipFile.OpenRead(zipFilePath);
                int total = archive.Entries.Count;
                int processed = 0;

                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // Zip-Slip path traversal protection
                    string destinationPath = PathSafety.EnsureChildPath(extractDir, entry.FullName);

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(destinationPath);
                    }
                    else
                    {
                        string? parent = Path.GetDirectoryName(destinationPath);
                        if (!string.IsNullOrEmpty(parent))
                            Directory.CreateDirectory(parent);

                        entry.ExtractToFile(destinationPath, overwrite: true);
                    }

                    processed++;
                    if (total > 0 && (processed % 25 == 0 || processed == total))
                    {
                        progress?.Report((int)((double)processed / total * 100));
                    }
                }
            }, cancellationToken);
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ProfileShift.Core
{
    public class IntegrityVerificationResult
    {
        public int VerifiedCount { get; set; }
        public int MismatchedCount { get; set; }
        public int MissingCount { get; set; }
        public List<string> Errors { get; set; } = new List<string>();
        public bool Passed => MismatchedCount == 0 && MissingCount == 0;
    }

    public static class IntegrityVerifier
    {
        public const string ManifestFileName = "Manifest.sha256";

        public static Task<int> GenerateManifestAsync(
            string backupDir,
            Action<string>? log = null,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(() =>
            {
                string manifestPath = Path.Combine(backupDir, ManifestFileName);
                var files = Directory.EnumerateFiles(backupDir, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                })
                .Where(f => !string.Equals(Path.GetFileName(f), ManifestFileName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

                var lines = new List<string>(files.Count);
                foreach (var file in files)
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    try
                    {
                        string hash = ComputeSha256(file);
                        string rel = Path.GetRelativePath(backupDir, file).Replace('\\', '/');
                        lines.Add($"{hash}  {rel}");
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"[Warning] Integrity skip ({Path.GetFileName(file)}): {ex.Message}");
                    }
                }

                File.WriteAllLines(manifestPath, lines, Encoding.UTF8);
                log?.Invoke($"Integrity Manifest: Generated SHA-256 checksums for {lines.Count:N0} files.");
                return lines.Count;
            }, cancellationToken);
        }

        public static Task<IntegrityVerificationResult> VerifyManifestAsync(
            string sourceDir,
            Action<string>? log = null,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(() =>
            {
                var result = new IntegrityVerificationResult();
                string manifestPath = Path.Combine(sourceDir, ManifestFileName);
                if (!File.Exists(manifestPath))
                {
                    log?.Invoke("Integrity Verification: No Manifest.sha256 found — skipping verification.");
                    return result;
                }

                foreach (var line in File.ReadLines(manifestPath, Encoding.UTF8))
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    int sep = line.IndexOf("  ", StringComparison.Ordinal);
                    if (sep <= 0) continue;

                    string expectedHash = line.Substring(0, sep).Trim().ToLowerInvariant();
                    string relPath = line.Substring(sep + 2).Trim();

                    string fullPath;
                    try
                    {
                        fullPath = PathSafety.EnsureChildPath(sourceDir, relPath);
                    }
                    catch (Exception ex)
                    {
                        result.MismatchedCount++;
                        result.Errors.Add($"Invalid path in manifest: {ex.Message}");
                        continue;
                    }

                    if (!File.Exists(fullPath))
                    {
                        result.MissingCount++;
                        result.Errors.Add($"Missing file: {relPath}");
                        continue;
                    }

                    try
                    {
                        string actualHash = ComputeSha256(fullPath);
                        if (string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
                        {
                            result.VerifiedCount++;
                        }
                        else
                        {
                            result.MismatchedCount++;
                            result.Errors.Add($"Checksum mismatch: {relPath}");
                        }
                    }
                    catch (Exception ex)
                    {
                        result.MismatchedCount++;
                        result.Errors.Add($"Read error on {relPath}: {ex.Message}");
                    }
                }

                if (result.Passed)
                    log?.Invoke($"Integrity Verification Passed: {result.VerifiedCount:N0} file(s) verified clean.");
                else
                    log?.Invoke($"[Error] Integrity Verification Failed: {result.MismatchedCount} mismatched, {result.MissingCount} missing.");

                return result;
            }, cancellationToken);
        }

        private static string ComputeSha256(string filePath)
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 131072);
            byte[] hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
    }
}

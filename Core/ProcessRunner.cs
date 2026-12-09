using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ProfileShift.Core
{
    public sealed class ProcessResult
    {
        public int ExitCode { get; init; }
        public string StdOut { get; init; } = string.Empty;
        public string StdErr { get; init; } = string.Empty;
        public bool TimedOut { get; init; }
        public bool Cancelled { get; init; }
    }

    public static class ProcessRunner
    {
        public static async Task<ProcessResult> RunAsync(
            string fileName,
            IEnumerable<string> arguments,
            TimeSpan? timeout = null,
            Action<string>? onStdOut = null,
            Action<string>? onStdErr = null,
            CancellationToken cancellationToken = default)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            foreach (string arg in arguments)
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = new Process { StartInfo = psi };
            var stdoutSb = new StringBuilder();
            var stderrSb = new StringBuilder();

            var stdoutTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stderrTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null)
                {
                    stdoutTcs.TrySetResult(true);
                }
                else
                {
                    lock (stdoutSb) stdoutSb.AppendLine(e.Data);
                    onStdOut?.Invoke(e.Data);
                }
            };

            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null)
                {
                    stderrTcs.TrySetResult(true);
                }
                else
                {
                    lock (stderrSb) stderrSb.AppendLine(e.Data);
                    onStdErr?.Invoke(e.Data);
                }
            };

            if (!proc.Start())
            {
                return new ProcessResult { ExitCode = -1, StdErr = $"Failed to start {fileName}" };
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            bool timedOut = false;
            bool cancelled = false;

            using var timeoutCts = timeout.HasValue ? new CancellationTokenSource(timeout.Value) : new CancellationTokenSource();
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            try
            {
                await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                }
                else
                {
                    timedOut = true;
                }

                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                    }
                }
                catch { }
            }

            try
            {
                await Task.WhenAny(Task.WhenAll(stdoutTcs.Task, stderrTcs.Task), Task.Delay(1500)).ConfigureAwait(false);
            }
            catch { }

            int exitCode = -1;
            try
            {
                if (proc.HasExited)
                    exitCode = proc.ExitCode;
            }
            catch { }

            string stdoutStr;
            string stderrStr;
            lock (stdoutSb) stdoutStr = stdoutSb.ToString();
            lock (stderrSb) stderrStr = stderrSb.ToString();

            return new ProcessResult
            {
                ExitCode = exitCode,
                StdOut = stdoutStr,
                StdErr = stderrStr,
                TimedOut = timedOut,
                Cancelled = cancelled
            };
        }

        public static ProcessResult Run(
            string fileName,
            IEnumerable<string> arguments,
            TimeSpan? timeout = null)
        {
            return Task.Run(() => RunAsync(fileName, arguments, timeout ?? TimeSpan.FromSeconds(30))).GetAwaiter().GetResult();
        }
    }

    public static class PathSafety
    {
        public static bool IsSafeSingleSegment(string? segment)
        {
            if (string.IsNullOrWhiteSpace(segment)) return false;
            if (segment == "." || segment == "..") return false;
            if (segment.IndexOfAny(new[] { '/', '\\', ':', '\0' }) >= 0) return false;
            if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            return true;
        }

        public static string EnsureChildPath(string baseDirectory, string relativeOrSegment)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
                throw new ArgumentException("Base directory cannot be empty.", nameof(baseDirectory));
            if (string.IsNullOrWhiteSpace(relativeOrSegment) || relativeOrSegment.Contains('\0'))
                throw new InvalidOperationException("Invalid relative path.");

            string normalizedBase = Path.GetFullPath(baseDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            string cleanedRel = relativeOrSegment
                .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
                .TrimStart(Path.DirectorySeparatorChar);

            string combined = Path.GetFullPath(Path.Combine(normalizedBase, cleanedRel));
            if (!combined.StartsWith(normalizedBase, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Path traversal blocked: '{relativeOrSegment}' escapes '{baseDirectory}'.");
            }

            return combined;
        }

        public static string SanitizeFileName(string name, string fallback = "item")
        {
            if (string.IsNullOrWhiteSpace(name)) return fallback;
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
            {
                sb.Append(invalid.Contains(c) ? '_' : c);
            }
            string cleaned = sb.ToString().Trim().Trim('.');
            return string.IsNullOrEmpty(cleaned) || cleaned == ".." ? fallback : cleaned;
        }

        /// <summary>
        /// Robocopy's C-runtime parser treats trailing `\"` as an escaped quote.
        /// Trims trailing separators on non-root directories, and appends `.` to drive roots (e.g., `C:\` -> `C:\.`).
        /// </summary>
        public static string FormatDirectoryForRobocopy(string dirPath)
        {
            string full = Path.GetFullPath(dirPath);
            string? root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && string.Equals(full.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            {
                return root.TrimEnd('\\', '/') + @"\.";
            }
            return full.TrimEnd('\\', '/');
        }
    }
}

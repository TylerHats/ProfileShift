using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ProfileShift.Core
{
    public static class ScriptHookEngine
    {
        public static async Task<(bool Success, string OutputLog)> RunScriptHookAsync(
            string scriptPath,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(scriptPath) || !File.Exists(scriptPath))
            {
                return (false, "Script file not found: " + scriptPath);
            }

            try
            {
                string ext = Path.GetExtension(scriptPath).ToLowerInvariant();
                ProcessResult res;

                if (ext == ".ps1")
                {
                    res = await ProcessRunner.RunAsync(
                        "powershell.exe",
                        new[] { "-ExecutionPolicy", "Bypass", "-NoProfile", "-NonInteractive", "-File", scriptPath },
                        timeout: TimeSpan.FromMinutes(2),
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                else if (ext == ".bat" || ext == ".cmd")
                {
                    res = await ProcessRunner.RunAsync(
                        "cmd.exe",
                        new[] { "/c", scriptPath },
                        timeout: TimeSpan.FromMinutes(2),
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    return (false, $"Unsupported script extension '{ext}'. Only .ps1, .bat, and .cmd hooks are supported.");
                }

                string combined = res.StdOut.TrimEnd();
                if (!string.IsNullOrWhiteSpace(res.StdErr))
                    combined += (combined.Length > 0 ? "\nSTDERR: " : "STDERR: ") + res.StdErr.TrimEnd();
                if (res.TimedOut)
                    combined += "\nScript timed out after 2 minutes.";

                return (res.ExitCode == 0 && !res.TimedOut, combined);
            }
            catch (Exception ex)
            {
                return (false, "Script execution error: " + ex.Message);
            }
        }

        public static bool RunScriptHook(string scriptPath, out string outputLog)
        {
            var (ok, log) = Task.Run(() => RunScriptHookAsync(scriptPath)).GetAwaiter().GetResult();
            outputLog = log;
            return ok;
        }
    }
}

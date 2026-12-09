using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using ProfileShift.Models;

namespace ProfileShift.Core
{
    public class RestoreReportContext
    {
        public List<string> MissingSoftware { get; set; } = new List<string>();
        public bool WingetManifestAvailable { get; set; }
        public TaskbarPinRestoreResult? TaskbarResult { get; set; }
        public IntegrityVerificationResult? IntegrityResult { get; set; }
        public List<string> Warnings { get; set; } = new List<string>();
        public string TargetUsername { get; set; } = Environment.UserName;
    }

    public static class ReportGenerator
    {
        private static string H(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

        public static string GenerateHtmlReport(MigrationConfig config, string sourceUsername, RestoreReportContext? context = null)
        {
            string targetUser = context?.TargetUsername ?? sourceUsername;
            var sb = new StringBuilder();
            sb.AppendLine("<!DOCTYPE html>");
            sb.AppendLine("<html lang=\"en\">");
            sb.AppendLine("<head>");
            sb.AppendLine("<meta charset=\"UTF-8\">");
            sb.AppendLine("<title>ProfileShift Migration Summary</title>");
            sb.AppendLine("<style>");
            sb.AppendLine("  body { font-family: 'Segoe UI', Tahoma, Geneva, Verdana, sans-serif; background-color: #2f3136; color: #d9d9d9; margin: 0; padding: 24px; }");
            sb.AppendLine("  .container { max-width: 860px; margin: 0 auto; background-color: #36393f; border-radius: 8px; padding: 28px; box-shadow: 0 4px 16px rgba(0,0,0,0.35); }");
            sb.AppendLine("  h1 { color: #43b581; font-size: 24px; border-bottom: 2px solid #40444b; padding-bottom: 12px; margin-top: 0; }");
            sb.AppendLine("  h2 { color: #7289da; font-size: 17px; margin-top: 24px; margin-bottom: 8px; }");
            sb.AppendLine("  table { width: 100%; border-collapse: collapse; margin-top: 8px; }");
            sb.AppendLine("  th, td { text-align: left; padding: 10px; border-bottom: 1px solid #40444b; font-size: 13px; }");
            sb.AppendLine("  th { background-color: #202225; color: #ffffff; }");
            sb.AppendLine("  ul { margin-top: 6px; padding-left: 20px; }");
            sb.AppendLine("  li { margin-bottom: 4px; font-size: 13px; }");
            sb.AppendLine("  .badge { display: inline-block; background-color: #43b581; color: #ffffff; padding: 3px 8px; border-radius: 4px; font-size: 12px; font-weight: 600; }");
            sb.AppendLine("  .badge-warn { background-color: #e67e22; }");
            sb.AppendLine("  .code { background-color: #202225; padding: 8px 12px; border-radius: 4px; font-family: Consolas, monospace; font-size: 12px; color: #43b581; }");
            sb.AppendLine("  .warn-box { background-color: rgba(230, 126, 34, 0.14); border-left: 4px solid #e67e22; padding: 10px 14px; border-radius: 4px; margin-top: 10px; }");
            sb.AppendLine("</style>");
            sb.AppendLine("</head>");
            sb.AppendLine("<body>");
            sb.AppendLine("<div class=\"container\">");
            sb.AppendLine("<h1>ProfileShift Migration Summary Report</h1>");
            sb.AppendLine($"<p><strong>Source Profile:</strong> {H(sourceUsername)} &nbsp;&rarr;&nbsp; <strong>Target Profile:</strong> {H(targetUser)}</p>");
            sb.AppendLine($"<p><strong>Source Computer:</strong> {H(config.SourceMachineName)} ({H(config.SourceDomain)})</p>");
            sb.AppendLine($"<p><strong>Migration Date:</strong> {H(config.MigrationTime.ToString("yyyy-MM-dd HH:mm:ss"))}</p>");

            if (context?.IntegrityResult != null && (context.IntegrityResult.VerifiedCount > 0 || !context.IntegrityResult.Passed))
            {
                string badgeClass = context.IntegrityResult.Passed ? "badge" : "badge badge-warn";
                string statusText = context.IntegrityResult.Passed
                    ? $"Verified {context.IntegrityResult.VerifiedCount:N0} files cleanly"
                    : $"{context.IntegrityResult.MismatchedCount} mismatched, {context.IntegrityResult.MissingCount} missing";
                sb.AppendLine($"<p><strong>Backup Integrity (SHA-256):</strong> <span class=\"{badgeClass}\">{H(statusText)}</span></p>");
            }

            if (config.TryGetUserSelection(sourceUsername, out var selection) && selection != null)
            {
                if (selection.Folders.Count > 0)
                {
                    sb.AppendLine("<h2>Migrated Folders</h2><ul>");
                    foreach (var folder in selection.Folders)
                    {
                        sb.AppendLine($"<li>{H(folder)}</li>");
                    }
                    sb.AppendLine("</ul>");
                }

                if (selection.Browsers.Count > 0)
                {
                    sb.AppendLine("<h2>Migrated Browser Profiles</h2><ul>");
                    foreach (var browser in selection.Browsers)
                    {
                        sb.AppendLine($"<li>{H(browser)}</li>");
                    }
                    sb.AppendLine("</ul>");
                }

                if (selection.PowerAppsExported)
                {
                    sb.AppendLine("<h2>Power Apps &amp; Remote Profiles</h2>");
                    sb.AppendLine("<p><span class=\"badge\">Migrated</span> RDP shortcuts &amp; history, VPN phonebooks, PuTTY/WinSCP sessions, .ssh, Terminal/PowerShell, VS Code, Outlook signatures/AutoComplete, Sticky Notes &amp; User Fonts (where present).</p>");
                }
            }

            if (context?.TaskbarResult != null)
            {
                var tr = context.TaskbarResult;
                sb.AppendLine("<h2>Windows Taskbar Pins</h2>");
                sb.AppendLine($"<p>Unpinned non-migrated items: <strong>{tr.UnpinnedCount}</strong> &bull; Pinned directly: <strong>{tr.RestoredDirectCount}</strong> &bull; Native Windows prompts dispatched: <strong>{tr.PromptedCount}</strong></p>");

                if (tr.ManualPinNeededShortcuts.Count > 0)
                {
                    sb.AppendLine("<div class=\"warn-box\"><strong>Manual Pin Checklist (Win11 protected Win32 items):</strong> Right-click any shortcut below and choose <em>Pin to taskbar</em>:<ul>");
                    foreach (var item in tr.ManualPinNeededShortcuts)
                    {
                        sb.AppendLine($"<li><code>{H(item)}</code></li>");
                    }
                    sb.AppendLine("</ul></div>");
                }
            }

            if (config.Printers != null && config.Printers.Count > 0)
            {
                sb.AppendLine("<h2>Migrated Printers</h2>");
                sb.AppendLine("<table><tr><th>Printer Name</th><th>Driver</th><th>Port / Host</th></tr>");
                foreach (var printer in config.Printers)
                {
                    string portDesc = string.IsNullOrWhiteSpace(printer.PortHostAddress)
                        ? printer.PortName
                        : $"{printer.PortName} ({printer.PortHostAddress})";
                    sb.AppendLine($"<tr><td>{H(printer.Name)}</td><td>{H(printer.DriverName)}</td><td>{H(portDesc)}</td></tr>");
                }
                sb.AppendLine("</table>");
            }

            if (context?.MissingSoftware != null && context.MissingSoftware.Count > 0)
            {
                sb.AppendLine($"<h2>Missing Software on Target PC ({context.MissingSoftware.Count})</h2>");
                if (context.WingetManifestAvailable)
                {
                    sb.AppendLine("<p>Tip: A <code>winget_apps.json</code> manifest was exported with this backup. You can batch-install supported apps via:</p>");
                    sb.AppendLine("<div class=\"code\">winget import -i winget_apps.json --accept-package-agreements --accept-source-agreements</div>");
                }
                sb.AppendLine("<ul>");
                foreach (var app in context.MissingSoftware)
                {
                    sb.AppendLine($"<li>{H(app)}</li>");
                }
                sb.AppendLine("</ul>");
            }

            if (context?.Warnings != null && context.Warnings.Count > 0)
            {
                sb.AppendLine("<h2>Warnings &amp; Notes</h2><ul>");
                foreach (var warn in context.Warnings)
                {
                    sb.AppendLine($"<li>{H(warn)}</li>");
                }
                sb.AppendLine("</ul>");
            }

            sb.AppendLine("</div>");
            sb.AppendLine("</body>");
            sb.AppendLine("</html>");

            return sb.ToString();
        }

        public static void SaveReportToDesktop(MigrationConfig config, string sourceUsername, RestoreReportContext? context = null)
        {
            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                string htmlPath = Path.Combine(desktop, "ProfileShift_Summary.html");
                string htmlContent = GenerateHtmlReport(config, sourceUsername, context);
                File.WriteAllText(htmlPath, htmlContent, Encoding.UTF8);
            }
            catch { }
        }
    }
}

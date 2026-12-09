using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Win32;
using ProfileShift.Utilities;

namespace ProfileShift.UI.Views
{
    public class LogEntry
    {
        public string Timestamp { get; set; } = string.Empty;
        public string Level { get; set; } = "Info";
        public string Message { get; set; } = string.Empty;
    }

    public partial class LogViewerModal : Window
    {
        private readonly List<LogEntry> _allEntries = new List<LogEntry>();
        private static readonly Regex TimestampPrefixRegex = new Regex(@"^\[(\d{2}:\d{2}:\d{2})\]\s*(.*)$", RegexOptions.Compiled);

        public LogViewerModal(IEnumerable<string> rawLogLines)
        {
            InitializeComponent();
            SourceInitialized += (_, _) => DwmHelper.EnableDarkModeTitleBar(this);
            Loaded += LogViewerModal_Loaded;
            ParseLogs(rawLogLines);
        }

        private void LogViewerModal_Loaded(object sender, RoutedEventArgs e)
        {
            ApplyFilters();
        }

        private void ParseLogs(IEnumerable<string> rawLogLines)
        {
            _allEntries.Clear();
            foreach (var raw in rawLogLines)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;

                string timestamp = "--:--:--";
                string msg = raw.Trim();

                var tsMatch = TimestampPrefixRegex.Match(msg);
                if (tsMatch.Success)
                {
                    timestamp = tsMatch.Groups[1].Value;
                    msg = tsMatch.Groups[2].Value;
                }

                string level = "Info";
                if (msg.Contains("[Error]", StringComparison.OrdinalIgnoreCase))
                {
                    level = "Error";
                    msg = msg.Replace("[Error]", "", StringComparison.OrdinalIgnoreCase).Trim();
                }
                else if (msg.Contains("[Warning]", StringComparison.OrdinalIgnoreCase))
                {
                    level = "Warning";
                    msg = msg.Replace("[Warning]", "", StringComparison.OrdinalIgnoreCase).Trim();
                }
                else if (msg.Contains("[Info]", StringComparison.OrdinalIgnoreCase))
                {
                    msg = msg.Replace("[Info]", "", StringComparison.OrdinalIgnoreCase).Trim();
                }
                else if (msg.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                         msg.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                         msg.Contains("halted", StringComparison.OrdinalIgnoreCase))
                {
                    level = "Error";
                }
                else if (msg.Contains("warning", StringComparison.OrdinalIgnoreCase) ||
                         msg.Contains("skipped", StringComparison.OrdinalIgnoreCase) ||
                         msg.Contains("cancelled", StringComparison.OrdinalIgnoreCase))
                {
                    level = "Warning";
                }

                _allEntries.Add(new LogEntry
                {
                    Timestamp = timestamp,
                    Level = level,
                    Message = msg
                });
            }
        }

        private void ApplyFilters()
        {
            if (!IsLoaded || TxtSearch == null || ChkInfo == null || ChkWarning == null || ChkError == null || DgLogs == null)
                return;

            string query = TxtSearch.Text?.ToLowerInvariant() ?? string.Empty;
            bool showInfo = ChkInfo.IsChecked == true;
            bool showWarn = ChkWarning.IsChecked == true;
            bool showErr = ChkError.IsChecked == true;

            var filtered = _allEntries.Where(e =>
            {
                if (e.Level == "Info" && !showInfo) return false;
                if (e.Level == "Warning" && !showWarn) return false;
                if (e.Level == "Error" && !showErr) return false;

                if (!string.IsNullOrEmpty(query) &&
                    !e.Message.ToLowerInvariant().Contains(query) &&
                    !e.Timestamp.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                return true;
            }).ToList();

            DgLogs.ItemsSource = filtered;
        }

        private void TxtSearch_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            ApplyFilters();
        }

        private void Filter_Click(object sender, RoutedEventArgs e)
        {
            ApplyFilters();
        }

        private void BtnExportTxt_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog
            {
                Filter = "Text Files (*.txt)|*.txt|All Files (*.*)|*.*",
                FileName = $"ProfileShift_Log_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
            };

            if (dialog.ShowDialog() == true)
            {
                var lines = _allEntries.Select(entry => $"[{entry.Timestamp}] [{entry.Level}] {entry.Message}");
                File.WriteAllLines(dialog.FileName, lines);
                MessageBox.Show("Logs exported successfully!", "Export", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}

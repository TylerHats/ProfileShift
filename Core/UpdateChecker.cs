using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ProfileShift.Core
{
    public class ReleaseInfo
    {
        public string TagName { get; set; } = string.Empty;
        public string HtmlUrl { get; set; } = string.Empty;
        public string DownloadUrl { get; set; } = string.Empty;
        public bool IsNewer { get; set; }
        public string CurrentVersion { get; set; } = string.Empty;
    }

    public static class UpdateChecker
    {
        private static readonly HttpClient Client = CreateClient();
        private const string GitHubApiUrl = "https://api.github.com/repos/TylerHats/ProfileShift/releases/latest";

        private static HttpClient CreateClient()
        {
            var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ProfileShift-UpdateChecker/1.5");
            return http;
        }

        public static async Task<ReleaseInfo?> CheckForUpdatesAsync()
        {
            try
            {
                Version rawAsm = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 5, 0);
                // Normalize 3-part assembly version (Major.Minor.Build) so 1.5.0.0 matches v1.5.0 cleanly
                Version currentVer = new Version(rawAsm.Major, rawAsm.Minor, Math.Max(0, rawAsm.Build));
                string currentTag = $"v{currentVer.Major}.{currentVer.Minor}.{currentVer.Build}";

                using var response = await Client.GetAsync(GitHubApiUrl).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return null;

                string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                string tag = root.TryGetProperty("tag_name", out var tagProp) ? (tagProp.GetString() ?? "") : "";
                string htmlUrl = root.TryGetProperty("html_url", out var urlProp) ? (urlProp.GetString() ?? "") : "";
                string downloadUrl = string.Empty;

                if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assets.EnumerateArray())
                    {
                        string assetName = asset.TryGetProperty("name", out var nameProp) ? (nameProp.GetString() ?? "") : "";
                        if (assetName.Equals("ProfileShift.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            downloadUrl = asset.TryGetProperty("browser_download_url", out var dlProp) ? (dlProp.GetString() ?? "") : "";
                            break;
                        }
                    }
                }

                bool isNewer = false;
                string rawTag = tag.TrimStart('v', 'V').Split('-')[0];
                if (Version.TryParse(rawTag, out var parsedLatest))
                {
                    Version latestNormalized = new Version(parsedLatest.Major, parsedLatest.Minor, Math.Max(0, parsedLatest.Build));
                    isNewer = latestNormalized > currentVer;
                }

                return new ReleaseInfo
                {
                    TagName = tag,
                    HtmlUrl = htmlUrl,
                    DownloadUrl = downloadUrl,
                    IsNewer = isNewer,
                    CurrentVersion = currentTag
                };
            }
            catch
            {
                return null;
            }
        }

        public static async Task<bool> DownloadUpdateAsync(
            string downloadUrl,
            string destinationPath,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(downloadUrl))
                return false;

            using var dlClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            dlClient.DefaultRequestHeaders.UserAgent.ParseAdd("ProfileShift-UpdateChecker/1.5");

            using var response = await dlClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return false;

            long totalBytes = response.Content.Headers.ContentLength ?? -1;
            await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

            byte[] buffer = new byte[81920];
            long readTotal = 0;
            int read;
            while ((read = await contentStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await fileStream.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                readTotal += read;
                if (totalBytes > 0)
                {
                    progress?.Report((int)((double)readTotal / totalBytes * 100));
                }
            }

            return true;
        }
    }
}

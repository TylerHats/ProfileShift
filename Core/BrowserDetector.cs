using System;
using System.Collections.Generic;
using System.IO;
using ProfileShift.Models;

namespace ProfileShift.Core
{
    public static class BrowserDetector
    {
        public static readonly string[] AllBrowserComponents = new[]
        {
            "Bookmarks", "History", "Extensions", "Preferences", "Logins", "Sessions"
        };

        public static List<BrowserOption> GetAvailableBrowsers(string userProfilePath)
        {
            var definitions = new (string Name, string RelativePath, bool NativePwSupported)[]
            {
                ("Google Chrome",       @"AppData\Local\Google\Chrome\User Data",                   true),
                ("Microsoft Edge",      @"AppData\Local\Microsoft\Edge\User Data",                  true),
                ("Mozilla Firefox",     @"AppData\Roaming\Mozilla\Firefox",                         false),
                ("Opera",               @"AppData\Roaming\Opera Software\Opera Stable",             true),
                ("Opera GX",            @"AppData\Roaming\Opera Software\Opera GX Stable",          true),
                ("Brave Browser",       @"AppData\Local\BraveSoftware\Brave-Browser\User Data",     true),
                ("Vivaldi",             @"AppData\Local\Vivaldi\User Data",                         true),
                ("Arc",                 @"AppData\Local\Packages\TheBrowserCompany.Arc_ttt1ap7aakyb4\LocalCache\Local\Arc\User Data", true),
                ("Zen Browser",         @"AppData\Roaming\zen",                                     false),
                ("Floorp",              @"AppData\Roaming\Floorp",                                  false),
                ("Mozilla Thunderbird", @"AppData\Roaming\Thunderbird",                             false),
            };

            var options = new List<BrowserOption>();
            foreach (var (name, relPath, nativePw) in definitions)
            {
                string fullPath = Path.Combine(userProfilePath, relPath);
                bool installed = Directory.Exists(fullPath);
                options.Add(new BrowserOption
                {
                    Name = name,
                    RelativePath = relPath,
                    IsInstalled = installed,
                    IsSelected = installed,
                    SupportsNativePasswordExport = nativePw
                });
            }

            return options;
        }

        /// <summary>
        /// Maps logical browser component categories to Chromium/Firefox file names when granular
        /// component filtering is requested. Returns empty if all files should be included.
        /// </summary>
        public static List<string> GetRobocopyFileIncludePatternsForComponents(IEnumerable<string>? components)
        {
            if (components == null) return new List<string>();
            var set = new HashSet<string>(components, StringComparer.OrdinalIgnoreCase);
            if (set.Count == 0 || set.Count >= AllBrowserComponents.Length)
                return new List<string>();

            var patterns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (set.Contains("Bookmarks"))
            {
                patterns.Add("Bookmarks*");
                patterns.Add("places.sqlite*");
                patterns.Add("bookmarkbackups*");
            }
            if (set.Contains("History"))
            {
                patterns.Add("History*");
                patterns.Add("Visited Links");
                patterns.Add("places.sqlite*");
                patterns.Add("favicons.sqlite*");
            }
            if (set.Contains("Preferences"))
            {
                patterns.Add("Preferences");
                patterns.Add("Secure Preferences");
                patterns.Add("Local State");
                patterns.Add("prefs.js");
                patterns.Add("user.js");
                patterns.Add("profiles.ini");
            }
            if (set.Contains("Logins"))
            {
                patterns.Add("Login Data*");
                patterns.Add("Web Data*");
                patterns.Add("logins.json");
                patterns.Add("key4.db");
                patterns.Add("cert9.db");
            }
            if (set.Contains("Sessions"))
            {
                patterns.Add("Cookies*");
                patterns.Add("Current*");
                patterns.Add("Last*");
                patterns.Add("sessionstore*");
                patterns.Add("cookies.sqlite*");
            }
            if (set.Contains("Extensions"))
            {
                patterns.Add("Extension*");
                patterns.Add("extensions*");
                patterns.Add("addons.json");
            }

            return new List<string>(patterns);
        }
    }
}

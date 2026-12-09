using System;
using System.IO;
using System.Management;

namespace ProfileShift.Core
{
    public sealed class VssShadowHandle : IDisposable
    {
        public string ShadowId { get; init; } = string.Empty;
        public string DeviceObject { get; init; } = string.Empty;
        public string VolumeRoot { get; init; } = @"C:\";
        private bool _disposed;

        public bool TryCopyLockedFile(string originalFilePath, string targetFilePath, Action<string>? log = null)
        {
            if (string.IsNullOrWhiteSpace(DeviceObject) || string.IsNullOrWhiteSpace(originalFilePath))
                return false;

            try
            {
                string root = Path.GetPathRoot(originalFilePath) ?? VolumeRoot;
                string rel = originalFilePath.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                    ? originalFilePath.Substring(root.Length)
                    : originalFilePath.TrimStart('\\');

                string vssSource = DeviceObject.TrimEnd('\\') + "\\" + rel;
                if (!File.Exists(vssSource))
                    return false;

                string? dstParent = Path.GetDirectoryName(targetFilePath);
                if (!string.IsNullOrEmpty(dstParent)) Directory.CreateDirectory(dstParent);

                File.Copy(vssSource, targetFilePath, true);
                return true;
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] VSS copy failed for '{Path.GetFileName(originalFilePath)}': {ex.Message}");
                return false;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            VssBackupManager.DeleteShadowCopyById(ShadowId);
        }
    }

    public static class VssBackupManager
    {
        /// <summary>
        /// Creates a single client-accessible WMI Win32_ShadowCopy snapshot (compatible with Windows 10 & 11)
        /// and returns a handle tracking the exact ShadowID so ONLY this snapshot is deleted on cleanup.
        /// </summary>
        public static bool CreateShadowCopy(string driveRootOrLetter, out VssShadowHandle? handle, out string errorLog)
        {
            handle = null;
            errorLog = string.Empty;

            if (!ElevatedHelper.IsAlreadyElevated())
            {
                errorLog = "Volume Shadow Copy requires administrator privileges.";
                return false;
            }

            string volume = driveRootOrLetter.Trim();
            if (volume.Length == 1) volume += @":\";
            else if (volume.Length == 2 && volume[1] == ':') volume += @"\";

            try
            {
                using var shadowClass = new ManagementClass("Win32_ShadowCopy");
                using var inParams = shadowClass.GetMethodParameters("Create");
                inParams["Volume"] = volume;
                inParams["Context"] = "ClientAccessible";

                using var outParams = shadowClass.InvokeMethod("Create", inParams, null);
                uint returnValue = Convert.ToUInt32(outParams?["ReturnValue"] ?? 1u);
                string shadowId = outParams?["ShadowID"]?.ToString() ?? string.Empty;

                if (returnValue != 0 || string.IsNullOrWhiteSpace(shadowId))
                {
                    errorLog = $"Win32_ShadowCopy.Create returned code {returnValue}.";
                    return false;
                }

                string deviceObject = string.Empty;
                using var searcher = new ManagementObjectSearcher($"SELECT DeviceObject FROM Win32_ShadowCopy WHERE ID = '{shadowId.Replace("'", "")}'");
                using var results = searcher.Get();
                foreach (ManagementObject obj in results)
                {
                    using (obj)
                    {
                        deviceObject = obj["DeviceObject"]?.ToString() ?? string.Empty;
                        break;
                    }
                }

                if (string.IsNullOrWhiteSpace(deviceObject))
                {
                    DeleteShadowCopyById(shadowId);
                    errorLog = "Shadow copy created, but DeviceObject could not be queried.";
                    return false;
                }

                handle = new VssShadowHandle
                {
                    ShadowId = shadowId,
                    DeviceObject = deviceObject,
                    VolumeRoot = volume
                };
                return true;
            }
            catch (Exception ex)
            {
                errorLog = ex.Message;
                return false;
            }
        }

        public static void DeleteShadowCopyById(string shadowId)
        {
            if (string.IsNullOrWhiteSpace(shadowId)) return;

            try
            {
                string safeId = shadowId.Replace("'", "");
                using var searcher = new ManagementObjectSearcher($"SELECT * FROM Win32_ShadowCopy WHERE ID = '{safeId}'");
                using var results = searcher.Get();
                foreach (ManagementObject obj in results)
                {
                    using (obj)
                    {
                        obj.Delete();
                    }
                }
            }
            catch { }
        }
    }
}

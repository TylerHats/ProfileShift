using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ProfileShift.Models;
using Windows.Security.Credentials;

namespace ProfileShift.Core
{
    public static class CredentialManagerExporter
    {
        // --- Win32 Credential Manager P/Invoke ---

        private const int CRED_TYPE_GENERIC = 1;
        private const int CRED_TYPE_DOMAIN_PASSWORD = 2;
        private const int CRED_PERSIST_LOCAL_MACHINE = 2;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct CREDENTIAL
        {
            public uint Flags;
            public uint Type;
            public string TargetName;
            public string Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            public string TargetAlias;
            public string UserName;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredEnumerateW(
            string? filter,
            uint flags,
            out int count,
            out IntPtr credentialsPtr);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern void CredFree(IntPtr buffer);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredWriteW(
            ref CREDENTIAL credential,
            uint flags);

        private static readonly string[] SkipPrefixes = new[]
        {
            "MicrosoftAccount:",
            "WindowsLive:",
            "virtualapp/didlogical",
            "SSO_POP_Device",
            "LegacyGeneric:target=MicrosoftAccount:",
            "LegacyGeneric:target=WindowsLive:",
            "Microsoft_WinInet_",
        };

        public static int ExportCredentials(string backupDir, string passphrase, Action<string>? log = null)
        {
            if (string.IsNullOrEmpty(passphrase))
            {
                log?.Invoke("[Error] Credential Manager: Passphrase is required to encrypt exported credentials.");
                return 0;
            }

            string exportPath = Path.Combine(backupDir, "CredentialManager.dat");
            var credentials = new List<ExportedCredential>();

            int rdpCount = 0, driveCount = 0, genericCount = 0, vaultCount = 0;

            if (CredEnumerateW(null, 0, out int count, out IntPtr credentialsPtr))
            {
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr credPtr = Marshal.ReadIntPtr(credentialsPtr, i * IntPtr.Size);
                        CREDENTIAL cred = Marshal.PtrToStructure<CREDENTIAL>(credPtr);

                        if (cred.Type != CRED_TYPE_GENERIC && cred.Type != CRED_TYPE_DOMAIN_PASSWORD)
                            continue;

                        string target = cred.TargetName ?? string.Empty;
                        if (ShouldSkipTarget(target)) continue;

                        string blobBase64 = string.Empty;
                        string passwordFallback = string.Empty;
                        if (cred.CredentialBlobSize > 0 && cred.CredentialBlob != IntPtr.Zero)
                        {
                            byte[] blob = new byte[cred.CredentialBlobSize];
                            try
                            {
                                Marshal.Copy(cred.CredentialBlob, blob, 0, blob.Length);
                                // Store raw blob bytes losslessly (fixes UTF-8/binary generic tokens)
                                blobBase64 = Convert.ToBase64String(blob);
                            }
                            finally
                            {
                                CryptographicOperations.ZeroMemory(blob);
                            }
                        }

                        credentials.Add(new ExportedCredential
                        {
                            TargetName = target,
                            UserName = cred.UserName ?? string.Empty,
                            Password = passwordFallback,
                            CredentialBlobBase64 = blobBase64,
                            TargetAlias = cred.TargetAlias ?? string.Empty,
                            Comment = cred.Comment ?? string.Empty,
                            CredentialType = (int)cred.Type,
                            Persistence = (int)cred.Persist,
                            IsVaultCredential = false
                        });

                        if (target.StartsWith("TERMSRV/", StringComparison.OrdinalIgnoreCase))
                            rdpCount++;
                        else if (target.StartsWith(@"\\") || target.Contains(@"\"))
                            driveCount++;
                        else
                            genericCount++;
                    }
                }
                finally
                {
                    CredFree(credentialsPtr);
                }
            }
            else
            {
                int error = Marshal.GetLastWin32Error();
                if (error != 1168) // ERROR_NOT_FOUND
                {
                    log?.Invoke($"[Warning] Credential Manager: CredEnumerateW failed with error {error}.");
                }
            }

            // Enumerate Windows Vault items (vaultcli.dll)
            try
            {
                var vaultCreds = ExportVaultItems();
                if (vaultCreds.Count > 0)
                {
                    credentials.AddRange(vaultCreds);
                    vaultCount = vaultCreds.Count;
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] Windows Vault enumeration skipped: {ex.Message}");
            }

            if (credentials.Count == 0)
            {
                log?.Invoke("Credential Manager & Vault: No exportable credentials found.");
                return 0;
            }

            string json = JsonSerializer.Serialize(credentials, new JsonSerializerOptions { WriteIndented = true });
            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
            try
            {
                PortableEncryption.EncryptToFile(jsonBytes, passphrase, exportPath);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(jsonBytes);
            }

            log?.Invoke($"Credential Manager & Vault: Exported {credentials.Count} credentials ({rdpCount} RDP, {driveCount} network, {genericCount} generic, {vaultCount} vault).");
            return credentials.Count;
        }

        public static int ImportCredentials(string stagingDir, string passphrase, Action<string>? log = null)
        {
            string importPath = Path.Combine(stagingDir, "CredentialManager.dat");
            if (!File.Exists(importPath))
            {
                log?.Invoke("Credential Manager: No credential export file found — skipping import.");
                return 0;
            }

            byte[]? jsonBytes = null;
            try
            {
                jsonBytes = PortableEncryption.DecryptFromFile(importPath, passphrase);
                string json = Encoding.UTF8.GetString(jsonBytes);

                var credentials = JsonSerializer.Deserialize<List<ExportedCredential>>(json);
                if (credentials == null || credentials.Count == 0)
                {
                    log?.Invoke("Credential Manager: Export file was empty.");
                    return 0;
                }

                int imported = 0;
                int failed = 0;

                foreach (var cred in credentials)
                {
                    bool ok = cred.IsVaultCredential
                        ? WriteVaultCredential(cred)
                        : WriteCredential(cred);

                    if (ok)
                    {
                        imported++;
                        log?.Invoke($"  Restored: {cred.TargetName} ({cred.UserName})");
                    }
                    else
                    {
                        failed++;
                        log?.Invoke($"[Warning]   Failed to restore: {cred.TargetName} (error {Marshal.GetLastWin32Error()})");
                    }
                }

                log?.Invoke($"Credential Manager & Vault: Imported {imported} credentials ({failed} failed).");
                return imported;
            }
            catch (CryptographicException)
            {
                log?.Invoke("[Error] Credential Manager: Incorrect passphrase — cannot decrypt credential file. Skipping.");
                return 0;
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Error] Credential Manager: Import error — {ex.Message}");
                return 0;
            }
            finally
            {
                if (jsonBytes != null) CryptographicOperations.ZeroMemory(jsonBytes);
            }
        }

        private static bool WriteCredential(ExportedCredential exportedCred)
        {
            byte[] passwordBytes;
            if (!string.IsNullOrEmpty(exportedCred.CredentialBlobBase64))
            {
                passwordBytes = Convert.FromBase64String(exportedCred.CredentialBlobBase64);
            }
            else if (!string.IsNullOrEmpty(exportedCred.Password))
            {
                passwordBytes = Encoding.Unicode.GetBytes(exportedCred.Password);
            }
            else
            {
                passwordBytes = Array.Empty<byte>();
            }

            IntPtr passwordPtr = passwordBytes.Length > 0 ? Marshal.AllocHGlobal(passwordBytes.Length) : IntPtr.Zero;

            try
            {
                if (passwordBytes.Length > 0)
                {
                    Marshal.Copy(passwordBytes, 0, passwordPtr, passwordBytes.Length);
                }

                var cred = new CREDENTIAL
                {
                    Flags = 0,
                    Type = (uint)(exportedCred.CredentialType > 0 ? exportedCred.CredentialType : CRED_TYPE_GENERIC),
                    TargetName = exportedCred.TargetName,
                    UserName = exportedCred.UserName,
                    CredentialBlobSize = (uint)passwordBytes.Length,
                    CredentialBlob = passwordPtr,
                    Persist = exportedCred.Persistence > 0 ? (uint)exportedCred.Persistence : (uint)CRED_PERSIST_LOCAL_MACHINE,
                    Comment = string.IsNullOrEmpty(exportedCred.Comment) ? "Restored by ProfileShift" : exportedCred.Comment,
                    AttributeCount = 0,
                    Attributes = IntPtr.Zero,
                    TargetAlias = string.IsNullOrEmpty(exportedCred.TargetAlias) ? null! : exportedCred.TargetAlias
                };

                return CredWriteW(ref cred, 0);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(passwordBytes);
                if (passwordPtr != IntPtr.Zero)
                {
                    byte[] zero = new byte[passwordBytes.Length];
                    Marshal.Copy(zero, 0, passwordPtr, zero.Length);
                    Marshal.FreeHGlobal(passwordPtr);
                }
            }
        }

        private static List<ExportedCredential> ExportVaultItems()
        {
            var results = new List<ExportedCredential>();

            try
            {
                var vault = new PasswordVault();
                IReadOnlyList<PasswordCredential> items;
                try
                {
                    items = vault.RetrieveAll();
                }
                catch (COMException)
                {
                    return results;
                }

                foreach (var item in items)
                {
                    try
                    {
                        item.RetrievePassword();
                        string resource = item.Resource ?? string.Empty;
                        if (string.IsNullOrEmpty(resource) || ShouldSkipTarget(resource))
                            continue;

                        byte[] pwBytes = Encoding.Unicode.GetBytes(item.Password ?? string.Empty);
                        try
                        {
                            results.Add(new ExportedCredential
                            {
                                TargetName = resource,
                                VaultResource = resource,
                                UserName = item.UserName ?? string.Empty,
                                CredentialBlobBase64 = pwBytes.Length > 0 ? Convert.ToBase64String(pwBytes) : string.Empty,
                                IsVaultCredential = true,
                                CredentialType = CRED_TYPE_GENERIC,
                                Persistence = CRED_PERSIST_LOCAL_MACHINE
                            });
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(pwBytes);
                        }
                    }
                    catch { }
                }
            }
            catch { }

            return results;
        }

        private static bool WriteVaultCredential(ExportedCredential exportedCred)
        {
            byte[] secretBytes = !string.IsNullOrEmpty(exportedCred.CredentialBlobBase64)
                ? Convert.FromBase64String(exportedCred.CredentialBlobBase64)
                : Encoding.Unicode.GetBytes(exportedCred.Password ?? string.Empty);

            try
            {
                string resource = string.IsNullOrEmpty(exportedCred.VaultResource) ? exportedCred.TargetName : exportedCred.VaultResource;
                string userName = exportedCred.UserName ?? string.Empty;
                string secretText = Encoding.Unicode.GetString(secretBytes);

                if (!string.IsNullOrWhiteSpace(resource) && !string.IsNullOrWhiteSpace(userName))
                {
                    try
                    {
                        var vault = new PasswordVault();
                        vault.Add(new PasswordCredential(resource, userName, secretText));
                        return true;
                    }
                    catch { }
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secretBytes);
            }

            // Fall back to Win32 Credential Manager if PasswordVault rejects an unusual entry
            return WriteCredential(exportedCred);
        }

        public static (int rdp, int network, int generic, int vault) GetCredentialSummary()
        {
            int rdp = 0, network = 0, generic = 0, vault = 0;

            if (CredEnumerateW(null, 0, out int count, out IntPtr credentialsPtr))
            {
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr credPtr = Marshal.ReadIntPtr(credentialsPtr, i * IntPtr.Size);
                        CREDENTIAL cred = Marshal.PtrToStructure<CREDENTIAL>(credPtr);

                        if (cred.Type != CRED_TYPE_GENERIC && cred.Type != CRED_TYPE_DOMAIN_PASSWORD)
                            continue;

                        string target = cred.TargetName ?? string.Empty;
                        if (ShouldSkipTarget(target)) continue;

                        if (target.StartsWith("TERMSRV/", StringComparison.OrdinalIgnoreCase))
                            rdp++;
                        else if (target.StartsWith(@"\\") || target.Contains(@"\"))
                            network++;
                        else
                            generic++;
                    }
                }
                finally
                {
                    CredFree(credentialsPtr);
                }
            }

            try
            {
                var vaultCreds = new PasswordVault().RetrieveAll();
                foreach (var vc in vaultCreds)
                {
                    if (!string.IsNullOrWhiteSpace(vc.Resource) && !ShouldSkipTarget(vc.Resource))
                        vault++;
                }
            }
            catch { }

            return (rdp, network, generic, vault);
        }

        private static bool ShouldSkipTarget(string target)
        {
            foreach (var prefix in SkipPrefixes)
            {
                if (target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}

using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ProfileShift.Core
{
    /// <summary>
    /// Portable AES-256-GCM encryption using a user-supplied passphrase.
    /// Format v2 ("PSV2"): [4B magic][1B version=2][4B iterations BE][16B salt][12B nonce][ciphertext][16B tag]
    /// Uses the 9-byte header as AES-GCM Associated Authenticated Data (AAD).
    /// Seamlessly decrypts legacy v1 blobs ([16B salt][12B nonce][ciphertext][16B tag], 100k iterations, no AAD).
    /// </summary>
    public static class PortableEncryption
    {
        private static readonly byte[] MagicBytes = Encoding.ASCII.GetBytes("PSV2");
        private const byte CurrentVersion = 2;
        private const int V2HeaderLength = 9; // 4B magic + 1B version + 4B iterations

        private const int SaltLength = 16;
        private const int NonceLength = 12;
        private const int TagLength = 16;
        private const int KeyLength = 32; // AES-256
        private const int LegacyIterations = 100_000;
        private const int CurrentIterations = 600_000;

        public static byte[] Encrypt(byte[] plaintext, string passphrase)
        {
            if (string.IsNullOrEmpty(passphrase))
                throw new ArgumentException("Passphrase cannot be empty.", nameof(passphrase));

            byte[] header = new byte[V2HeaderLength];
            Buffer.BlockCopy(MagicBytes, 0, header, 0, 4);
            header[4] = CurrentVersion;
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(5, 4), CurrentIterations);

            byte[] salt = RandomNumberGenerator.GetBytes(SaltLength);
            byte[] nonce = RandomNumberGenerator.GetBytes(NonceLength);
            byte[] key = DeriveKey(passphrase, salt, CurrentIterations);

            byte[] ciphertext = new byte[plaintext.Length];
            byte[] tag = new byte[TagLength];

            try
            {
                using var aes = new AesGcm(key, TagLength);
                aes.Encrypt(nonce, plaintext, ciphertext, tag, header);

                byte[] result = new byte[V2HeaderLength + SaltLength + NonceLength + ciphertext.Length + TagLength];
                int offset = 0;
                Buffer.BlockCopy(header, 0, result, offset, V2HeaderLength); offset += V2HeaderLength;
                Buffer.BlockCopy(salt, 0, result, offset, SaltLength); offset += SaltLength;
                Buffer.BlockCopy(nonce, 0, result, offset, NonceLength); offset += NonceLength;
                Buffer.BlockCopy(ciphertext, 0, result, offset, ciphertext.Length); offset += ciphertext.Length;
                Buffer.BlockCopy(tag, 0, result, offset, TagLength);

                return result;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        public static byte[] Decrypt(byte[] encryptedBlob, string passphrase)
        {
            if (string.IsNullOrEmpty(passphrase))
                throw new CryptographicException("Passphrase cannot be empty.");

            if (encryptedBlob.Length >= V2HeaderLength + SaltLength + NonceLength + TagLength &&
                encryptedBlob[0] == MagicBytes[0] &&
                encryptedBlob[1] == MagicBytes[1] &&
                encryptedBlob[2] == MagicBytes[2] &&
                encryptedBlob[3] == MagicBytes[3])
            {
                byte version = encryptedBlob[4];
                if (version != CurrentVersion)
                    throw new CryptographicException($"Unsupported encrypted vault version: {version}");

                int iterations = BinaryPrimitives.ReadInt32BigEndian(encryptedBlob.AsSpan(5, 4));
                if (iterations < 10_000 || iterations > 10_000_000)
                    throw new CryptographicException("Invalid KDF iteration count in header.");

                byte[] header = new byte[V2HeaderLength];
                Buffer.BlockCopy(encryptedBlob, 0, header, 0, V2HeaderLength);

                int payloadOffset = V2HeaderLength;
                byte[] salt = new byte[SaltLength];
                byte[] nonce = new byte[NonceLength];
                Buffer.BlockCopy(encryptedBlob, payloadOffset, salt, 0, SaltLength);
                Buffer.BlockCopy(encryptedBlob, payloadOffset + SaltLength, nonce, 0, NonceLength);

                int ciphertextLength = encryptedBlob.Length - payloadOffset - SaltLength - NonceLength - TagLength;
                byte[] ciphertext = new byte[ciphertextLength];
                byte[] tag = new byte[TagLength];
                Buffer.BlockCopy(encryptedBlob, payloadOffset + SaltLength + NonceLength, ciphertext, 0, ciphertextLength);
                Buffer.BlockCopy(encryptedBlob, encryptedBlob.Length - TagLength, tag, 0, TagLength);

                byte[] key = DeriveKey(passphrase, salt, iterations);
                byte[] plaintext = new byte[ciphertextLength];

                try
                {
                    using var aes = new AesGcm(key, TagLength);
                    aes.Decrypt(nonce, ciphertext, tag, plaintext, header);
                    return plaintext;
                }
                catch
                {
                    CryptographicOperations.ZeroMemory(plaintext);
                    throw;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(key);
                }
            }

            // Legacy v1 format fallback
            if (encryptedBlob.Length < SaltLength + NonceLength + TagLength)
                throw new CryptographicException("Encrypted data is too short to be valid.");

            byte[] v1Salt = new byte[SaltLength];
            byte[] v1Nonce = new byte[NonceLength];
            Buffer.BlockCopy(encryptedBlob, 0, v1Salt, 0, SaltLength);
            Buffer.BlockCopy(encryptedBlob, SaltLength, v1Nonce, 0, NonceLength);

            int v1CiphertextLength = encryptedBlob.Length - SaltLength - NonceLength - TagLength;
            byte[] v1Ciphertext = new byte[v1CiphertextLength];
            byte[] v1Tag = new byte[TagLength];
            Buffer.BlockCopy(encryptedBlob, SaltLength + NonceLength, v1Ciphertext, 0, v1CiphertextLength);
            Buffer.BlockCopy(encryptedBlob, SaltLength + NonceLength + v1CiphertextLength, v1Tag, 0, TagLength);

            byte[] v1Key = DeriveKey(passphrase, v1Salt, LegacyIterations);
            byte[] v1Plaintext = new byte[v1CiphertextLength];

            try
            {
                using var aes = new AesGcm(v1Key, TagLength);
                aes.Decrypt(v1Nonce, v1Ciphertext, v1Tag, v1Plaintext);
                return v1Plaintext;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(v1Plaintext);
                throw;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(v1Key);
            }
        }

        public static void EncryptToFile(byte[] plaintext, string passphrase, string filePath)
        {
            byte[] encrypted = Encrypt(plaintext, passphrase);
            File.WriteAllBytes(filePath, encrypted);
        }

        public static byte[] DecryptFromFile(string filePath, string passphrase)
        {
            byte[] encrypted = File.ReadAllBytes(filePath);
            return Decrypt(encrypted, passphrase);
        }

        public static void SecureDeleteFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;

            try
            {
                long len = new FileInfo(filePath).Length;
                if (len > 0)
                {
                    byte[] zeros = new byte[Math.Min((int)len, 65536)];
                    using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Write, FileShare.None))
                    {
                        long remaining = len;
                        while (remaining > 0)
                        {
                            int chunk = (int)Math.Min(remaining, zeros.Length);
                            fs.Write(zeros, 0, chunk);
                            remaining -= chunk;
                        }
                        fs.Flush(true);
                    }
                }
            }
            catch { }

            try { File.Delete(filePath); } catch { }
        }

        public static void SecureDeleteDirectory(string dirPath)
        {
            if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath)) return;
            try
            {
                foreach (var file in Directory.GetFiles(dirPath, "*", SearchOption.AllDirectories))
                {
                    SecureDeleteFile(file);
                }
                Directory.Delete(dirPath, true);
            }
            catch { }
        }

        private static byte[] DeriveKey(string passphrase, byte[] salt, int iterations)
        {
            byte[] passBytes = Encoding.UTF8.GetBytes(passphrase);
            try
            {
                return Rfc2898DeriveBytes.Pbkdf2(passBytes, salt, iterations, HashAlgorithmName.SHA256, KeyLength);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(passBytes);
            }
        }
    }
}

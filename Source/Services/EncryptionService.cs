using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Linq;
using Serilog;
using Trignis.Helpers;

namespace Trignis.Services
{
    public class EncryptionService
    {
        private const string EncryptedHeader = "PWENC:";
        private const string PrivateKeyFileName = "recovery.baklz4";
        private readonly string _certsPath;
        private readonly string _projectRoot;
        private string _currentPublicKeyPem = string.Empty;
        private string _privateKeyPem = string.Empty;

        private const string PrivateKeyHeader = "TRIGNIS2:";
        private const int KeyIterations = 600_000;
        private const int NonceSize = 12;
        private const int TagSize = 16;

        // Public in this repository: it protects nothing. Kept so installs that never set a key can still read their private key and move to a real one.
        internal const string FallbackKey = "$XTSI5gTEf1wq3G2uOdWTsFUrgZ6mkCBGrdr0fsRTegXwis68HxGEoCsIBpgbPl5swwY9BQ0qiXG6CaeEPJzp3SPyGebl0ZyHL3jLACKIuSw7G1ufAZ5XATtetKatH0sr#";

        private readonly string _encryptionKey;

        /// <param name="corePath">Key folder. Null: <c>.core</c> in the project root found from <paramref name="rootPath"/>.</param>
        /// <param name="encryptionKey">Null: <c>TRIGNIS_ENCRYPTION_KEY</c>, else the fallback key.</param>
        public EncryptionService(string rootPath, string? corePath = null, string? encryptionKey = null)
        {
            _projectRoot = FindProjectRoot(rootPath);
            _certsPath = corePath ?? Path.Combine(_projectRoot, ".core");
            Directory.CreateDirectory(_certsPath);
            if (OperatingSystem.IsWindows())
            {
                var dirInfo = new DirectoryInfo(_certsPath);
                if ((dirInfo.Attributes & FileAttributes.Hidden) == 0)
                {
                    dirInfo.Attributes |= FileAttributes.Hidden;
                }
            }

            // Load encryption key from environment variable or .env file
            _encryptionKey = encryptionKey ?? LoadEncryptionKey();

            InitializeKeyPair();
        }

        private string LoadEncryptionKey()
        {
            // Process env includes machine variables.
            var envKey = EnvironmentSetting.Resolve("EncryptionKey");
            if (envKey == "YourEncryptionKeyHere")
                Log.Error("TRIGNIS_ENCRYPTION_KEY is the placeholder from the example compose file. Anyone with that file can read your private key; set a random key");
            if (!string.IsNullOrWhiteSpace(envKey))
            {
                Log.Debug("Using encryption key from process environment variable");
                return envKey;
            }

            // .env is not read here. Program.cs loads it into the process environment first

            // Fallback key, with a warning.
            Log.Error("No TRIGNIS_ENCRYPTION_KEY set. The fallback key is public, so the private key in .core is effectively unprotected. " +
                      "Set TRIGNIS_ENCRYPTION_KEY as an environment variable or in {EnvFile}; the private key is re-encrypted with it on the next start. Version 1.0 refuses to start without it.",
                      Path.Combine(AppContext.BaseDirectory, ".env"));

            return FallbackKey;
        }

        private static string FindProjectRoot(string startPath)
        {
            var current = new DirectoryInfo(startPath);
            while (current != null)
            {
                // Look for environments folder or .env file
                if (Directory.Exists(Path.Combine(current.FullName, "environments")) ||
                    File.Exists(Path.Combine(current.FullName, ".env")))
                {
                    return current.FullName;
                }
                current = current.Parent;
            }
            // Fallback to startPath if not found
            return startPath;
        }

        private void InitializeKeyPair()
        {
            var privateKeyPath = Path.Combine(_certsPath, PrivateKeyFileName);

            // public key is always derived from the private key, never read from disk
            if (!File.Exists(privateKeyPath))
            {
                Log.Debug("Private key not found. Generating new keypair...");

                using var rsa = RSA.Create(2048);
                _privateKeyPem = ExportPrivateKeyPem(rsa);

                WritePrivateKey(privateKeyPath, _privateKeyPem);
                Log.Debug("Private key saved to: {PrivateKeyPath}", privateKeyPath);

                _currentPublicKeyPem = ExportPublicKeyPem(rsa);
                Log.Information("⚠ Generated new RSA keypair for encryption");
            }
            else
            {
                // Private key exists, derive public key from it
                try
                {
                    _privateKeyPem = DecryptOrRekey(privateKeyPath);
                    using var rsa = RSA.Create();
                    rsa.ImportFromPem(_privateKeyPem);
                    _currentPublicKeyPem = ExportPublicKeyPem(rsa);

                    Log.Debug("Loaded existing private key and derived public key");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to load private key. The encryption key may have changed.");
                    throw new InvalidOperationException(
                        "Failed to decrypt private key. If you changed TRIGNIS_ENCRYPTION_KEY, " +
                        "you must delete the .core folder to regenerate keys.", ex);
                }
            }
        }

        public string Encrypt(string plainText)
        {
            return Encrypt(plainText, _currentPublicKeyPem);
        }

        public string Decrypt(string encryptedContent)
        {
            return Decrypt(encryptedContent, _privateKeyPem);
        }

        public bool IsEncrypted(string content)
        {
            return content.StartsWith(EncryptedHeader);
        }

        // AES + RSA hybrid encryption
        private static string Encrypt(string plainText, string publicKeyPem)
        {
            using var aes = Aes.Create();
            aes.KeySize = 256;
            aes.GenerateKey();
            aes.GenerateIV();

            byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
            byte[] cipherBytes;
            using (var ms = new MemoryStream())
            using (var cs = new CryptoStream(ms, aes.CreateEncryptor(), CryptoStreamMode.Write))
            {
                cs.Write(plainBytes, 0, plainBytes.Length);
                cs.FlushFinalBlock();
                cipherBytes = ms.ToArray();
            }

            var keyIv = new byte[aes.Key.Length + aes.IV.Length];
            Buffer.BlockCopy(aes.Key, 0, keyIv, 0, aes.Key.Length);
            Buffer.BlockCopy(aes.IV, 0, keyIv, aes.Key.Length, aes.IV.Length);

            using var rsa = RSA.Create();
            rsa.ImportFromPem(publicKeyPem);
            var encryptedKeyIv = rsa.Encrypt(keyIv, RSAEncryptionPadding.OaepSHA256);

            return EncryptedHeader + Convert.ToBase64String(encryptedKeyIv) + "::" + Convert.ToBase64String(cipherBytes);
        }

        private static string Decrypt(string encryptedContent, string privateKeyPem)
        {
            if (!encryptedContent.StartsWith(EncryptedHeader))
                throw new InvalidOperationException("Content is not encrypted");
            var payload = encryptedContent.Substring(EncryptedHeader.Length);
            var parts = payload.Split(new[] { "::" }, StringSplitOptions.None);
            if (parts.Length != 2)
                throw new FormatException("Invalid encrypted format");

            var encryptedKeyIv = Convert.FromBase64String(parts[0]);
            var cipherBytes = Convert.FromBase64String(parts[1]);

            var sanitizedPem = string.Join("\n",
                privateKeyPem.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => line.Trim()));

            using var rsa = RSA.Create();
            rsa.ImportFromPem(sanitizedPem);
            var keyIv = rsa.Decrypt(encryptedKeyIv, RSAEncryptionPadding.OaepSHA256);

            var key = new byte[32];
            var iv = new byte[16];
            Buffer.BlockCopy(keyIv, 0, key, 0, 32);
            Buffer.BlockCopy(keyIv, 32, iv, 0, 16);

            using var aes = Aes.Create();
            aes.Key = key;
            aes.IV = iv;
            using var ms = new MemoryStream(cipherBytes);
            using var cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Read);
            using var sr = new StreamReader(cs, Encoding.UTF8);
            return sr.ReadToEnd();
        }

        private static string ExportPrivateKeyPem(RSA rsa)
        {
            var builder = new StringBuilder();
            builder.AppendLine("-----BEGIN PRIVATE KEY-----");
            builder.AppendLine(Convert.ToBase64String(rsa.ExportPkcs8PrivateKey(), Base64FormattingOptions.InsertLineBreaks));
            builder.AppendLine("-----END PRIVATE KEY-----");
            return builder.ToString();
        }

        private static string ExportPublicKeyPem(RSA rsa)
        {
            var builder = new StringBuilder();
            builder.AppendLine("-----BEGIN PUBLIC KEY-----");
            builder.AppendLine(Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo(), Base64FormattingOptions.InsertLineBreaks));
            builder.AppendLine("-----END PUBLIC KEY-----");
            return builder.ToString();
        }

        /// <summary>
        /// Reads the private key. A file in the old format or under the fallback key is rewritten with the configured key, so an upgrade or a first TRIGNIS_ENCRYPTION_KEY needs no reset of .core.
        /// </summary>
        private string DecryptOrRekey(string privateKeyPath)
        {
            var encrypted = File.ReadAllText(privateKeyPath);
            string pem;
            try
            {
                pem = DecryptPrivateKey(encrypted, _encryptionKey);
                if (encrypted.StartsWith(PrivateKeyHeader, StringComparison.Ordinal))
                    return pem;
            }
            catch (Exception) when (_encryptionKey != FallbackKey)
            {
                // Throws as well when neither key fits; the caller reports that
                pem = DecryptPrivateKey(encrypted, FallbackKey);
            }

            try
            {
                WritePrivateKey(privateKeyPath, pem);
                Log.Information("Re-encrypted the private key in .core. Earlier Trignis versions cannot read the new file");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "The private key keeps its old, weaker encryption: {PrivateKeyPath} is not writable", privateKeyPath);
            }
            return pem;
        }

        // Atomic: this is the only copy.
        private void WritePrivateKey(string path, string pem)
        {
            var temp = path + ".tmp";
            File.WriteAllText(temp, EncryptPrivateKey(pem, _encryptionKey));
            File.Move(temp, path, overwrite: true);
        }

        // Header, iterations, salt, then nonce + tag + ciphertext.
        private static string EncryptPrivateKey(string pem, string key)
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            var plain = Encoding.UTF8.GetBytes(pem);
            var box = new byte[NonceSize + TagSize + plain.Length];
            RandomNumberGenerator.Fill(box.AsSpan(0, NonceSize));

            using var aes = new AesGcm(DeriveKey(key, salt, KeyIterations), TagSize);
            aes.Encrypt(box.AsSpan(0, NonceSize), plain, box.AsSpan(NonceSize + TagSize), box.AsSpan(NonceSize, TagSize));
            return $"{PrivateKeyHeader}{KeyIterations}:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(box)}";
        }

        private static byte[] DeriveKey(string key, byte[] salt, int iterations) =>
            Rfc2898DeriveBytes.Pbkdf2(key, salt, iterations, HashAlgorithmName.SHA256, 32);

        internal static string DecryptPrivateKey(string encrypted, string key)
        {
            if (!encrypted.StartsWith(PrivateKeyHeader, StringComparison.Ordinal))
                return DecryptOldPrivateKey(encrypted, key);

            var parts = encrypted[PrivateKeyHeader.Length..].Split(':');
            if (parts.Length != 3)
                throw new FormatException("Invalid private key file");

            var box = Convert.FromBase64String(parts[2]);
            var plain = new byte[box.Length - NonceSize - TagSize];
            using var aes = new AesGcm(DeriveKey(key, Convert.FromBase64String(parts[1]), int.Parse(parts[0], CultureInfo.InvariantCulture)), TagSize);
            aes.Decrypt(box.AsSpan(0, NonceSize), box.AsSpan(NonceSize + TagSize), box.AsSpan(NonceSize, TagSize), plain);
            return Encoding.UTF8.GetString(plain);
        }

        // Format up to v0.5: AES-CBC, first 32 characters as key.
        private static string DecryptOldPrivateKey(string encrypted, string key)
        {
            var bytes = Convert.FromBase64String(encrypted);
            using var aes = Aes.Create();
            aes.Key = Encoding.UTF8.GetBytes(key.PadRight(32).Substring(0, 32));
            var pem = Encoding.UTF8.GetString(aes.DecryptCbc(bytes.AsSpan(16), bytes.AsSpan(0, 16)));

            // A wrong key can pass the padding check
            return pem.StartsWith("-----BEGIN", StringComparison.Ordinal)
                ? pem
                : throw new CryptographicException("Decrypted private key is not PEM");
        }

        public void EncryptConfigFiles()
        {
            var envDir = Path.Combine(_projectRoot, "environments");
            if (!Directory.Exists(envDir))
                return;

            foreach (var file in Directory.GetFiles(envDir, "*.yaml", SearchOption.TopDirectoryOnly))
                EncryptConfigFile(file);
        }

        /// <summary>
        /// Encrypts plain secrets in one YAML environment file, keeping comments. Returns true if the file was rewritten. A file without plain secrets is not rewritten: the file watcher does not re-trigger.
        /// </summary>
        public bool EncryptConfigFile(string file)
        {
            try
            {
                if (YamlEnvironment.EncryptSecrets(File.ReadAllText(file), Encrypt, IsEncrypted) is not { } yaml)
                    return false;

                // Atomic: a crash must not lose the only copy.
                var temp = file + ".tmp";
                File.WriteAllText(temp, yaml);
                try
                {
                    File.Move(temp, file, overwrite: true);
                }
                catch (IOException)
                {
                    // Single-file bind mounts reject rename.
                    File.WriteAllText(file, yaml);
                    File.Delete(temp);
                }
                Log.Debug("Encrypted config file: {File}", file);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to encrypt config file: {File}", file);
                return false;
            }
        }
    }
}

using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Trignis.Services;

namespace Trignis.Helpers;

/// <summary>Encrypts the keys that sign session cookies, so a copy of the .core folder cannot forge a session.</summary>
public sealed class KeyRingEncryptor(EncryptionService encryption) : IXmlEncryptor
{
    public EncryptedXmlInfo Encrypt(XElement plaintextElement) =>
        new(new XElement("trignisEncrypted", encryption.Encrypt(plaintextElement.ToString(SaveOptions.DisableFormatting))), typeof(KeyRingDecryptor));

    /// <summary>Deletes unencrypted keys of earlier versions. Open sessions end.</summary>
    public static void RemovePlainKeys(string folder)
    {
        if (!Directory.Exists(folder))
            return;

        foreach (var file in Directory.GetFiles(folder, "key-*.xml").Where(f => !File.ReadAllText(f).Contains("trignisEncrypted", StringComparison.Ordinal)))
        {
            try
            {
                File.Delete(file);
                Log.Information("Removed an unencrypted session key; sign in to the web UI again");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "Failed to remove the unencrypted session key {File}. Delete it by hand", file);
            }
        }
    }
}

/// <summary>Created by Data Protection through its service provider constructor.</summary>
public sealed class KeyRingDecryptor(IServiceProvider services) : IXmlDecryptor
{
    public XElement Decrypt(XElement encryptedElement) =>
        XElement.Parse(services.GetRequiredService<EncryptionService>().Decrypt(encryptedElement.Value));
}

using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace Hotspot;

/// <summary>Encrypts what the database must not show in clear. The key is secrets/encryption_key.</summary>
public static class Vault
{
    internal static readonly byte[] Key = Convert.FromHexString(HotspotOptions.Secret("encryption_key"));

    public static byte[] Seal(byte[] plain)
    {
        var value = new byte[28 + plain.Length]; // nonce, tag, ciphertext
        RandomNumberGenerator.Fill(value.AsSpan(0, 12));
        using var aes = new AesGcm(Key, 16);
        aes.Encrypt(value.AsSpan(0, 12), plain, value.AsSpan(28), value.AsSpan(12, 16));
        return value;
    }

    public static byte[] Open(byte[] value)
    {
        var plain = new byte[value.Length - 28];
        using var aes = new AesGcm(Key, 16);
        aes.Decrypt(value.AsSpan(0, 12), value.AsSpan(28), value.AsSpan(12, 16), plain);
        return plain;
    }
}

/// <summary>Keys of the panel's cookies and of the guests' login pages, one setting each. The framework makes a new one every 90 days.</summary>
public sealed class KeyStore(Db db) : IXmlRepository
{
    private const string Prefix = "oturum-anahtari:";

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        var keys = new List<XElement>();
        using var cmd = db.Source.CreateCommand($"SELECT value FROM settings WHERE key LIKE '{Prefix}%'");
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            // Sealed with an older encryption_key: useless, a new key takes its place.
            try { keys.Add(XElement.Parse(Encoding.UTF8.GetString(Vault.Open(reader.GetFieldValue<byte[]>(0))))); }
            catch (CryptographicException) { }
        }
        return keys;
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        using var cmd = db.Source.CreateCommand("INSERT INTO settings (key, value) VALUES (@k, @v) ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = now()");
        cmd.Parameters.AddWithValue("k", Prefix + friendlyName);
        cmd.Parameters.AddWithValue("v", Vault.Seal(Encoding.UTF8.GetBytes(element.ToString(SaveOptions.DisableFormatting))));
        cmd.ExecuteNonQuery();
    }
}

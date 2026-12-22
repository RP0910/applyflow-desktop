using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.ApplyMind;

internal static class Crypto
{
    private static readonly byte[] Magic = "AMKEY1"u8.ToArray();

    /// <summary>Property names are lower case (iv, tag, data) because the Electron app reads the same rows.</summary>
    public static string SealJson(byte[] key, object value) =>
        JsonUtil.Stringify(EncryptString(key, JsonUtil.Stringify(value)));

    public static T OpenJson<T>(byte[] key, string blob)
    {
        var sealedBlob = JsonSerializer.Deserialize<Sealed>(blob, JsonUtil.Options)
                         ?? throw new InvalidOperationException("ApplyMind could not read an encrypted value. The key or the data is damaged.");
        return JsonSerializer.Deserialize<T>(JsonUtil.WellFormed(DecryptString(key, sealedBlob)), JsonUtil.Options)!;
    }

    /// <summary>A fact's value. A confirmed proposal is stored as {question, value}; a fact saved from a page is plain text.</summary>
    public static string OpenText(byte[] key, string blob)
    {
        var node = OpenJson<JsonNode>(key, blob);
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        if (node is JsonObject o && o["value"] != null) return o["value"]!.ToString();
        return node?.ToString() ?? "";
    }

    public static Sealed EncryptString(byte[] key, string plain)
    {
        if (key.Length != 32) throw new InvalidOperationException("ApplyMind encryption key has the wrong length.");
        var iv = RandomNumberGenerator.GetBytes(12);
        var plainBytes = Encoding.UTF8.GetBytes(plain);
        var cipher = new byte[plainBytes.Length];
        var tag = new byte[16];
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(iv, plainBytes, cipher, tag);
        return new Sealed
        {
            Iv = Convert.ToBase64String(iv),
            Tag = Convert.ToBase64String(tag),
            Data = Convert.ToBase64String(cipher),
        };
    }

    public static string DecryptString(byte[] key, Sealed sealedBlob)
    {
        try
        {
            var iv = Convert.FromBase64String(sealedBlob.Iv);
            var tag = Convert.FromBase64String(sealedBlob.Tag);
            var data = Convert.FromBase64String(sealedBlob.Data);
            var plain = new byte[data.Length];
            using var gcm = new AesGcm(key, 16);
            gcm.Decrypt(iv, data, tag, plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            throw new InvalidOperationException("ApplyMind could not read an encrypted value. The key or the data is damaged.");
        }
    }

    public static byte[] LoadOrCreateDek(string path)
    {
        if (File.Exists(path))
        {
            var buf = File.ReadAllBytes(path);
            if (buf.Length < Magic.Length + 8 || !buf.AsSpan(0, Magic.Length).SequenceEqual(Magic))
                throw new InvalidOperationException("ApplyMind key file is not valid.");
            try
            {
                return KeyFrom(SafeStorage.Decrypt(buf[Magic.Length..]));
            }
            catch
            {
                throw new InvalidOperationException("ApplyMind could not unlock its encryption key on this Windows account.");
            }
        }
        var dek = RandomNumberGenerator.GetBytes(32);
        // Base64 text, as the Electron app stores it.
        var wrapped = Dpapi.ProtectBytes(Encoding.UTF8.GetBytes(Convert.ToBase64String(dek)));
        var file = new byte[Magic.Length + wrapped.Length];
        Magic.CopyTo(file, 0);
        wrapped.CopyTo(file, Magic.Length);
        File.WriteAllBytes(path, file);
        return dek;
    }

    /// <summary>The 32-byte key, stored as base64 text (Electron, and this app now) or as raw bytes (earlier C# builds).</summary>
    public static byte[] KeyFrom(byte[] unwrapped)
    {
        var key = unwrapped.Length == 32 ? unwrapped : Convert.FromBase64String(Encoding.UTF8.GetString(unwrapped));
        return key.Length == 32 ? key : throw new InvalidOperationException("ApplyMind encryption key has the wrong length.");
    }

    public sealed class Sealed
    {
        public string Iv { get; set; } = "";
        public string Tag { get; set; } = "";
        public string Data { get; set; } = "";
    }
}

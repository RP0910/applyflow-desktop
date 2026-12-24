using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace ApplyFlow.Desktop.Host;

internal static class SafeStorage
{
    private const int Nonce = 12;
    private const int Tag = 16;
    private static byte[]? _electronKey;
    private static string? _electronKeyPath;

    public static bool Available => Dpapi.Available;

    public static string EncryptString(string plain) =>
        Convert.ToBase64String(Dpapi.ProtectBytes(Encoding.UTF8.GetBytes(plain)));

    public static string DecryptString(string base64) =>
        Encoding.UTF8.GetString(Decrypt(Convert.FromBase64String(base64)));

    public static byte[] Decrypt(byte[] blob) =>
        IsElectron(blob) ? DecryptElectron(blob, ElectronKey()) : Dpapi.UnprotectBytes(blob);

    public static bool IsElectron(ReadOnlySpan<byte> blob) => blob.Length >= 3 + Nonce + Tag && blob[..3].SequenceEqual("v10"u8);

    public static byte[] DecryptElectron(byte[] blob, byte[] key)
    {
        var body = blob.AsSpan(3);
        var plain = new byte[body.Length - Nonce - Tag];
        using var gcm = new AesGcm(key, Tag);
        gcm.Decrypt(body[..Nonce], body[Nonce..^Tag], body[^Tag..], plain);
        return plain;
    }

    public static byte[] ReadProtectedKey(string localStateJson)
    {
        var text = (JsonNode.Parse(localStateJson) as JsonObject)?["os_crypt"]?["encrypted_key"].AsString()
                   ?? throw new InvalidOperationException("The Electron key is missing.");
        var raw = Convert.FromBase64String(text);
        if (!raw.AsSpan().StartsWith("DPAPI"u8)) throw new InvalidOperationException("The Electron key has an unknown format.");
        return raw[5..];
    }

    private static byte[] ElectronKey()
    {
        var path = Paths.ElectronLocalState;
        if (_electronKey != null && _electronKeyPath == path) return _electronKey;
        _electronKey = Dpapi.UnprotectBytes(ReadProtectedKey(File.ReadAllText(path)));
        _electronKeyPath = path;
        return _electronKey;
    }
}

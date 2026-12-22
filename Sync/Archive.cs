using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Sync;

internal static class Archive
{
    private static readonly byte[] Magic = "APPLYFLW"u8.ToArray();
    private const byte ContainerVersion = 1;
    private const byte FlagEncrypted = 1;
    private const byte DefaultLogN = 15;
    private static readonly Regex EntryName = new(@"^(manifest\.json|data\.json|applymind\.json|files\/[0-9a-f]{64})$", RegexOptions.Compiled);
    public const string FormatId = "applyflow-sync";
    public const int FormatVersion = 2;
    public const long MaxArchiveBytes = 1536L * 1024 * 1024;

    public static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    public static string Sha256(string text) => Sha256(Encoding.UTF8.GetBytes(text));

    public static bool IsApplyFlowArchive(byte[] buf) =>
        buf.Length >= Magic.Length + 2 && buf.AsSpan(0, Magic.Length).SequenceEqual(Magic);

    public static bool IsEncrypted(byte[] buf) => IsApplyFlowArchive(buf) && (buf[Magic.Length + 1] & FlagEncrypted) != 0;

    public static byte[] WriteBundle(JsonObject manifest, JsonNode data, Dictionary<string, byte[]> files, string? password, JsonNode? applymind)
    {
        var dataBuf = Encoding.UTF8.GetBytes(data.ToJson());
        var full = manifest.DeepClone()!.AsObject();
        full["dataSha256"] = Sha256(dataBuf);
        var fileList = new JsonArray();
        foreach (var (sha, bytes) in files) fileList.Add(new JsonObject { ["sha256"] = sha, ["size"] = bytes.Length });
        full["files"] = fileList;
        var entries = new List<(string Name, byte[] Data)>
        {
            ("manifest.json", Encoding.UTF8.GetBytes(full.ToJsonString(new JsonSerializerOptions(JsonUtil.Options) { WriteIndented = true }))),
            ("data.json", dataBuf),
        };
        foreach (var (sha, bytes) in files) entries.Add(($"files/{sha}", bytes));
        if (applymind != null) entries.Add(("applymind.json", Encoding.UTF8.GetBytes(applymind.ToJson())));
        return Pack(entries, password);
    }

    public static Opened ReadBundle(byte[] buf, string? password)
    {
        var entries = Unpack(buf, password);
        var byName = entries.ToDictionary(e => e.Name, e => e.Data);
        if (!byName.TryGetValue("manifest.json", out var mBuf) || !byName.TryGetValue("data.json", out var dBuf))
            throw new ArchiveException("corrupt", "The file is missing its contents list.");
        JsonObject manifest;
        try { manifest = JsonNode.Parse(mBuf)!.AsObject(); }
        catch { throw new ArchiveException("corrupt", "The file’s contents list is damaged."); }
        if (manifest["format"]?.ToString() != FormatId) throw new ArchiveException("not-applyflow", "This is not an ApplyFlow data file.");
        if (manifest["formatVersion"].AsNumber() is not { } formatVersion || formatVersion > FormatVersion)
            throw new ArchiveException("unsupported", $"This file was made by ApplyFlow {manifest["appVersion"].AsString() ?? "(newer)"}, which uses a newer data format. Update ApplyFlow on this computer and try again.");
        if (Sha256(dBuf) != manifest["dataSha256"]?.ToString())
            throw new ArchiveException("corrupt", "The file’s data does not match its checksum. It may be damaged or incomplete.");
        var files = new Dictionary<string, byte[]>();
        if (manifest["files"] is JsonArray listed)
        {
            foreach (var f in listed.OfType<JsonObject>())
            {
                var sha = f["sha256"]?.ToString() ?? "";
                if (!byName.TryGetValue($"files/{sha}", out var b)) throw new ArchiveException("corrupt", "A document listed in the file is missing.");
                if (b.Length != f["size"].AsInt(-1) || Sha256(b) != sha)
                    throw new ArchiveException("corrupt", "A document in the file does not match its checksum. The file may be damaged.");
                files[sha] = b;
            }
        }
        JsonNode data;
        try { data = JsonUtil.ParseNode(Encoding.UTF8.GetString(dBuf))!; }
        catch { throw new ArchiveException("corrupt", "The file’s data is damaged."); }
        JsonNode? applymind = null;
        if (byName.TryGetValue("applymind.json", out var mind))
        {
            try { applymind = JsonNode.Parse(mind); }
            catch { throw new ArchiveException("corrupt", "The ApplyMind section is damaged."); }
        }
        return new Opened(manifest, data, files, applymind);
    }

    private static byte[] Pack(List<(string Name, byte[] Data)> entries, string? password)
    {
        var plain = Encode(entries);
        if (plain.Length > MaxArchiveBytes) throw new ArchiveException("too-large", "There is too much data to export into one file.");
        using var gz = new MemoryStream();
        using (var gzip = new GZipStream(gz, CompressionLevel.Optimal, leaveOpen: true)) gzip.Write(plain);
        var body = gz.ToArray();
        if (string.IsNullOrEmpty(password))
        {
            var plainOut = new byte[Magic.Length + 2 + body.Length];
            Magic.CopyTo(plainOut, 0);
            plainOut[Magic.Length] = ContainerVersion;
            plainOut[Magic.Length + 1] = 0;
            body.CopyTo(plainOut, Magic.Length + 2);
            return plainOut;
        }
        var salt = RandomNumberGenerator.GetBytes(16);
        var iv = RandomNumberGenerator.GetBytes(12);
        var header = new byte[Magic.Length + 3 + 16 + 12];
        Magic.CopyTo(header, 0);
        header[Magic.Length] = ContainerVersion;
        header[Magic.Length + 1] = FlagEncrypted;
        header[Magic.Length + 2] = DefaultLogN;
        salt.CopyTo(header, Magic.Length + 3);
        iv.CopyTo(header, Magic.Length + 3 + 16);
        var key = Scrypt(password.Normalize(NormalizationForm.FormC), salt, 1 << DefaultLogN, 8, 1, 32);
        var cipher = new byte[body.Length];
        var tag = new byte[16];
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(iv, body, cipher, tag, header);
        var output = new byte[header.Length + cipher.Length + tag.Length];
        header.CopyTo(output, 0);
        cipher.CopyTo(output, header.Length);
        tag.CopyTo(output, header.Length + cipher.Length);
        return output;
    }

    private static List<(string Name, byte[] Data)> Unpack(byte[] buf, string? password)
    {
        if (!IsApplyFlowArchive(buf)) throw new ArchiveException("not-applyflow", "This is not an ApplyFlow data file.");
        if (buf.Length > MaxArchiveBytes) throw new ArchiveException("too-large", "The file is larger than ApplyFlow can import.");
        var version = buf[Magic.Length];
        var flags = buf[Magic.Length + 1];
        if (version != ContainerVersion || (flags & ~FlagEncrypted) != 0)
            throw new ArchiveException("unsupported", "This file was made by a newer version of ApplyFlow. Update ApplyFlow on this computer and try again.");
        byte[] body;
        if ((flags & FlagEncrypted) != 0)
        {
            if (string.IsNullOrEmpty(password)) throw new ArchiveException("password-required", "This file is protected with a password.");
            var at = Magic.Length + 2;
            if (buf.Length < at + 1 + 16 + 12 + 16) throw new ArchiveException("corrupt", "The file is truncated.");
            var logN = buf[at];
            if (logN < 14 || logN > 20) throw new ArchiveException("corrupt", "The file is damaged (bad key settings).");
            var salt = buf.AsSpan(at + 1, 16).ToArray();
            var iv = buf.AsSpan(at + 1 + 16, 12).ToArray();
            var header = buf.AsSpan(0, at + 1 + 16 + 12).ToArray();
            var tag = buf.AsSpan(buf.Length - 16, 16).ToArray();
            var enc = buf.AsSpan(header.Length, buf.Length - header.Length - 16).ToArray();
            var key = Scrypt(password.Normalize(NormalizationForm.FormC), salt, 1 << logN, 8, 1, 32);
            body = new byte[enc.Length];
            try
            {
                using var gcm = new AesGcm(key, 16);
                gcm.Decrypt(iv, enc, tag, body, header);
            }
            catch
            {
                throw new ArchiveException("bad-password", "That password does not open this file, or the file was changed after it was exported.");
            }
        }
        else body = buf[(Magic.Length + 2)..];

        byte[] plain;
        try
        {
            using var input = new MemoryStream(body);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            // Checked while it expands: a small damaged or hostile file must not fill the memory first.
            var chunk = new byte[1 << 20];
            for (int read; (read = gzip.Read(chunk)) > 0;)
            {
                if (output.Length + read > MaxArchiveBytes) throw new ArchiveException("too-large", "The file expands to more data than ApplyFlow can import.");
                output.Write(chunk, 0, read);
            }
            plain = output.ToArray();
        }
        catch (ArchiveException) { throw; }
        catch { throw new ArchiveException("corrupt", "The file is damaged and cannot be read."); }
        return Decode(plain);
    }

    private static byte[] Encode(List<(string Name, byte[] Data)> entries)
    {
        using var ms = new MemoryStream();
        foreach (var (name, data) in entries)
        {
            if (!EntryName.IsMatch(name)) throw new ArchiveException("corrupt", $"Invalid entry name {name}.");
            var nameBytes = Encoding.UTF8.GetBytes(name);
            ms.WriteByte((byte)(nameBytes.Length >> 8));
            ms.WriteByte((byte)(nameBytes.Length & 0xff));
            ms.Write(nameBytes);
            var len = BitConverter.GetBytes((ulong)data.Length);
            if (BitConverter.IsLittleEndian) Array.Reverse(len);
            ms.Write(len);
            ms.Write(data);
        }
        return ms.ToArray();
    }

    private static List<(string Name, byte[] Data)> Decode(byte[] buf)
    {
        var outList = new List<(string, byte[])>();
        var seen = new HashSet<string>();
        var at = 0;
        while (at < buf.Length)
        {
            if (outList.Count >= 200_000) throw new ArchiveException("too-large", "The file has too many entries.");
            if (at + 2 > buf.Length) throw new ArchiveException("corrupt", "The file is truncated.");
            var nameLen = (buf[at] << 8) | buf[at + 1];
            at += 2;
            if (nameLen == 0 || nameLen > 200 || at + nameLen + 8 > buf.Length) throw new ArchiveException("corrupt", "The file is damaged (bad entry header).");
            var name = Encoding.UTF8.GetString(buf, at, nameLen);
            at += nameLen;
            var lenBytes = buf.AsSpan(at, 8).ToArray();
            if (BitConverter.IsLittleEndian) Array.Reverse(lenBytes);
            var len = BitConverter.ToUInt64(lenBytes);
            at += 8;
            if (len > (ulong)(buf.Length - at)) throw new ArchiveException("corrupt", "The file is truncated.");
            if (!EntryName.IsMatch(name)) throw new ArchiveException("corrupt", $"The file contains an unexpected entry ({name[..Math.Min(60, name.Length)]}).");
            if (!seen.Add(name)) throw new ArchiveException("corrupt", $"The file contains {name} twice.");
            outList.Add((name, buf.AsSpan(at, (int)len).ToArray()));
            at += (int)len;
        }
        return outList;
    }

    // RFC 7914 scrypt, matching Node's crypto.scrypt defaults used by the Electron app.
    private static byte[] Scrypt(string password, byte[] salt, int n, int r, int p, int dkLen)
    {
        var pass = Encoding.UTF8.GetBytes(password);
        return SCrypt.ComputeDerivedKey(pass, salt, n, r, p, dkLen);
    }

    public sealed record Opened(JsonObject Manifest, JsonNode Data, Dictionary<string, byte[]> Files, JsonNode? ApplyMind);
}

internal sealed class ArchiveException : Exception
{
    public ArchiveException(string code, string message) : base(message) => Code = code;
    public string Code { get; }
}

internal static class SCrypt
{
    public static byte[] ComputeDerivedKey(byte[] password, byte[] salt, int n, int r, int p, int dkLen)
    {
        var b = Pbkdf2(password, salt, 1, p * 128 * r);
        for (var i = 0; i < p; i++) Smix(b, i * 128 * r, r, n);
        return Pbkdf2(password, b, 1, dkLen);
    }

    private static byte[] Pbkdf2(byte[] password, byte[] salt, int iterations, int dkLen) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, dkLen);

    private static void Smix(byte[] b, int bi, int r, int n)
    {
        var block = 128 * r;
        var x = new uint[block / 4];
        Buffer.BlockCopy(b, bi, x, 0, block);
        var v = new uint[n * x.Length];
        for (var i = 0; i < n; i++)
        {
            Array.Copy(x, 0, v, i * x.Length, x.Length);
            BlockMix(x, r);
        }
        for (var i = 0; i < n; i++)
        {
            var j = (int)(x[^16] & (n - 1));
            for (var k = 0; k < x.Length; k++) x[k] ^= v[j * x.Length + k];
            BlockMix(x, r);
        }
        Buffer.BlockCopy(x, 0, b, bi, block);
    }

    private static void BlockMix(uint[] b, int r)
    {
        var x = new uint[16];
        Array.Copy(b, (2 * r - 1) * 16, x, 0, 16);
        var y = new uint[b.Length];
        for (var i = 0; i < 2 * r; i++)
        {
            for (var k = 0; k < 16; k++) x[k] ^= b[i * 16 + k];
            Salsa20_8(x);
            Array.Copy(x, 0, y, i * 16, 16);
        }
        for (var i = 0; i < r; i++) Array.Copy(y, i * 2 * 16, b, i * 16, 16);
        for (var i = 0; i < r; i++) Array.Copy(y, (i * 2 + 1) * 16, b, (i + r) * 16, 16);
    }

    private static void Salsa20_8(uint[] b)
    {
        var x = (uint[])b.Clone();
        for (var i = 0; i < 8; i += 2)
        {
            x[4] ^= R(x[0] + x[12], 7); x[8] ^= R(x[4] + x[0], 9); x[12] ^= R(x[8] + x[4], 13); x[0] ^= R(x[12] + x[8], 18);
            x[9] ^= R(x[5] + x[1], 7); x[13] ^= R(x[9] + x[5], 9); x[1] ^= R(x[13] + x[9], 13); x[5] ^= R(x[1] + x[13], 18);
            x[14] ^= R(x[10] + x[6], 7); x[2] ^= R(x[14] + x[10], 9); x[6] ^= R(x[2] + x[14], 13); x[10] ^= R(x[6] + x[2], 18);
            x[3] ^= R(x[15] + x[11], 7); x[7] ^= R(x[3] + x[15], 9); x[11] ^= R(x[7] + x[3], 13); x[15] ^= R(x[11] + x[7], 18);
            x[1] ^= R(x[0] + x[3], 7); x[2] ^= R(x[1] + x[0], 9); x[3] ^= R(x[2] + x[1], 13); x[0] ^= R(x[3] + x[2], 18);
            x[6] ^= R(x[5] + x[4], 7); x[7] ^= R(x[6] + x[5], 9); x[4] ^= R(x[7] + x[6], 13); x[5] ^= R(x[4] + x[7], 18);
            x[11] ^= R(x[10] + x[9], 7); x[8] ^= R(x[11] + x[10], 9); x[9] ^= R(x[8] + x[11], 13); x[10] ^= R(x[9] + x[8], 18);
            x[12] ^= R(x[15] + x[14], 7); x[13] ^= R(x[12] + x[15], 9); x[14] ^= R(x[13] + x[12], 13); x[15] ^= R(x[14] + x[13], 18);
        }
        for (var i = 0; i < 16; i++) b[i] += x[i];
    }

    private static uint R(uint a, int b) => (a << b) | (a >> (32 - b));
}

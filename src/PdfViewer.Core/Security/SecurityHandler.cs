using System.Security.Cryptography;
using System.Text;
using PdfViewer.Core.Objects;
using PdfViewer.Core.Parsing;

namespace PdfViewer.Core.Security;

/// <summary>Thrown when a document requires a (different) password.</summary>
public sealed class PdfPasswordException(string message, bool incorrectPassword) : Exception(message)
{
    /// <summary>True when a password was supplied but did not match; false when none was given.</summary>
    public bool IncorrectPassword { get; } = incorrectPassword;
}

/// <summary>
/// Standard security handler (ISO 32000-2, 7.6.4): RC4 40-128 bit, AES-128 and AES-256 (R2-R6).
/// Port of pdf.js core/crypto.js CipherTransformFactory using the BCL primitives.
/// </summary>
internal sealed class SecurityHandler
{
    private static readonly byte[] s_defaultPasswordBytes =
    [
        0x28, 0xbf, 0x4e, 0x5e, 0x4e, 0x75, 0x8a, 0x41, 0x64, 0x00, 0x4e, 0x56, 0xff, 0xfa, 0x01, 0x08,
        0x2e, 0x2e, 0x00, 0xb6, 0xd0, 0x68, 0x3e, 0x80, 0x2f, 0x0c, 0xa9, 0xfe, 0x64, 0x53, 0x69, 0x7a,
    ];

    private readonly int _algorithm;
    private readonly byte[] _encryptionKey;
    private readonly PdfDictionary? _cf;
    private readonly PdfName _stmf = PdfName.Identity;
    private readonly PdfName _strf = PdfName.Identity;

    public SecurityHandler(PdfDictionary dict, byte[] fileId, string? password)
    {
        if (dict.GetName(PdfName.Filter)?.Value != "Standard")
            throw new PdfFormatException("Unsupported encryption filter: " + dict.GetName(PdfName.Filter));
        int algorithm = dict.GetInt(PdfName.V);
        if (algorithm is not (1 or 2 or 4 or 5)) throw new PdfFormatException("Unsupported encryption algorithm " + algorithm);
        _algorithm = algorithm;

        int keyLength = dict.GetInt(PdfName.Length);
        if (keyLength == 0)
        {
            if (algorithm <= 3) keyLength = 40;
            else if (dict.GetDictionary(PdfName.CF) is { } cfDict && dict.GetName(PdfName.StmF) is { } stmName)
            {
                keyLength = cfDict.GetDictionary(stmName)?.GetInt(PdfName.Length) ?? 128;
                if (keyLength == 0) keyLength = 128;
                if (keyLength < 40) keyLength <<= 3;
            }
            else keyLength = 128;
        }
        if (keyLength < 40 || keyLength % 8 != 0) keyLength = 128;

        var ownerBytes = (dict.Get(PdfName.O) as PdfString)?.Bytes ?? [];
        var userBytes = (dict.Get(PdfName.U) as PdfString)?.Bytes ?? [];
        var ownerPassword = ownerBytes.AsSpan(0, Math.Min(32, ownerBytes.Length)).ToArray();
        var userPassword = userBytes.AsSpan(0, Math.Min(32, userBytes.Length)).ToArray();
        int flags = (int)(long)dict.GetNumber(PdfName.P);
        int revision = dict.GetInt(PdfName.R);
        bool encryptMetadata = (algorithm is 4 or 5) && dict.GetBool(PdfName.EncryptMetadata, true);
        EncryptMetadata = encryptMetadata;

        byte[]? passwordBytes = null;
        if (!string.IsNullOrEmpty(password))
        {
            passwordBytes = revision >= 5
                ? Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormKC))
                : Encoding.Latin1.GetBytes(password);
        }

        byte[]? key;
        if (algorithm != 5)
        {
            key = PrepareKeyData(fileId, passwordBytes, ownerPassword, userPassword, flags, revision, keyLength, encryptMetadata);
        }
        else
        {
            key = CreateEncryptionKey20(revision, passwordBytes, ownerBytes, userBytes,
                (dict.Get(PdfName.OE) as PdfString)?.Bytes ?? [], (dict.Get(PdfName.UE) as PdfString)?.Bytes ?? []);
        }

        if (key is null && algorithm != 5)
        {
            if (passwordBytes is null) throw new PdfPasswordException("No password given", false);
            var decoded = DecodeUserPassword(passwordBytes, ownerPassword, revision, keyLength);
            key = PrepareKeyData(fileId, decoded, ownerPassword, userPassword, flags, revision, keyLength, encryptMetadata);
        }
        if (key is null)
            throw passwordBytes is null ? new PdfPasswordException("No password given", false) : new PdfPasswordException("Incorrect password", true);

        if (algorithm == 4 && key.Length < 16)
        {
            var padded = new byte[16];
            key.CopyTo(padded, 0);
            key = padded;
        }
        _encryptionKey = key;

        if (algorithm >= 4)
        {
            _cf = dict.GetDictionary(PdfName.CF);
            _stmf = dict.GetName(PdfName.StmF) ?? PdfName.Identity;
            _strf = dict.GetName(PdfName.StrF) ?? PdfName.Identity;
        }
    }

    public bool EncryptMetadata { get; }

    public CipherTransform CreateCipherTransform(int num, int gen)
    {
        if (_algorithm is 4 or 5)
            return new CipherTransform(BuildCipher(_strf, num, gen), BuildCipher(_stmf, num, gen));
        var cipher = new CipherSpec(CipherKind.Rc4, BuildObjectKey(num, gen, _encryptionKey, false));
        return new CipherTransform(cipher, cipher);
    }

    private CipherSpec BuildCipher(PdfName name, int num, int gen)
    {
        if (name.Value == "Identity") return CipherSpec.None;
        var cfm = _cf?.GetDictionary(name)?.GetName(PdfName.CFM)?.Value;
        return cfm switch
        {
            "V2" => new CipherSpec(CipherKind.Rc4, BuildObjectKey(num, gen, _encryptionKey, false)),
            "AESV2" => new CipherSpec(CipherKind.Aes, BuildObjectKey(num, gen, _encryptionKey, true)),
            "AESV3" => new CipherSpec(CipherKind.Aes, _encryptionKey),
            _ => CipherSpec.None,
        };
    }

    private static byte[] BuildObjectKey(int num, int gen, byte[] encryptionKey, bool isAes)
    {
        int n = encryptionKey.Length;
        var key = new byte[n + 9];
        encryptionKey.CopyTo(key, 0);
        int i = n;
        key[i++] = (byte)num;
        key[i++] = (byte)(num >> 8);
        key[i++] = (byte)(num >> 16);
        key[i++] = (byte)gen;
        key[i++] = (byte)(gen >> 8);
        if (isAes)
        {
            key[i++] = 0x73;
            key[i++] = 0x41;
            key[i++] = 0x6c;
            key[i++] = 0x54;
        }
        var hash = MD5.HashData(key.AsSpan(0, i));
        return hash.AsSpan(0, Math.Min(n + 5, 16)).ToArray();
    }

    private static byte[]? PrepareKeyData(byte[] fileId, byte[]? password, byte[] ownerPassword, byte[] userPassword, int flags, int revision, int keyLength, bool encryptMetadata)
    {
        var hashData = new byte[40 + ownerPassword.Length + fileId.Length + 4];
        int i = 0;
        if (password is not null)
            for (int n = Math.Min(32, password.Length); i < n; i++) hashData[i] = password[i];
        for (int j = 0; i < 32; ) hashData[i++] = s_defaultPasswordBytes[j++];
        ownerPassword.CopyTo(hashData, i);
        i += ownerPassword.Length;
        hashData[i++] = (byte)flags;
        hashData[i++] = (byte)(flags >> 8);
        hashData[i++] = (byte)(flags >> 16);
        hashData[i++] = (byte)(flags >>> 24);
        fileId.CopyTo(hashData, i);
        i += fileId.Length;
        if (revision >= 4 && !encryptMetadata)
        {
            hashData.AsSpan(i, 4).Fill(0xFF);
            i += 4;
        }
        var hash = MD5.HashData(hashData.AsSpan(0, i));
        int keyLengthInBytes = keyLength >> 3;
        if (revision >= 3)
            for (int j = 0; j < 50; j++) hash = MD5.HashData(hash.AsSpan(0, Math.Min(keyLengthInBytes, hash.Length)));
        var encryptionKey = hash.AsSpan(0, Math.Min(keyLengthInBytes, hash.Length)).ToArray();

        byte[] checkData;
        if (revision >= 3)
        {
            var buf = new byte[32 + fileId.Length];
            s_defaultPasswordBytes.CopyTo(buf, 0);
            fileId.CopyTo(buf, 32);
            checkData = Rc4.Transform(encryptionKey, MD5.HashData(buf));
            var derived = new byte[encryptionKey.Length];
            for (int j = 1; j <= 19; j++)
            {
                for (int k = 0; k < derived.Length; k++) derived[k] = (byte)(encryptionKey[k] ^ j);
                checkData = Rc4.Transform(derived, checkData);
            }
        }
        else
        {
            checkData = Rc4.Transform(encryptionKey, s_defaultPasswordBytes);
        }
        for (int k = 0; k < checkData.Length; k++)
            if (k >= userPassword.Length || userPassword[k] != checkData[k]) return null;
        return encryptionKey;
    }

    private static byte[] DecodeUserPassword(byte[] password, byte[] ownerPassword, int revision, int keyLength)
    {
        var hashData = new byte[32];
        int i = 0;
        for (int n = Math.Min(32, password.Length); i < n; i++) hashData[i] = password[i];
        for (int j = 0; i < 32; ) hashData[i++] = s_defaultPasswordBytes[j++];
        var hash = MD5.HashData(hashData);
        int keyLengthInBytes = Math.Min(keyLength >> 3, 16);
        if (revision >= 3)
            for (int j = 0; j < 50; j++) hash = MD5.HashData(hash);
        if (revision >= 3)
        {
            var userPassword = ownerPassword;
            var derived = new byte[keyLengthInBytes];
            for (int j = 19; j >= 0; j--)
            {
                for (int k = 0; k < keyLengthInBytes; k++) derived[k] = (byte)(hash[k] ^ j);
                userPassword = Rc4.Transform(derived, userPassword);
            }
            return userPassword;
        }
        return Rc4.Transform(hash.AsSpan(0, keyLengthInBytes).ToArray(), ownerPassword);
    }

    private static byte[]? CreateEncryptionKey20(int revision, byte[]? password, byte[] ownerBytes, byte[] userBytes, byte[] ownerEncryption, byte[] userEncryption)
    {
        if (ownerBytes.Length < 48 || userBytes.Length < 48) return null;
        password = password is null ? [] : password.AsSpan(0, Math.Min(127, password.Length)).ToArray();
        var ownerPassword = ownerBytes.AsSpan(0, 32).ToArray();
        var ownerValidationSalt = ownerBytes.AsSpan(32, 8).ToArray();
        var ownerKeySalt = ownerBytes.AsSpan(40, 8).ToArray();
        var uBytes = userBytes.AsSpan(0, 48).ToArray();
        var userPassword = userBytes.AsSpan(0, 32).ToArray();
        var userValidationSalt = userBytes.AsSpan(32, 8).ToArray();
        var userKeySalt = userBytes.AsSpan(40, 8).ToArray();

        Func<byte[], byte[], byte[], byte[]> hashFn = revision == 6 ? Hash20 : static (_, input, _) => SHA256.HashData(input);

        if (HashMatches(hashFn(password, Concat(password, userValidationSalt), []), userPassword))
            return AesDecryptNoPadding(hashFn(password, Concat(password, userKeySalt), []), userEncryption);
        if (password.Length > 0 && HashMatches(hashFn(password, Concat(password, ownerValidationSalt, uBytes), uBytes), ownerPassword))
            return AesDecryptNoPadding(hashFn(password, Concat(password, ownerKeySalt, uBytes), uBytes), ownerEncryption);
        return null;
    }

    private static bool HashMatches(byte[] a, byte[] b) => a.AsSpan(0, 32).SequenceEqual(b.AsSpan(0, Math.Min(32, b.Length)));

    private static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(p => p.Length)];
        int o = 0;
        foreach (var p in parts)
        {
            p.CopyTo(result, o);
            o += p.Length;
        }
        return result;
    }

    /// <summary>ISO 32000-2 algorithm 2.B.</summary>
    private static byte[] Hash20(byte[] password, byte[] input, byte[] userBytes)
    {
        byte[] k = SHA256.HashData(input);
        byte[] e = [0];
        using var aes = Aes.Create();
        for (int i = 0; i < 64 || e[^1] > i - 32; i++)
        {
            var combined = Concat(password, k.AsSpan(0, Math.Min(k.Length, 64)).ToArray(), userBytes);
            var k1 = new byte[combined.Length * 64];
            for (int j = 0; j < 64; j++) combined.CopyTo(k1, j * combined.Length);
            aes.Key = k.AsSpan(0, 16).ToArray();
            e = aes.EncryptCbc(k1, k.AsSpan(16, 16), PaddingMode.None);
            int sum = 0;
            for (int j = 0; j < 16; j++) sum += e[j];
            k = (sum % 3) switch
            {
                0 => SHA256.HashData(e),
                1 => SHA384.HashData(e),
                _ => SHA512.HashData(e),
            };
        }
        return k.AsSpan(0, 32).ToArray();
    }

    private static byte[] AesDecryptNoPadding(byte[] key, byte[] data)
    {
        if (data.Length < 16) return [];
        using var aes = Aes.Create();
        aes.Key = key.AsSpan(0, 32).ToArray();
        return aes.DecryptCbc(data.AsSpan(0, data.Length & ~15), new byte[16], PaddingMode.None);
    }
}

internal enum CipherKind { None, Rc4, Aes }

internal sealed record CipherSpec(CipherKind Kind, byte[] Key)
{
    public static readonly CipherSpec None = new(CipherKind.None, []);

    public byte[] Decrypt(byte[] data) => Kind switch
    {
        CipherKind.Rc4 => Rc4.Transform(Key, data),
        CipherKind.Aes => AesCbcDecrypt(Key, data),
        _ => data,
    };

    private static byte[] AesCbcDecrypt(byte[] key, byte[] data)
    {
        if (data.Length < 32) return [];
        int length = (data.Length - 16) & ~15;
        if (length <= 0) return [];
        using var aes = Aes.Create();
        aes.Key = key;
        var result = aes.DecryptCbc(data.AsSpan(16, length), data.AsSpan(0, 16), PaddingMode.None);
        int pad = result[^1];
        if (pad is >= 1 and <= 16 && pad <= result.Length)
        {
            for (int i = result.Length - pad; i < result.Length; i++)
                if (result[i] != pad) return result;
            return result.AsSpan(0, result.Length - pad).ToArray();
        }
        return result;
    }
}

/// <summary>Per-object decryption for strings and streams.</summary>
internal sealed class CipherTransform(CipherSpec stringCipher, CipherSpec streamCipher)
{
    public byte[] DecryptString(byte[] data) => stringCipher.Decrypt(data);
    public byte[] DecryptStream(byte[] data) => streamCipher.Decrypt(data);
}

internal static class Rc4
{
    public static byte[] Transform(byte[] key, byte[] data)
    {
        Span<byte> s = stackalloc byte[256];
        for (int i = 0; i < 256; i++) s[i] = (byte)i;
        for (int i = 0, j = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
        }
        var output = new byte[data.Length];
        for (int k = 0, a = 0, b = 0; k < data.Length; k++)
        {
            a = (a + 1) & 0xFF;
            b = (b + s[a]) & 0xFF;
            (s[a], s[b]) = (s[b], s[a]);
            output[k] = (byte)(data[k] ^ s[(s[a] + s[b]) & 0xFF]);
        }
        return output;
    }
}

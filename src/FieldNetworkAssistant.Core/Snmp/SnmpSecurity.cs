using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace FieldNetworkAssistant.Core.Snmp;

public enum SnmpAuthProtocol
{
    None,
    Md5,
    Sha1,
    Sha256,
    Sha384,
    Sha512,
}

public enum SnmpPrivProtocol
{
    None,
    Des,
    Aes128,

    /// <summary>AES with longer keys is not standardised; the usual extension of the key (draft-blumenthal).</summary>
    Aes192,
    Aes256,

    /// <summary>The other extension of the key (draft-reeder), used by Cisco and some others.</summary>
    Aes192Cisco,
    Aes256Cisco,

    /// <summary>Triple DES (draft-reeder-snmpv3-usm-3desede), offered by some switches instead of AES.</summary>
    TripleDes,
}

/// <summary>
/// The user-based security model of SNMPv3: key derivation (RFC 3414), HMAC authentication including SHA-256,
/// SHA-384 and SHA-512 (RFC 7860), DES (RFC 3414) and AES-128 (RFC 3826) encryption, the two common non-standard
/// forms of AES-192 and AES-256, and Triple DES as drafted by Reeder. MD5, SHA-1 and DES are weak, but they are what many installed devices
/// speak; the choice is the device's, not the program's.
/// </summary>
public static class SnmpSecurity
{
    public const int MinimumPasswordLength = 8;

    private const int ExpandedPasswordBytes = 1024 * 1024;

    /// <summary>Length of the authentication code carried in a message.</summary>
    public static int MacLength(SnmpAuthProtocol protocol) => protocol switch
    {
        SnmpAuthProtocol.Md5 or SnmpAuthProtocol.Sha1 => 12,
        SnmpAuthProtocol.Sha256 => 24,
        SnmpAuthProtocol.Sha384 => 32,
        SnmpAuthProtocol.Sha512 => 48,
        _ => 0,
    };

    /// <summary>The key that a password gives on one particular device.</summary>
    public static byte[] LocalizeKey(SnmpAuthProtocol protocol, string password, byte[] engineId)
    {
        var secret = Encoding.UTF8.GetBytes(password);
        if (secret.Length < MinimumPasswordLength)
        {
            throw new ArgumentException("An SNMPv3 password has at least 8 characters.", nameof(password));
        }

        var localized = Localize(protocol, secret, engineId);
        Array.Clear(secret);
        return localized;
    }

    /// <summary>Bytes of key material an encryption protocol uses.</summary>
    public static int KeyLength(SnmpPrivProtocol protocol) => protocol switch
    {
        SnmpPrivProtocol.Aes192 or SnmpPrivProtocol.Aes192Cisco => 24,
        SnmpPrivProtocol.Aes256 or SnmpPrivProtocol.Aes256Cisco => 32,

        // 24 bytes of key and 8 from which the initial vector is made.
        SnmpPrivProtocol.TripleDes => 32,
        _ => 16,
    };

    /// <summary>
    /// The encryption key: the localized privacy password, lengthened when the cipher needs more than the hash gives.
    /// </summary>
    public static byte[] PrivacyKey(SnmpAuthProtocol auth, SnmpPrivProtocol priv, string password, byte[] engineId)
    {
        var key = LocalizeKey(auth, password, engineId);
        while (key.Length < KeyLength(priv))
        {
            var more = priv is SnmpPrivProtocol.Aes192Cisco or SnmpPrivProtocol.Aes256Cisco or SnmpPrivProtocol.TripleDes
                ? Localize(auth, key, engineId)
                : CryptographicOperations.HashData(Algorithm(auth), key);
            var longer = new byte[key.Length + more.Length];
            key.CopyTo(longer, 0);
            more.CopyTo(longer, key.Length);
            Array.Clear(key);
            Array.Clear(more);
            key = longer;
        }

        return key;
    }

    private static byte[] Localize(SnmpAuthProtocol protocol, byte[] secret, byte[] engineId)
    {
        // The secret repeated to one megabyte, hashed, then bound to the engine of the device.
        using var hash = IncrementalHash.CreateHash(Algorithm(protocol));
        // A block holding a whole number of repetitions keeps the sequence unbroken between appends.
        var block = new byte[secret.Length * (1 + (8192 / secret.Length))];
        for (var i = 0; i < block.Length; i++)
        {
            block[i] = secret[i % secret.Length];
        }

        for (var remaining = ExpandedPasswordBytes; remaining > 0; remaining -= block.Length)
        {
            hash.AppendData(block, 0, Math.Min(remaining, block.Length));
        }

        var key = hash.GetHashAndReset();
        hash.AppendData(key);
        hash.AppendData(engineId);
        hash.AppendData(key);
        var localized = hash.GetHashAndReset();
        Array.Clear(block);
        Array.Clear(key);
        return localized;
    }

    public static byte[] Mac(SnmpAuthProtocol protocol, byte[] key, byte[] message)
    {
        byte[] full = protocol switch
        {
            SnmpAuthProtocol.Md5 => HMACMD5.HashData(key, message),
            SnmpAuthProtocol.Sha1 => HMACSHA1.HashData(key, message),
            SnmpAuthProtocol.Sha256 => HMACSHA256.HashData(key, message),
            SnmpAuthProtocol.Sha384 => HMACSHA384.HashData(key, message),
            SnmpAuthProtocol.Sha512 => HMACSHA512.HashData(key, message),
            _ => throw new ArgumentOutOfRangeException(nameof(protocol)),
        };
        return full[..MacLength(protocol)];
    }

    /// <summary>Encrypts and returns the salt that the receiver needs, which goes into the message.</summary>
    /// <param name="counter">A value that differs for every message sent with this key.</param>
    public static (byte[] Data, byte[] Salt) Encrypt(SnmpPrivProtocol protocol, byte[] key, int boots, int time, long counter, byte[] data)
    {
        var salt = new byte[8];
        if (protocol is SnmpPrivProtocol.Des or SnmpPrivProtocol.TripleDes)
        {
            BinaryPrimitives.WriteInt32BigEndian(salt, boots);
            BinaryPrimitives.WriteInt32BigEndian(salt.AsSpan(4), (int)counter);
            using var cipher = BlockCipher(protocol, key);
            var padded = new byte[(data.Length + 7) / 8 * 8];
            data.CopyTo(padded, 0);
            return (cipher.EncryptCbc(padded, BlockIv(protocol, key, salt), PaddingMode.None), salt);
        }

        BinaryPrimitives.WriteInt64BigEndian(salt, counter);
        return (AesCfb(key.AsSpan(0, KeyLength(protocol)).ToArray(), AesIv(boots, time, salt), data, encrypt: true), salt);
    }

    public static byte[] Decrypt(SnmpPrivProtocol protocol, byte[] key, int boots, int time, byte[] salt, byte[] data)
    {
        if (salt.Length != 8 || data.Length == 0)
        {
            throw new SnmpFormatException("The encrypted part is invalid.");
        }

        if (protocol is SnmpPrivProtocol.Des or SnmpPrivProtocol.TripleDes)
        {
            if (data.Length % 8 != 0)
            {
                throw new SnmpFormatException("The encrypted part is invalid.");
            }

            using var cipher = BlockCipher(protocol, key);
            return cipher.DecryptCbc(data, BlockIv(protocol, key, salt), PaddingMode.None);
        }

        return AesCfb(key.AsSpan(0, KeyLength(protocol)).ToArray(), AesIv(boots, time, salt), data, encrypt: false);
    }

    private static byte[] AesIv(int boots, int time, byte[] salt)
    {
        var iv = new byte[16];
        BinaryPrimitives.WriteInt32BigEndian(iv, boots);
        BinaryPrimitives.WriteInt32BigEndian(iv.AsSpan(4), time);
        salt.CopyTo(iv, 8);
        return iv;
    }

    // CFB works like a stream: padding the input and cutting the output back gives the exact result.
    private static byte[] AesCfb(byte[] key, byte[] iv, byte[] data, bool encrypt)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        var padded = new byte[(data.Length + 15) / 16 * 16];
        data.CopyTo(padded, 0);
        var result = encrypt
            ? aes.EncryptCfb(padded, iv, PaddingMode.None, feedbackSizeInBits: 128)
            : aes.DecryptCfb(padded, iv, PaddingMode.None, feedbackSizeInBits: 128);
        return result[..data.Length];
    }

    private static SymmetricAlgorithm BlockCipher(SnmpPrivProtocol protocol, byte[] key)
    {
        SymmetricAlgorithm cipher = protocol == SnmpPrivProtocol.TripleDes ? TripleDES.Create() : DES.Create();
        cipher.Key = key[..(protocol == SnmpPrivProtocol.TripleDes ? 24 : 8)];
        return cipher;
    }

    /// <summary>The part of the key behind the cipher key, mixed with the salt of the message.</summary>
    private static byte[] BlockIv(SnmpPrivProtocol protocol, byte[] key, byte[] salt)
    {
        var start = protocol == SnmpPrivProtocol.TripleDes ? 24 : 8;
        var iv = new byte[8];
        for (var i = 0; i < 8; i++)
        {
            iv[i] = (byte)(key[start + i] ^ salt[i]);
        }

        return iv;
    }

    private static HashAlgorithmName Algorithm(SnmpAuthProtocol protocol) => protocol switch
    {
        SnmpAuthProtocol.Md5 => HashAlgorithmName.MD5,
        SnmpAuthProtocol.Sha1 => HashAlgorithmName.SHA1,
        SnmpAuthProtocol.Sha256 => HashAlgorithmName.SHA256,
        SnmpAuthProtocol.Sha384 => HashAlgorithmName.SHA384,
        SnmpAuthProtocol.Sha512 => HashAlgorithmName.SHA512,
        _ => throw new ArgumentOutOfRangeException(nameof(protocol)),
    };
}

using System.Security.Cryptography;
using System.Text;
using LocalMimu.Models;

namespace LocalMimu.Models;

public class CryptoEngine : IDisposable
{
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KexSecretSize = XWing.SharedSecretSize + XWing.CiphertextSize;

    private const int PrivateKeyMagicSize = 4;
    private const int PrivateKeyFlagsOffset = 4;
    private const int PrivateKeySeedOffset = 5;
    private const int PrivateKeyHeaderSize = PrivateKeySeedOffset + XWing.PrivateKeySize;
    private const byte HasLegacyPrivateKeyFlag = 0x01;
    private const byte PendingPublicKeyUploadFlag = 0x02;

    private XWing? _xwing;
    private ECDiffieHellman? _legacyEcdh;
    private bool _disposed;

    public CryptoEngine()
    {
        _xwing = XWing.GenerateKey();
    }

    public bool NeedsPublicKeyUpload { get; private set; }

    public string GetMyPublicKeyBase64()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_xwing is null)
        {
            throw new CryptographicException("X-Wing private key is not loaded.");
        }

        Span<byte> publicKey = stackalloc byte[XWing.PublicKeySize];
        _xwing.ExportPublicKey(publicKey);
        return Convert.ToBase64String(publicKey);
    }

    public void MarkPublicKeyUploaded()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_xwing is null)
        {
            throw new CryptographicException("X-Wing private key is not loaded.");
        }

        NeedsPublicKeyUpload = false;
    }

    public byte[] ExportMyPrivateKey()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_xwing is null)
        {
            throw new CryptographicException("X-Wing private key is not loaded.");
        }

        byte[]? legacyPrivateKey = _legacyEcdh?.ExportECPrivateKey();
        int legacyLength = legacyPrivateKey?.Length ?? 0;
        byte[] blob = new byte[PrivateKeyHeaderSize + legacyLength];
        try
        {
            "XWM1"u8.CopyTo(blob);
            byte flags = 0;
            if (legacyLength > 0)
            {
                flags |= HasLegacyPrivateKeyFlag;
            }

            if (NeedsPublicKeyUpload)
            {
                flags |= PendingPublicKeyUploadFlag;
            }

            blob[PrivateKeyFlagsOffset] = flags;
            _xwing.ExportPrivateKey(blob.AsSpan(PrivateKeySeedOffset, XWing.PrivateKeySize));
            if (legacyLength > 0)
            {
                legacyPrivateKey!.CopyTo(blob.AsSpan(PrivateKeyHeaderSize));
            }

            return blob;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(blob);
            throw;
        }
        finally
        {
            if (legacyPrivateKey is not null)
            {
                CryptographicOperations.ZeroMemory(legacyPrivateKey);
            }
        }
    }

    public void LoadMyPrivateKey(byte[] privateKeyBytes)
    {
        ArgumentNullException.ThrowIfNull(privateKeyBytes);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (privateKeyBytes.Length >= PrivateKeyMagicSize &&
            privateKeyBytes.AsSpan(0, PrivateKeyMagicSize).SequenceEqual("XWM1"u8))
        {
            LoadPackedPrivateKey(privateKeyBytes);
            return;
        }

        if (privateKeyBytes.Length == XWing.PrivateKeySize)
        {
            ReplaceXWing(XWing.ImportPrivateKey(privateKeyBytes));
            NeedsPublicKeyUpload = false;
            return;
        }

        LoadLegacyPrivateKey(privateKeyBytes);
    }

    public byte[] GetSharedSecret(string otherPublicKeyBase64)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        byte[] otherPublicKey = DecodePublicKey(otherPublicKeyBase64);

        if (otherPublicKey.Length == XWing.PublicKeySize)
        {
            byte[] result = new byte[KexSecretSize];
            XWing.Encapsulate(
                otherPublicKey,
                result.AsSpan(XWing.SharedSecretSize, XWing.CiphertextSize),
                result.AsSpan(0, XWing.SharedSecretSize));
            return result;
        }

        return DeriveLegacySharedSecret(otherPublicKey);
    }

    public EncryptedPayload Encrypt(string plainText, byte[] sharedSecret)
    {
        ArgumentNullException.ThrowIfNull(sharedSecret);
        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
        try
        {
            return EncryptCore(plainBytes, sharedSecret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public string Decrypt(EncryptedPayload e2e, byte[] sharedSecret)
    {
        byte[] plainBytes = DecryptBytesToBytes(e2e, sharedSecret);
        try
        {
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public EncryptedPayload EncryptBytes(byte[] plainBytes, byte[] sharedSecret)
    {
        ArgumentNullException.ThrowIfNull(plainBytes);
        ArgumentNullException.ThrowIfNull(sharedSecret);
        return EncryptCore(plainBytes, sharedSecret);
    }

    public string DecryptBytes(EncryptedPayload payload, byte[] sharedSecret)
    {
        return Decrypt(payload, sharedSecret);
    }

    public byte[] DecryptBytesToBytes(EncryptedPayload payload, byte[] sharedSecret)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(sharedSecret);

        byte[] noncePayload = Convert.FromBase64String(payload.NonceBase64);
        byte[] cipherText = Convert.FromBase64String(payload.ChiperTextBase64);
        byte[] tag = Convert.FromBase64String(payload.TagBase64);

        if (noncePayload.Length == XWing.CiphertextSize + NonceSize)
        {
            if (_xwing is null)
            {
                throw new CryptographicException("X-Wing ciphertext received, but no X-Wing private key is loaded.");
            }

            Span<byte> key = stackalloc byte[KeySize];
            try
            {
                _xwing.Decapsulate(noncePayload.AsSpan(0, XWing.CiphertextSize), key);
                return DecryptCore(key, noncePayload.AsSpan(XWing.CiphertextSize), cipherText, tag);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        if (noncePayload.Length != NonceSize)
        {
            throw new CryptographicException($"Nonce must be {NonceSize} bytes.");
        }

        if (sharedSecret.Length != KeySize)
        {
            throw new ArgumentException($"Key must be {KeySize} bytes.", nameof(sharedSecret));
        }

        return DecryptCore(sharedSecret, noncePayload, cipherText, tag);
    }

    public byte[] GenerateSenderKeys()
    {
        byte[] senderArray = new byte[KeySize];
        RandomNumberGenerator.Fill(senderArray);
        return senderArray;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _xwing?.Dispose();
        _legacyEcdh?.Dispose();
        _disposed = true;
    }

    private EncryptedPayload EncryptCore(ReadOnlySpan<byte> plainBytes, ReadOnlySpan<byte> sharedSecret)
    {
        ReadOnlySpan<byte> key;
        ReadOnlySpan<byte> kemCiphertext = default;

        if (sharedSecret.Length == KexSecretSize)
        {
            key = sharedSecret.Slice(0, KeySize);
            kemCiphertext = sharedSecret.Slice(XWing.SharedSecretSize, XWing.CiphertextSize);
        }
        else if (sharedSecret.Length == KeySize)
        {
            key = sharedSecret;
        }
        else
        {
            throw new ArgumentException($"Key must be {KeySize} bytes or {KexSecretSize} bytes for X-Wing.", nameof(sharedSecret));
        }

        Span<byte> nonce = stackalloc byte[NonceSize];
        RandomNumberGenerator.Fill(nonce);
        (byte[] cipherText, byte[] tag) = EncryptCore(key, nonce, plainBytes);

        string nonceBase64;
        if (kemCiphertext.IsEmpty)
        {
            nonceBase64 = Convert.ToBase64String(nonce);
        }
        else
        {
            byte[] noncePayload = new byte[kemCiphertext.Length + NonceSize];
            kemCiphertext.CopyTo(noncePayload);
            nonce.CopyTo(noncePayload.AsSpan(kemCiphertext.Length));
            nonceBase64 = Convert.ToBase64String(noncePayload);
        }

        return new EncryptedPayload
        {
            NonceBase64 = nonceBase64,
            ChiperTextBase64 = Convert.ToBase64String(cipherText),
            TagBase64 = Convert.ToBase64String(tag)
        };
    }

    private static (byte[] CipherText, byte[] Tag) EncryptCore(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> plaintext)
    {
        ValidateSymmetricParameters(key, nonce);

        if (!ChaCha20Poly1305.IsSupported)
        {
            byte[] keyArray = key.ToArray();
            byte[] nonceArray = nonce.ToArray();
            byte[] plaintextArray = plaintext.ToArray();
            try
            {
                return ManagedChaCha20Poly1305.Encrypt(keyArray, nonceArray, plaintextArray);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(keyArray);
                CryptographicOperations.ZeroMemory(nonceArray);
                CryptographicOperations.ZeroMemory(plaintextArray);
            }
        }

        byte[] cipherText = new byte[plaintext.Length];
        byte[] tag = new byte[TagSize];
        using var chacha = new ChaCha20Poly1305(key);
        chacha.Encrypt(nonce, plaintext, cipherText, tag);
        return (cipherText, tag);
    }

    private static byte[] DecryptCore(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> cipherText,
        ReadOnlySpan<byte> tag)
    {
        ValidateSymmetricParameters(key, nonce);
        if (tag.Length != TagSize)
        {
            throw new CryptographicException($"Tag must be {TagSize} bytes.");
        }

        if (!ChaCha20Poly1305.IsSupported)
        {
            byte[] keyArray = key.ToArray();
            byte[] nonceArray = nonce.ToArray();
            byte[] cipherTextArray = cipherText.ToArray();
            byte[] tagArray = tag.ToArray();
            try
            {
                return ManagedChaCha20Poly1305.Decrypt(keyArray, nonceArray, cipherTextArray, tagArray);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(keyArray);
                CryptographicOperations.ZeroMemory(nonceArray);
                CryptographicOperations.ZeroMemory(cipherTextArray);
                CryptographicOperations.ZeroMemory(tagArray);
            }
        }

        byte[] text = new byte[cipherText.Length];
        using var chacha = new ChaCha20Poly1305(key);
        chacha.Decrypt(nonce, cipherText, tag, text);
        return text;
    }

    private static void ValidateSymmetricParameters(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce)
    {
        if (key.Length != KeySize)
        {
            throw new ArgumentException($"Key must be {KeySize} bytes.", nameof(key));
        }

        if (nonce.Length != NonceSize)
        {
            throw new ArgumentException($"Nonce must be {NonceSize} bytes.", nameof(nonce));
        }
    }

    private byte[] DeriveLegacySharedSecret(ReadOnlySpan<byte> otherPublicKey)
    {
        if (_legacyEcdh is null)
        {
            throw new CryptographicException("Peer uses a legacy ECDH key, but no legacy private key is loaded.");
        }

        using ECDiffieHellman peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(otherPublicKey, out int bytesRead);
        if (bytesRead != otherPublicKey.Length)
        {
            throw new CryptographicException("Legacy ECDH public key contains trailing data.");
        }

        byte[] rawSecret = _legacyEcdh.DeriveKeyMaterial(peer.PublicKey);
        try
        {
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, rawSecret, KeySize, null, null);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawSecret);
        }
    }

    private static byte[] DecodePublicKey(string publicKeyBase64)
    {
        if (string.IsNullOrWhiteSpace(publicKeyBase64))
        {
            throw new CryptographicException("Peer public key is empty.");
        }

        try
        {
            return Convert.FromBase64String(publicKeyBase64);
        }
        catch (FormatException ex)
        {
            throw new CryptographicException("Peer public key is not valid base64.", ex);
        }
    }

    private void LoadPackedPrivateKey(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < PrivateKeyHeaderSize)
        {
            throw new CryptographicException("Packed private key is truncated.");
        }

        byte flags = blob[PrivateKeyFlagsOffset];
        if ((flags & ~(HasLegacyPrivateKeyFlag | PendingPublicKeyUploadFlag)) != 0)
        {
            throw new CryptographicException("Packed private key has unknown flags.");
        }

        bool hasLegacyKey = (flags & HasLegacyPrivateKeyFlag) != 0;
        bool needsPublicKeyUpload = (flags & PendingPublicKeyUploadFlag) != 0;
        ReadOnlySpan<byte> legacyBlob = blob.Slice(PrivateKeyHeaderSize);
        if (hasLegacyKey && legacyBlob.IsEmpty)
        {
            throw new CryptographicException("Packed private key is missing the legacy ECDH key.");
        }

        if (!hasLegacyKey && !legacyBlob.IsEmpty)
        {
            throw new CryptographicException("Packed private key has unexpected trailing data.");
        }

        XWing replacement = XWing.ImportPrivateKey(blob.Slice(PrivateKeySeedOffset, XWing.PrivateKeySize));
        ECDiffieHellman? legacyKey = null;
        try
        {
            if (hasLegacyKey)
            {
                legacyKey = ECDiffieHellman.Create();
                legacyKey.ImportECPrivateKey(legacyBlob, out int bytesRead);
                if (bytesRead != legacyBlob.Length)
                {
                    throw new CryptographicException("Legacy ECDH private key contains trailing data.");
                }
            }

            _legacyEcdh?.Dispose();
            _xwing?.Dispose();
            _legacyEcdh = legacyKey;
            _xwing = replacement;
            NeedsPublicKeyUpload = needsPublicKeyUpload;
        }
        catch
        {
            replacement.Dispose();
            legacyKey?.Dispose();
            throw;
        }
    }

    private void LoadLegacyPrivateKey(ReadOnlySpan<byte> legacyBlob)
    {
        if (legacyBlob.IsEmpty)
        {
            throw new CryptographicException("Legacy ECDH private key is empty.");
        }

        ECDiffieHellman legacyKey = ECDiffieHellman.Create();
        XWing? replacement = null;
        try
        {
            legacyKey.ImportECPrivateKey(legacyBlob, out int bytesRead);
            if (bytesRead != legacyBlob.Length)
            {
                throw new CryptographicException("Legacy ECDH private key contains trailing data.");
            }

            replacement = XWing.GenerateKey();

            _legacyEcdh?.Dispose();
            _xwing?.Dispose();
            _legacyEcdh = legacyKey;
            _xwing = replacement;
            NeedsPublicKeyUpload = true;
        }
        catch
        {
            replacement?.Dispose();
            legacyKey.Dispose();
            throw;
        }
    }

    private void ReplaceXWing(XWing? replacement)
    {
        _xwing?.Dispose();
        _xwing = replacement;
    }
}

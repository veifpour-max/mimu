using System.Security.Cryptography;

namespace LocalMimu.Models;

// XWing написан по последнему драфту через ТЗ от ИИ с четкими запретами что можно использовать что нельзя. Уж простите за большое использование ии в написании сложной логики - проверяю как могу
// Проверен XUnit тестами
public class XWing : IDisposable
{
    internal const int PrivateKeySize = 32;
    internal const int PublicKeySize = 1216;
    internal const int CiphertextSize = 1120;
    internal const int SharedSecretSize = 32;

    private const int MlKemPublicKeySize = MlKem768.PublicKeySize;
    private const int MlKemCiphertextSize = MlKem768.CiphertextSize;
    private const int MlKemPrivateKeySize = MlKem768.PrivateKeySize;
    private const int X25519KeySize = 32;
    private const int MlKemExpandedSeedSize = 64;
    private const int ExpandedKeySize = MlKemExpandedSeedSize + X25519KeySize;

    private static ReadOnlySpan<byte> Label => [0x5C, 0x2E, 0x2F, 0x2F, 0x5E, 0x5C];

    internal static bool IsSupported => X25519DiffieHellman.IsSupported;

    private readonly X25519DiffieHellman _x25519;
    private readonly byte[] _privateKey;
    private readonly byte[] _publicKey;
    private readonly MLKem? _mlKem;
    private readonly byte[]? _mlKemPrivateKey;
    private bool _disposed;

    private XWing(
        byte[] privateKey,
        byte[] publicKey,
        MLKem? mlKem,
        byte[]? mlKemPrivateKey,
        X25519DiffieHellman x25519)
    {
        _privateKey = privateKey;
        _publicKey = publicKey;
        _mlKem = mlKem;
        _mlKemPrivateKey = mlKemPrivateKey;
        _x25519 = x25519;
    }

    public static XWing GenerateKey()
    {
        ThrowIfNotSupported();
        Span<byte> seed = stackalloc byte[PrivateKeySize];
        try
        {
            RandomNumberGenerator.Fill(seed);
            return ImportPrivateKey(seed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    public static XWing ImportPrivateKey(ReadOnlySpan<byte> privateKey)
    {
        if (privateKey.Length != PrivateKeySize)
        {
            throw new ArgumentException($"X-Wing private key must be {PrivateKeySize} bytes.", nameof(privateKey));
        }

        ThrowIfNotSupported();
        Span<byte> expanded = stackalloc byte[ExpandedKeySize];
        MLKem? mlKem = null;
        byte[]? mlKemPrivateKey = null;
        byte[]? publicKey = null;
        byte[]? storedPrivateKey = null;
        X25519DiffieHellman? x25519 = null;
        try
        {
            ExpandSeed(privateKey, expanded);
            publicKey = new byte[PublicKeySize];

            if (MLKem.IsSupported)
            {
                mlKem = MLKem.ImportPrivateSeed(MLKemAlgorithm.MLKem768, expanded[..MlKemExpandedSeedSize]);
                mlKem.ExportEncapsulationKey(publicKey.AsSpan(0, MlKemPublicKeySize));
            }
            else
            {
                mlKemPrivateKey = new byte[MlKemPrivateKeySize];
                MlKem768.GenerateKeyPair(
                    expanded[..32],
                    expanded[32..MlKemExpandedSeedSize],
                    publicKey.AsSpan(0, MlKemPublicKeySize),
                    mlKemPrivateKey);
            }

            x25519 = X25519DiffieHellman.ImportPrivateKey(expanded[MlKemExpandedSeedSize..]);
            x25519.ExportPublicKey(publicKey.AsSpan(MlKemPublicKeySize, X25519KeySize));

            storedPrivateKey = new byte[PrivateKeySize];
            privateKey.CopyTo(storedPrivateKey);

            return new XWing(storedPrivateKey, publicKey, mlKem, mlKemPrivateKey, x25519);
        }
        catch
        {
            mlKem?.Dispose();
            x25519?.Dispose();
            if (mlKemPrivateKey is not null)
            {
                CryptographicOperations.ZeroMemory(mlKemPrivateKey);
            }

            if (storedPrivateKey is not null)
            {
                CryptographicOperations.ZeroMemory(storedPrivateKey);
            }

            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expanded);
        }
    }

    public void ExportPrivateKey(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (destination.Length != PrivateKeySize)
        {
            throw new ArgumentException($"X-Wing private key must be {PrivateKeySize} bytes.", nameof(destination));
        }

        _privateKey.CopyTo(destination);
    }

    public void ExportPublicKey(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (destination.Length != PublicKeySize)
        {
            throw new ArgumentException($"X-Wing public key must be {PublicKeySize} bytes.", nameof(destination));
        }

        _publicKey.CopyTo(destination);
    }

    public static void Encapsulate(ReadOnlySpan<byte> publicKey, Span<byte> ciphertext, Span<byte> sharedSecret)
    {
        if (publicKey.Length != PublicKeySize)
        {
            throw new ArgumentException($"X-Wing public key must be {PublicKeySize} bytes.", nameof(publicKey));
        }

        if (ciphertext.Length != CiphertextSize)
        {
            throw new ArgumentException($"X-Wing ciphertext must be {CiphertextSize} bytes.", nameof(ciphertext));
        }

        if (sharedSecret.Length != SharedSecretSize)
        {
            throw new ArgumentException($"X-Wing shared secret must be {SharedSecretSize} bytes.", nameof(sharedSecret));
        }

        ThrowIfNotSupported();
        Span<byte> mlKemSecret = stackalloc byte[SharedSecretSize];
        Span<byte> x25519Secret = stackalloc byte[SharedSecretSize];
        Span<byte> ephemeralPublicKey = stackalloc byte[X25519KeySize];
        try
        {
            if (MLKem.IsSupported)
            {
                using MLKem mlKem = MLKem.ImportEncapsulationKey(
                    MLKemAlgorithm.MLKem768,
                    publicKey[..MlKemPublicKeySize]);
                mlKem.Encapsulate(ciphertext[..MlKemCiphertextSize], mlKemSecret);
            }
            else
            {
                MlKem768.Encapsulate(
                    publicKey[..MlKemPublicKeySize],
                    ciphertext[..MlKemCiphertextSize],
                    mlKemSecret);
            }

            using X25519DiffieHellman ephemeral = X25519DiffieHellman.GenerateKey();
            ephemeral.ExportPublicKey(ephemeralPublicKey);
            ephemeral.DeriveRawSecretAgreement(publicKey.Slice(MlKemPublicKeySize, X25519KeySize), x25519Secret);

            ephemeralPublicKey.CopyTo(ciphertext.Slice(MlKemCiphertextSize, X25519KeySize));
            Combine(
                mlKemSecret,
                x25519Secret,
                ephemeralPublicKey,
                publicKey.Slice(MlKemPublicKeySize, X25519KeySize),
                sharedSecret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(mlKemSecret);
            CryptographicOperations.ZeroMemory(x25519Secret);
            CryptographicOperations.ZeroMemory(ephemeralPublicKey);
        }
    }

    public void Decapsulate(ReadOnlySpan<byte> ciphertext, Span<byte> sharedSecret)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (ciphertext.Length != CiphertextSize)
        {
            throw new ArgumentException($"X-Wing ciphertext must be {CiphertextSize} bytes.", nameof(ciphertext));
        }

        if (sharedSecret.Length != SharedSecretSize)
        {
            throw new ArgumentException($"X-Wing shared secret must be {SharedSecretSize} bytes.", nameof(sharedSecret));
        }

        Span<byte> mlKemSecret = stackalloc byte[SharedSecretSize];
        Span<byte> x25519Secret = stackalloc byte[SharedSecretSize];
        try
        {
            if (_mlKem is not null)
            {
                _mlKem.Decapsulate(ciphertext[..MlKemCiphertextSize], mlKemSecret);
            }
            else
            {
                MlKem768.Decapsulate(
                    _mlKemPrivateKey!,
                    ciphertext[..MlKemCiphertextSize],
                    mlKemSecret);
            }

            _x25519.DeriveRawSecretAgreement(ciphertext.Slice(MlKemCiphertextSize, X25519KeySize), x25519Secret);
            Combine(
                mlKemSecret,
                x25519Secret,
                ciphertext.Slice(MlKemCiphertextSize, X25519KeySize),
                _publicKey.AsSpan(MlKemPublicKeySize, X25519KeySize),
                sharedSecret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(mlKemSecret);
            CryptographicOperations.ZeroMemory(x25519Secret);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        CryptographicOperations.ZeroMemory(_privateKey);
        if (_mlKemPrivateKey is not null)
        {
            CryptographicOperations.ZeroMemory(_mlKemPrivateKey);
        }

        _mlKem?.Dispose();
        _x25519.Dispose();
        _disposed = true;
    }

    private static void ThrowIfNotSupported()
    {
        if (!IsSupported)
        {
            throw new PlatformNotSupportedException("X-Wing requires X25519 support.");
        }
    }

    private static void ExpandSeed(ReadOnlySpan<byte> seed, Span<byte> expanded)
    {
        if (Shake256.IsSupported)
        {
            Shake256.HashData(seed, expanded);
        }
        else
        {
            Keccak.Shake256(seed, expanded);
        }
    }

    private static void Combine(
        ReadOnlySpan<byte> mlKemSecret,
        ReadOnlySpan<byte> x25519Secret,
        ReadOnlySpan<byte> ephemeralPublicKey,
        ReadOnlySpan<byte> recipientPublicKey,
        Span<byte> sharedSecret)
    {
        Span<byte> input = stackalloc byte[SharedSecretSize * 4 + Label.Length];
        try
        {
            mlKemSecret.CopyTo(input);
            x25519Secret.CopyTo(input.Slice(SharedSecretSize));
            ephemeralPublicKey.CopyTo(input.Slice(SharedSecretSize * 2));
            recipientPublicKey.CopyTo(input.Slice(SharedSecretSize * 3));
            Label.CopyTo(input.Slice(SharedSecretSize * 4));
            if (SHA3_256.IsSupported)
            {
                SHA3_256.HashData(input, sharedSecret);
            }
            else
            {
                Keccak.Sha3_256(input, sharedSecret);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
        }
    }
}

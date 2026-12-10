using System;
using System.Security.Cryptography;

// Данный элемент Managed MLKEM был взят из реализации ML-KEM-768 по FIPS 203, переведен ИИ в понятное рабочее ТЗ, написан мной, исправлен ИИ.
// Проверен XUnit тестами

namespace LocalMimu.Models;

internal static class MlKem768
{
    internal const int SharedSecretSize = 32;
    internal const int PublicKeySize = 1184;
    internal const int PrivateKeySize = 2400;
    internal const int CiphertextSize = 1088;
    internal const int SeedSize = 64;

    private const int N = 256;
    private const int Q = 3329;
    private const int K = 3;
    private const int PolyBytes12 = 384;
    private const int PolyBytes10 = 320;
    private const int PolyBytes4 = 128;
    private const int PolyBytes1 = 32;
    private const int HalfQ = (Q + 1) / 2;
    private const int InverseNttScale = 3303;

    private static readonly int[] Zetas = BuildZetas();
    private static readonly int[] Gammas = BuildGammas();

    public static void GenerateKeyPair(
        ReadOnlySpan<byte> d,
        ReadOnlySpan<byte> z,
        Span<byte> publicKey,
        Span<byte> privateKey)
    {
        if (d.Length != 32)
        {
            throw new ArgumentException("ML-KEM seed d must be 32 bytes.", nameof(d));
        }

        if (z.Length != 32)
        {
            throw new ArgumentException("ML-KEM seed z must be 32 bytes.", nameof(z));
        }

        if (publicKey.Length != PublicKeySize)
        {
            throw new ArgumentException($"ML-KEM public key must be {PublicKeySize} bytes.", nameof(publicKey));
        }

        if (privateKey.Length != PrivateKeySize)
        {
            throw new ArgumentException($"ML-KEM private key must be {PrivateKeySize} bytes.", nameof(privateKey));
        }

        Span<byte> seedInput = stackalloc byte[33];
        Span<byte> seedOutput = stackalloc byte[64];
        Span<byte> publicKeyHash = stackalloc byte[32];
        int[][]? s = null;
        int[][]? e = null;

        try
        {
            d.CopyTo(seedInput);
            seedInput[32] = K;
            Keccak.Sha3_512(seedInput, seedOutput);

            ReadOnlySpan<byte> rho = seedOutput[..32];
            ReadOnlySpan<byte> sigma = seedOutput[32..];

            int[][][] a = new int[K][][];
            for (int i = 0; i < K; i++)
            {
                a[i] = new int[K][];
                for (int j = 0; j < K; j++)
                {
                    a[i][j] = SampleNtt(rho, (byte)j, (byte)i);
                }
            }

            s = new int[K][];
            e = new int[K][];
            int nonce = 0;

            for (int i = 0; i < K; i++)
            {
                s[i] = SamplePolyCbd(sigma, (byte)nonce++);
                Ntt(s[i]);
            }

            for (int i = 0; i < K; i++)
            {
                e[i] = SamplePolyCbd(sigma, (byte)nonce++);
                Ntt(e[i]);
            }

            for (int i = 0; i < K; i++)
            {
                int[] t = new int[N];
                Array.Copy(e[i], t, N);
                for (int j = 0; j < K; j++)
                {
                    NttMultiplyAdd(t, a[i][j], s[j]);
                }

                Encode12(t, publicKey.Slice(PolyBytes12 * i, PolyBytes12));
                Zero(t);
            }

            rho.CopyTo(publicKey[(PolyBytes12 * K)..]);

            for (int i = 0; i < K; i++)
            {
                Encode12(s[i], privateKey.Slice(PolyBytes12 * i, PolyBytes12));
            }

            publicKey.CopyTo(privateKey[(PolyBytes12 * K)..]);
            Keccak.Sha3_256(publicKey, publicKeyHash);
            publicKeyHash.CopyTo(privateKey[(PolyBytes12 * K + PublicKeySize)..]);
            z.CopyTo(privateKey[(PolyBytes12 * K + PublicKeySize + 32)..]);
        }
        finally
        {
            Zero(s);
            Zero(e);
            CryptographicOperations.ZeroMemory(seedInput);
            CryptographicOperations.ZeroMemory(seedOutput);
            CryptographicOperations.ZeroMemory(publicKeyHash);
        }
    }

    public static void Encapsulate(ReadOnlySpan<byte> publicKey, Span<byte> ciphertext, Span<byte> sharedSecret)
    {
        Span<byte> message = stackalloc byte[32];
        try
        {
            RandomNumberGenerator.Fill(message);
            EncapsulateDeterministic(publicKey, message, ciphertext, sharedSecret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(message);
        }
    }

    public static void EncapsulateDeterministic(
        ReadOnlySpan<byte> publicKey,
        ReadOnlySpan<byte> message,
        Span<byte> ciphertext,
        Span<byte> sharedSecret)
    {
        if (publicKey.Length != PublicKeySize)
        {
            throw new ArgumentException($"ML-KEM public key must be {PublicKeySize} bytes.", nameof(publicKey));
        }

        if (message.Length != 32)
        {
            throw new ArgumentException("ML-KEM message must be 32 bytes.", nameof(message));
        }

        if (ciphertext.Length != CiphertextSize)
        {
            throw new ArgumentException($"ML-KEM ciphertext must be {CiphertextSize} bytes.", nameof(ciphertext));
        }

        if (sharedSecret.Length != SharedSecretSize)
        {
            throw new ArgumentException($"ML-KEM shared secret must be {SharedSecretSize} bytes.", nameof(sharedSecret));
        }

        Span<byte> publicKeyHash = stackalloc byte[32];
        Span<byte> hashInput = stackalloc byte[64];
        Span<byte> hashOutput = stackalloc byte[64];

        try
        {
            Keccak.Sha3_256(publicKey, publicKeyHash);
            message.CopyTo(hashInput[..32]);
            publicKeyHash.CopyTo(hashInput[32..]);
            Keccak.Sha3_512(hashInput, hashOutput);

            ReadOnlySpan<byte> sharedKey = hashOutput[..32];
            ReadOnlySpan<byte> randomness = hashOutput[32..];
            EncryptInternal(publicKey, message, randomness, ciphertext);
            sharedKey.CopyTo(sharedSecret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(publicKeyHash);
            CryptographicOperations.ZeroMemory(hashInput);
            CryptographicOperations.ZeroMemory(hashOutput);
        }
    }

    public static void Decapsulate(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> ciphertext, Span<byte> sharedSecret)
    {
        if (privateKey.Length != PrivateKeySize)
        {
            throw new ArgumentException($"ML-KEM private key must be {PrivateKeySize} bytes.", nameof(privateKey));
        }

        if (ciphertext.Length != CiphertextSize)
        {
            throw new ArgumentException($"ML-KEM ciphertext must be {CiphertextSize} bytes.", nameof(ciphertext));
        }

        if (sharedSecret.Length != SharedSecretSize)
        {
            throw new ArgumentException($"ML-KEM shared secret must be {SharedSecretSize} bytes.", nameof(sharedSecret));
        }

        ReadOnlySpan<byte> privateKeySeed = privateKey[..(PolyBytes12 * K)];
        ReadOnlySpan<byte> publicKey = privateKey.Slice(PolyBytes12 * K, PublicKeySize);
        ReadOnlySpan<byte> publicKeyHash = privateKey.Slice(PolyBytes12 * K + PublicKeySize, 32);
        ReadOnlySpan<byte> rejectionSeed = privateKey.Slice(PolyBytes12 * K + PublicKeySize + 32, 32);

        Span<byte> computedHash = stackalloc byte[32];
        Span<byte> message = stackalloc byte[32];
        Span<byte> hashInput = stackalloc byte[64];
        Span<byte> hashOutput = stackalloc byte[64];
        Span<byte> rejectionSecret = stackalloc byte[32];
        Span<byte> candidateCiphertext = stackalloc byte[CiphertextSize];

        try
        {
            Keccak.Sha3_256(publicKey, computedHash);
            if (!CryptographicOperations.FixedTimeEquals(computedHash, publicKeyHash))
            {
                throw new CryptographicException("ML-KEM private key hash is invalid.");
            }

            DecryptInternal(privateKeySeed, ciphertext, message);

            message.CopyTo(hashInput[..32]);
            publicKeyHash.CopyTo(hashInput[32..]);
            Keccak.Sha3_512(hashInput, hashOutput);

            var rejectionSponge = new Keccak.Sponge(Keccak.Shake256Rate, Keccak.ShakeDomain);
            try
            {
                rejectionSponge.Absorb(rejectionSeed);
                rejectionSponge.Absorb(ciphertext);
                rejectionSponge.FinalizeAbsorb();
                rejectionSponge.Squeeze(rejectionSecret);
            }
            finally
            {
                rejectionSponge.Clear();
            }

            EncryptInternal(publicKey, message, hashOutput[32..], candidateCiphertext);

            if (CryptographicOperations.FixedTimeEquals(ciphertext, candidateCiphertext))
            {
                hashOutput[..32].CopyTo(sharedSecret);
            }
            else
            {
                rejectionSecret.CopyTo(sharedSecret);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(computedHash);
            CryptographicOperations.ZeroMemory(message);
            CryptographicOperations.ZeroMemory(hashInput);
            CryptographicOperations.ZeroMemory(hashOutput);
            CryptographicOperations.ZeroMemory(rejectionSecret);
            CryptographicOperations.ZeroMemory(candidateCiphertext);
        }
    }

    private static void EncryptInternal(
        ReadOnlySpan<byte> publicKey,
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> randomness,
        Span<byte> ciphertext)
    {
        int[][]? tHat = null;
        int[][][]? transposed = null;
        int[][]? r = null;
        int[][]? e1 = null;
        int[]? e2 = null;
        int[]? vHat = null;
        int[]? v = null;
        int[]? mu = null;

        try
        {
            tHat = new int[K][];
            for (int i = 0; i < K; i++)
            {
                tHat[i] = Decode12Checked(publicKey.Slice(PolyBytes12 * i, PolyBytes12));
            }

            ReadOnlySpan<byte> rho = publicKey.Slice(PolyBytes12 * K, 32);
            transposed = new int[K][][];
            for (int i = 0; i < K; i++)
            {
                transposed[i] = new int[K][];
                for (int j = 0; j < K; j++)
                {
                    transposed[i][j] = SampleNtt(rho, (byte)i, (byte)j);
                }
            }

            r = new int[K][];
            e1 = new int[K][];
            int nonce = 0;

            for (int i = 0; i < K; i++)
            {
                r[i] = SamplePolyCbd(randomness, (byte)nonce++);
                Ntt(r[i]);
            }

            for (int i = 0; i < K; i++)
            {
                e1[i] = SamplePolyCbd(randomness, (byte)nonce++);
            }

            e2 = SamplePolyCbd(randomness, (byte)nonce);

            for (int i = 0; i < K; i++)
            {
                int[] uHat = new int[N];
                int[] u = new int[N];
                try
                {
                    for (int j = 0; j < K; j++)
                    {
                        NttMultiplyAdd(uHat, transposed[i][j], r[j]);
                    }

                    InverseNtt(uHat);
                    for (int n = 0; n < N; n++)
                    {
                        u[n] = Add(uHat[n], e1[i][n]);
                    }

                    Compress10(u, ciphertext.Slice(PolyBytes10 * i, PolyBytes10));
                }
                finally
                {
                    Zero(uHat);
                    Zero(u);
                }
            }

            vHat = new int[N];
            for (int i = 0; i < K; i++)
            {
                NttMultiplyAdd(vHat, tHat[i], r[i]);
            }

            InverseNtt(vHat);
            mu = Decompress1(message);
            v = new int[N];
            for (int n = 0; n < N; n++)
            {
                v[n] = Add(Add(vHat[n], e2[n]), mu[n]);
            }

            Compress4(v, ciphertext.Slice(PolyBytes10 * K, PolyBytes4));
        }
        finally
        {
            Zero(tHat);
            Zero(transposed);
            Zero(r);
            Zero(e1);
            Zero(e2);
            Zero(vHat);
            Zero(v);
            Zero(mu);
        }
    }

    private static void DecryptInternal(ReadOnlySpan<byte> privateKeySeed, ReadOnlySpan<byte> ciphertext, Span<byte> message)
    {
        int[][]? sHat = null;
        int[][]? u = null;
        int[]? v = null;
        int[]? w = null;

        try
        {
            sHat = new int[K][];
            for (int i = 0; i < K; i++)
            {
                sHat[i] = Decode12Checked(privateKeySeed.Slice(PolyBytes12 * i, PolyBytes12));
            }

            u = new int[K][];
            for (int i = 0; i < K; i++)
            {
                u[i] = Decode10Decompress(ciphertext.Slice(PolyBytes10 * i, PolyBytes10));
            }

            v = Decode4Decompress(ciphertext.Slice(PolyBytes10 * K, PolyBytes4));
            w = new int[N];

            for (int i = 0; i < K; i++)
            {
                int[] uHat = new int[N];
                try
                {
                    Array.Copy(u[i], uHat, N);
                    Ntt(uHat);
                    NttMultiplyAdd(w, sHat[i], uHat);
                }
                finally
                {
                    Zero(uHat);
                }
            }

            InverseNtt(w);
            for (int n = 0; n < N; n++)
            {
                w[n] = Sub(v[n], w[n]);
            }

            Compress1(w, message);
        }
        finally
        {
            Zero(sHat);
            Zero(u);
            Zero(v);
            Zero(w);
        }
    }

    private static int[] SamplePolyCbd(ReadOnlySpan<byte> sigma, byte nonce)
    {
        Span<byte> input = stackalloc byte[33];
        Span<byte> output = stackalloc byte[128];
        try
        {
            sigma.CopyTo(input);
            input[32] = nonce;
            Keccak.Shake256(input, output);

            int[] polynomial = new int[N];
            for (int i = 0; i < N; i += 2)
            {
                byte value = output[i / 2];
                int b0 = value & 1;
                int b1 = (value >> 1) & 1;
                int b2 = (value >> 2) & 1;
                int b3 = (value >> 3) & 1;
                int b4 = (value >> 4) & 1;
                int b5 = (value >> 5) & 1;
                int b6 = (value >> 6) & 1;
                int b7 = (value >> 7) & 1;
                polynomial[i] = Sub(b0 + b1, b2 + b3);
                polynomial[i + 1] = Sub(b4 + b5, b6 + b7);
            }

            return polynomial;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
            CryptographicOperations.ZeroMemory(output);
        }
    }

    private static int[] SampleNtt(ReadOnlySpan<byte> rho, byte firstIndex, byte secondIndex)
    {
        Span<byte> seed = stackalloc byte[34];
        Span<byte> block = stackalloc byte[Keccak.Shake128Rate];
        var sponge = new Keccak.Sponge(Keccak.Shake128Rate, Keccak.ShakeDomain);
        try
        {
            rho.CopyTo(seed);
            seed[32] = firstIndex;
            seed[33] = secondIndex;
            sponge.Absorb(seed);
            sponge.FinalizeAbsorb();

            int[] polynomial = new int[N];
            int coefficient = 0;
            while (coefficient < N)
            {
                sponge.Squeeze(block);
                for (int offset = 0; offset + 3 <= block.Length && coefficient < N; offset += 3)
                {
                    int d1 = block[offset] | ((block[offset + 1] & 0x0F) << 8);
                    int d2 = (block[offset + 1] >> 4) | (block[offset + 2] << 4);

                    if (d1 < Q)
                    {
                        polynomial[coefficient++] = d1;
                    }

                    if (d2 < Q && coefficient < N)
                    {
                        polynomial[coefficient++] = d2;
                    }
                }
            }

            return polynomial;
        }
        finally
        {
            sponge.Clear();
            CryptographicOperations.ZeroMemory(seed);
            CryptographicOperations.ZeroMemory(block);
        }
    }

    private static int[] Decode12Checked(ReadOnlySpan<byte> input)
    {
        if (input.Length != PolyBytes12)
        {
            throw new ArgumentException("ML-KEM polynomial encoding must be 384 bytes.", nameof(input));
        }

        int[] polynomial = new int[N];
        for (int i = 0; i < N; i += 2)
        {
            int value = input[0] | (input[1] << 8) | (input[2] << 16);
            int first = value & 0x0FFF;
            int second = value >> 12;

            if (first >= Q || second >= Q)
            {
                throw new CryptographicException("ML-KEM polynomial encoding contains an invalid coefficient.");
            }

            polynomial[i] = first;
            polynomial[i + 1] = second;
            input = input[3..];
        }

        return polynomial;
    }

    private static void Encode12(ReadOnlySpan<int> polynomial, Span<byte> output)
    {
        for (int i = 0; i < N; i += 2)
        {
            int value = polynomial[i] | (polynomial[i + 1] << 12);
            output[0] = (byte)value;
            output[1] = (byte)(value >> 8);
            output[2] = (byte)(value >> 16);
            output = output[3..];
        }
    }

    private static int[] Decode10Decompress(ReadOnlySpan<byte> input)
    {
        int[] polynomial = new int[N];
        for (int i = 0; i < N; i += 4)
        {
            ulong value = (ulong)input[0]
                | ((ulong)input[1] << 8)
                | ((ulong)input[2] << 16)
                | ((ulong)input[3] << 24)
                | ((ulong)input[4] << 32);

            polynomial[i] = Decompress((int)(value & 0x3FF), 10);
            polynomial[i + 1] = Decompress((int)((value >> 10) & 0x3FF), 10);
            polynomial[i + 2] = Decompress((int)((value >> 20) & 0x3FF), 10);
            polynomial[i + 3] = Decompress((int)((value >> 30) & 0x3FF), 10);
            input = input[5..];
        }

        return polynomial;
    }

    private static void Compress10(ReadOnlySpan<int> polynomial, Span<byte> output)
    {
        for (int i = 0; i < N; i += 4)
        {
            ulong value = (ulong)(uint)Compress(polynomial[i], 10)
                | ((ulong)(uint)Compress(polynomial[i + 1], 10) << 10)
                | ((ulong)(uint)Compress(polynomial[i + 2], 10) << 20)
                | ((ulong)(uint)Compress(polynomial[i + 3], 10) << 30);

            output[0] = (byte)value;
            output[1] = (byte)(value >> 8);
            output[2] = (byte)(value >> 16);
            output[3] = (byte)(value >> 24);
            output[4] = (byte)(value >> 32);
            output = output[5..];
        }
    }

    private static int[] Decode4Decompress(ReadOnlySpan<byte> input)
    {
        int[] polynomial = new int[N];
        for (int i = 0; i < N; i += 2)
        {
            byte value = input[i / 2];
            polynomial[i] = Decompress(value & 0x0F, 4);
            polynomial[i + 1] = Decompress(value >> 4, 4);
        }

        return polynomial;
    }

    private static void Compress4(ReadOnlySpan<int> polynomial, Span<byte> output)
    {
        for (int i = 0; i < N; i += 2)
        {
            output[i / 2] = (byte)(Compress(polynomial[i], 4) | (Compress(polynomial[i + 1], 4) << 4));
        }
    }

    private static int[] Decompress1(ReadOnlySpan<byte> message)
    {
        int[] polynomial = new int[N];
        for (int i = 0; i < N; i++)
        {
            polynomial[i] = ((message[i / 8] >> (i % 8)) & 1) * HalfQ;
        }

        return polynomial;
    }

    private static void Compress1(ReadOnlySpan<int> polynomial, Span<byte> output)
    {
        output[..PolyBytes1].Clear();
        for (int i = 0; i < N; i++)
        {
            output[i / 8] |= (byte)(Compress(polynomial[i], 1) << (i % 8));
        }
    }

    private static int Compress(int value, int bits)
    {
        int dividend = value << bits;
        int quotient = dividend / Q;
        int remainder = dividend - quotient * Q;
        if (remainder * 2 >= Q)
        {
            quotient++;
        }

        return quotient & ((1 << bits) - 1);
    }

    private static int Decompress(int value, int bits)
    {
        return (value * Q + (1 << (bits - 1))) >> bits;
    }

    private static void Ntt(Span<int> polynomial)
    {
        int k = 1;
        for (int length = 128; length >= 2; length >>= 1)
        {
            for (int start = 0; start < N; start += length * 2)
            {
                int zeta = Zetas[k++];
                for (int j = start; j < start + length; j++)
                {
                    int t = (int)((long)zeta * polynomial[j + length] % Q);
                    polynomial[j + length] = Sub(polynomial[j], t);
                    polynomial[j] = Add(polynomial[j], t);
                }
            }
        }
    }

    private static void InverseNtt(Span<int> polynomial)
    {
        int k = 127;
        for (int length = 2; length < 128; length <<= 1)
        {
            for (int start = 0; start < N; start += length * 2)
            {
                int zeta = Zetas[k--];
                for (int j = start; j < start + length; j++)
                {
                    int first = polynomial[j];
                    int second = polynomial[j + length];
                    polynomial[j] = Add(first, second);
                    polynomial[j + length] = Mul(Sub(second, first), zeta);
                }
            }
        }

        int zetaScaled = (int)((long)Zetas[1] * InverseNttScale % Q);
        for (int i = 0; i < 128; i++)
        {
            int first = polynomial[i];
            int second = polynomial[i + 128];
            polynomial[i] = (int)((long)Add(first, second) * InverseNttScale % Q);
            polynomial[i + 128] = Mul(Sub(second, first), zetaScaled);
        }
    }

    private static void NttMultiplyAdd(Span<int> destination, ReadOnlySpan<int> first, ReadOnlySpan<int> second)
    {
        for (int i = 0; i < N; i += 2)
        {
            int a0 = first[i];
            int a1 = first[i + 1];
            int b0 = second[i];
            int b1 = second[i + 1];

            long even = (long)destination[i] + (long)a0 * b0 + (long)Mul(a1, b1) * Gammas[i / 2];
            long odd = (long)destination[i + 1] + (long)a0 * b1 + (long)a1 * b0;

            destination[i] = (int)(even % Q);
            destination[i + 1] = (int)(odd % Q);
        }
    }

    private static int Add(int first, int second)
    {
        int sum = first + second;
        return sum >= Q ? sum - Q : sum;
    }

    private static int Sub(int first, int second)
    {
        int difference = first - second;
        return difference < 0 ? difference + Q : difference;
    }

    private static int Mul(int first, int second)
    {
        return (int)((long)first * second % Q);
    }

    private static int[] BuildZetas()
    {
        int[] zetas = new int[128];
        for (int i = 0; i < zetas.Length; i++)
        {
            zetas[i] = ModPow(17, ReverseBits7(i), Q);
        }

        return zetas;
    }

    private static int[] BuildGammas()
    {
        int[] gammas = new int[128];
        for (int i = 0; i < gammas.Length; i++)
        {
            gammas[i] = ModPow(17, 2 * ReverseBits7(i) + 1, Q);
        }

        return gammas;
    }

    private static int ReverseBits7(int value)
    {
        int result = 0;
        for (int i = 0; i < 7; i++)
        {
            result = (result << 1) | (value & 1);
            value >>= 1;
        }

        return result;
    }

    private static int ModPow(int value, int exponent, int modulus)
    {
        long result = 1;
        long factor = value;
        while (exponent > 0)
        {
            if ((exponent & 1) != 0)
            {
                result = result * factor % modulus;
            }

            factor = factor * factor % modulus;
            exponent >>= 1;
        }

        return (int)result;
    }

    private static void Zero(int[]? polynomial)
    {
        if (polynomial is not null)
        {
            Array.Clear(polynomial);
        }
    }

    private static void Zero(int[][]? polynomials)
    {
        if (polynomials is null)
        {
            return;
        }

        foreach (int[]? polynomial in polynomials)
        {
            Zero(polynomial);
        }
    }

    private static void Zero(int[][][]? polynomials)
    {
        if (polynomials is null)
        {
            return;
        }

        foreach (int[][]? row in polynomials)
        {
            Zero(row);
        }
    }
}

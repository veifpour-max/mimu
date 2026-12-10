using System;

// Данный элемент Managed MLKEM был взят из реализации ML-KEM-768 по FIPS 203, переведен ИИ в понятное рабочее ТЗ, написан мной, исправлен и отредактирован ИИ.
// Проверен XUnit тестами

namespace LocalMimu.Models;

internal static class Keccak
{
    internal const int Sha3_256Rate = 136;
    internal const int Sha3_512Rate = 72;
    internal const int Shake128Rate = 168;
    internal const int Shake256Rate = 136;

    private const byte Sha3Domain = 0x06;
    internal const byte ShakeDomain = 0x1F;

    private static readonly ulong[] RoundConstants =
    [
        0x0000000000000001UL, 0x0000000000008082UL, 0x800000000000808AUL, 0x8000000080008000UL,
        0x000000000000808BUL, 0x0000000080000001UL, 0x8000000080008081UL, 0x8000000000008009UL,
        0x000000000000008AUL, 0x0000000000000088UL, 0x0000000080008009UL, 0x000000008000000AUL,
        0x000000008000808BUL, 0x800000000000008BUL, 0x8000000000008089UL, 0x8000000000008003UL,
        0x8000000000008002UL, 0x8000000000000080UL, 0x000000000000800AUL, 0x800000008000000AUL,
        0x8000000080008081UL, 0x8000000000008080UL, 0x0000000080000001UL, 0x8000000080008008UL
    ];

    private static readonly int[] RotationOffsets =
    [
        1, 3, 6, 10, 15, 21, 28, 36, 45, 55, 2, 14,
        27, 41, 56, 8, 25, 43, 62, 18, 39, 61, 20, 44
    ];

    private static readonly int[] PiIndexes =
    [
        10, 7, 11, 17, 18, 3, 5, 16, 8, 21, 24, 4,
        15, 23, 19, 13, 12, 2, 20, 14, 22, 9, 6, 1
    ];

    public static void Sha3_256(ReadOnlySpan<byte> input, Span<byte> output)
    {
        if (output.Length != 32)
        {
            throw new ArgumentException("SHA3-256 output must be 32 bytes.", nameof(output));
        }

        Hash(Sha3_256Rate, Sha3Domain, input, output);
    }

    public static void Sha3_512(ReadOnlySpan<byte> input, Span<byte> output)
    {
        if (output.Length != 64)
        {
            throw new ArgumentException("SHA3-512 output must be 64 bytes.", nameof(output));
        }

        Hash(Sha3_512Rate, Sha3Domain, input, output);
    }

    public static void Shake128(ReadOnlySpan<byte> input, Span<byte> output)
    {
        Hash(Shake128Rate, ShakeDomain, input, output);
    }

    public static void Shake256(ReadOnlySpan<byte> input, Span<byte> output)
    {
        Hash(Shake256Rate, ShakeDomain, input, output);
    }

    private static void Hash(int rate, byte domain, ReadOnlySpan<byte> input, Span<byte> output)
    {
        var sponge = new Sponge(rate, domain);
        try
        {
            sponge.Absorb(input);
            sponge.FinalizeAbsorb();
            sponge.Squeeze(output);
        }
        finally
        {
            sponge.Clear();
        }
    }

    internal sealed class Sponge
    {
        private readonly ulong[] _state = new ulong[25];
        private readonly int _rate;
        private readonly byte _domain;
        private int _position;
        private bool _squeezing;

        public Sponge(int rate, byte domain)
        {
            if (rate <= 0 || rate >= 200)
            {
                throw new ArgumentOutOfRangeException(nameof(rate));
            }

            _rate = rate;
            _domain = domain;
        }

        public void Absorb(ReadOnlySpan<byte> input)
        {
            if (_squeezing)
            {
                throw new InvalidOperationException("Cannot absorb after squeezing.");
            }

            foreach (byte value in input)
            {
                _state[_position >> 3] ^= (ulong)value << ((_position & 7) * 8);
                _position++;
                if (_position == _rate)
                {
                    Permute(_state);
                    _position = 0;
                }
            }
        }

        public void FinalizeAbsorb()
        {
            if (_squeezing)
            {
                throw new InvalidOperationException("Absorb already finalized.");
            }

            _state[_position >> 3] ^= (ulong)_domain << ((_position & 7) * 8);
            ulong finalBit = 0x80UL << (((_rate - 1) & 7) * 8);
            _state[(_rate - 1) >> 3] ^= finalBit;
            Permute(_state);
            _position = 0;
            _squeezing = true;
        }

        public void Squeeze(Span<byte> output)
        {
            if (!_squeezing)
            {
                throw new InvalidOperationException("Squeeze requires finalized absorb.");
            }

            for (int i = 0; i < output.Length; i++)
            {
                output[i] = (byte)(_state[_position >> 3] >> ((_position & 7) * 8));
                _position++;
                if (_position == _rate)
                {
                    Permute(_state);
                    _position = 0;
                }
            }
        }

        public void Clear()
        {
            Array.Clear(_state);
        }
    }

    private static void Permute(ulong[] state)
    {
        Span<ulong> column = stackalloc ulong[5];

        for (int round = 0; round < 24; round++)
        {
            for (int x = 0; x < 5; x++)
            {
                column[x] = state[x] ^ state[x + 5] ^ state[x + 10] ^ state[x + 15] ^ state[x + 20];
            }

            for (int x = 0; x < 5; x++)
            {
                ulong d = column[(x + 4) % 5] ^ RotateLeft(column[(x + 1) % 5], 1);
                for (int y = 0; y < 25; y += 5)
                {
                    state[y + x] ^= d;
                }
            }

            ulong current = state[1];
            for (int t = 0; t < 24; t++)
            {
                int index = PiIndexes[t];
                ulong next = state[index];
                state[index] = RotateLeft(current, RotationOffsets[t]);
                current = next;
            }

            for (int y = 0; y < 25; y += 5)
            {
                for (int x = 0; x < 5; x++)
                {
                    column[x] = state[y + x];
                }

                for (int x = 0; x < 5; x++)
                {
                    state[y + x] = column[x] ^ (~column[(x + 1) % 5] & column[(x + 2) % 5]);
                }
            }

            state[0] ^= RoundConstants[round];
        }
    }

    private static ulong RotateLeft(ulong value, int offset)
    {
        return offset == 0 ? value : (value << offset) | (value >> (64 - offset));
    }
}

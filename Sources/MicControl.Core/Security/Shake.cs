using System.Buffers.Binary;
using System.Numerics;

namespace MicControl.Security;

/// <summary>
/// SHAKE128 and SHAKE256 (FIPS 202), which <see cref="MLDsa87"/> needs. .NET's own <c>Shake128</c>/<c>Shake256</c>
/// need Windows 11 or OpenSSL, and MicControl also runs on Windows 10. Hashes public data only, so it needs no
/// constant-time code. Absorb everything first, then squeeze.
/// </summary>
internal sealed class Shake
{
    private const int Rounds = 24;

    private static readonly ulong[] RoundConstants =
    [
        0x0000000000000001, 0x0000000000008082, 0x800000000000808A, 0x8000000080008000,
        0x000000000000808B, 0x0000000080000001, 0x8000000080008081, 0x8000000000008009,
        0x000000000000008A, 0x0000000000000088, 0x0000000080008009, 0x000000008000000A,
        0x000000008000808B, 0x800000000000008B, 0x8000000000008089, 0x8000000000008003,
        0x8000000000008002, 0x8000000000000080, 0x000000000000800A, 0x800000008000000A,
        0x8000000080008081, 0x8000000000008080, 0x0000000080000001, 0x8000000080008008,
    ];

    // Rotation of lane x + 5y, in the order of the combined rho and pi steps.
    private static readonly int[] Rotations = [1, 3, 6, 10, 15, 21, 28, 36, 45, 55, 2, 14, 27, 41, 56, 8, 25, 43, 62, 18, 39, 61, 20, 44];
    private static readonly int[] PiLanes = [10, 7, 11, 17, 18, 3, 5, 16, 8, 21, 24, 4, 15, 23, 19, 13, 12, 2, 20, 14, 22, 9, 6, 1];

    private readonly ulong[] state = new ulong[25];
    private readonly byte[] block;
    private int position;
    private bool squeezing;

    private Shake(int rate) => block = new byte[rate];

    /// <summary>SHAKE128: 168-byte rate.</summary>
    public static Shake Create128() => new(168);

    /// <summary>SHAKE256: 136-byte rate.</summary>
    public static Shake Create256() => new(136);

    public static byte[] Hash256(ReadOnlySpan<byte> data, int length)
    {
        var shake = Create256();
        shake.Absorb(data);
        var output = new byte[length];
        shake.Squeeze(output);
        return output;
    }

    public void Absorb(ReadOnlySpan<byte> data)
    {
        if (squeezing)
        {
            throw new InvalidOperationException("SHAKE can't absorb after squeezing.");
        }

        while (!data.IsEmpty)
        {
            var count = Math.Min(block.Length - position, data.Length);
            data[..count].CopyTo(block.AsSpan(position));
            position += count;
            data = data[count..];
            if (position == block.Length)
            {
                XorBlock();
                Permute();
                position = 0;
            }
        }
    }

    public void Squeeze(Span<byte> output)
    {
        if (!squeezing)
        {
            // SHAKE's domain bits 1111 and pad10*1.
            block.AsSpan(position).Clear();
            block[position] ^= 0x1F;
            block[^1] ^= 0x80;
            XorBlock();
            Permute();
            ExtractBlock();
            position = 0;
            squeezing = true;
        }

        while (!output.IsEmpty)
        {
            if (position == block.Length)
            {
                Permute();
                ExtractBlock();
                position = 0;
            }

            var count = Math.Min(block.Length - position, output.Length);
            block.AsSpan(position, count).CopyTo(output);
            position += count;
            output = output[count..];
        }
    }

    public byte SqueezeByte()
    {
        Span<byte> one = stackalloc byte[1];
        Squeeze(one);
        return one[0];
    }

    private void XorBlock()
    {
        for (var i = 0; i < block.Length / 8; i++)
        {
            state[i] ^= BinaryPrimitives.ReadUInt64LittleEndian(block.AsSpan(i * 8));
        }
    }

    private void ExtractBlock()
    {
        for (var i = 0; i < block.Length / 8; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(i * 8), state[i]);
        }
    }

    // Keccak-f[1600].
    private void Permute()
    {
        Span<ulong> c = stackalloc ulong[5];
        for (var round = 0; round < Rounds; round++)
        {
            // theta
            for (var x = 0; x < 5; x++)
            {
                c[x] = state[x] ^ state[x + 5] ^ state[x + 10] ^ state[x + 15] ^ state[x + 20];
            }

            for (var x = 0; x < 5; x++)
            {
                var d = c[(x + 4) % 5] ^ BitOperations.RotateLeft(c[(x + 1) % 5], 1);
                for (var y = 0; y < 25; y += 5)
                {
                    state[y + x] ^= d;
                }
            }

            // rho and pi
            var current = state[1];
            for (var i = 0; i < 24; i++)
            {
                var lane = PiLanes[i];
                var next = state[lane];
                state[lane] = BitOperations.RotateLeft(current, Rotations[i]);
                current = next;
            }

            // chi
            for (var y = 0; y < 25; y += 5)
            {
                for (var x = 0; x < 5; x++)
                {
                    c[x] = state[y + x];
                }

                for (var x = 0; x < 5; x++)
                {
                    state[y + x] = c[x] ^ (~c[(x + 1) % 5] & c[(x + 2) % 5]);
                }
            }

            // iota
            state[0] ^= RoundConstants[round];
        }
    }
}

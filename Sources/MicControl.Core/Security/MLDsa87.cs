namespace MicControl.Security;

/// <summary>
/// ML-DSA-87 signature verification (FIPS 204, Algorithm 3 ML-DSA.Verify, the "pure" variant with a context
/// string), the post-quantum signature that release checksums carry next to the Ed25519 one. .NET's own
/// <c>MLDsa</c> needs Windows 11 or OpenSSL 3.5, and MicControl also runs on Windows 10. Verify only: it handles
/// public data, so it needs no constant-time arithmetic. Signing stays with OpenSSL on the developer's PC
/// (<c>openssl pkeyutl -sign -rawin -pkeyopt context-string:…</c>), which holds the key.
/// </summary>
public static class MLDsa87
{
    public const string AlgorithmName = "ML-DSA-87";

    /// <summary>Raw public key: rho (32 bytes) and t1 (8 polynomials of 256 ten-bit coefficients).</summary>
    public const int PublicKeySize = 2592;

    public const int SignatureSize = 4627;

    private const int Q = 8380417;
    private const int D = 13;
    private const int K = 8;
    private const int L = 7;
    private const int Tau = 60;
    private const int Gamma1 = 1 << 19;
    private const int Gamma2 = (Q - 1) / 32;
    private const int Beta = Tau * 2;
    private const int Omega = 75;
    private const int CommitmentHashSize = 64;
    private const int N = 256;

    // Polynomial sizes in the encodings: t1 is 10 bits per coefficient, z 20 bits, w1 4 bits.
    private const int T1Bytes = N * 10 / 8;
    private const int ZBytes = N * 20 / 8;
    private const int W1Bytes = N * 4 / 8;

    // 256^-1 mod q, for the inverse NTT.
    private const long InverseN = 8347681;

    /// <summary>DER prefix of an ML-DSA-87 SubjectPublicKeyInfo (OID 2.16.840.1.101.3.4.3.19), as OpenSSL writes it.</summary>
    private static readonly byte[] SpkiPrefix = Convert.FromHexString("30820A32300B060960864801650304031303820A2100");

    // zeta^brv8(i) mod q, zeta = 1753.
    private static readonly int[] Zetas = CreateZetas();

    /// <param name="publicKey">The raw 2592-byte public key (see <see cref="ParsePublicKey"/>).</param>
    /// <param name="context">FIPS 204's context string, at most 255 bytes; what the signature was made for.</param>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> context, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != PublicKeySize || signature.Length != SignatureSize || context.Length > 255)
        {
            return false;
        }

        // Signature: c~, z (L polynomials), then the hint.
        var commitmentHash = signature[..CommitmentHashSize];
        var z = new int[L][];
        for (var i = 0; i < L; i++)
        {
            z[i] = UnpackZ(signature.Slice(CommitmentHashSize + (i * ZBytes), ZBytes));
            foreach (var coefficient in z[i])
            {
                if (Math.Abs(coefficient) >= Gamma1 - Beta)
                {
                    return false;
                }
            }
        }

        if (UnpackHint(signature[(CommitmentHashSize + (L * ZBytes))..]) is not { } hint)
        {
            return false;
        }

        var rho = publicKey[..32];
        var t1 = new int[K][];
        for (var i = 0; i < K; i++)
        {
            t1[i] = UnpackT1(publicKey.Slice(32 + (i * T1Bytes), T1Bytes));
        }

        // mu = H(H(pk, 64) || 0 || |ctx| || ctx || M, 64)
        var tr = Shake.Hash256(publicKey, 64);
        var muHash = Shake.Create256();
        muHash.Absorb(tr);
        muHash.Absorb([0, (byte)context.Length]);
        muHash.Absorb(context);
        muHash.Absorb(message);
        var mu = new byte[64];
        muHash.Squeeze(mu);

        var c = SampleInBall(commitmentHash);
        Ntt(c);
        for (var i = 0; i < L; i++)
        {
            ToField(z[i]);
            Ntt(z[i]);
        }

        // w' = A z - c t1 2^d, then w1' = UseHint(h, w').
        var commitment = Shake.Create256();
        commitment.Absorb(mu);
        var a = new int[N];
        var w1 = new byte[W1Bytes];
        for (var row = 0; row < K; row++)
        {
            var w = new long[N];
            for (var column = 0; column < L; column++)
            {
                SampleNtt(rho, (byte)column, (byte)row, a);
                for (var j = 0; j < N; j++)
                {
                    w[j] += (long)a[j] * z[column][j] % Q;
                }
            }

            var t = t1[row];
            for (var j = 0; j < N; j++)
            {
                t[j] = (int)((long)t[j] << D) % Q;
            }

            Ntt(t);
            var result = new int[N];
            for (var j = 0; j < N; j++)
            {
                result[j] = (int)Mod(w[j] - ((long)c[j] * t[j] % Q));
            }

            InverseNtt(result);
            for (var j = 0; j < N; j += 2)
            {
                w1[j / 2] = (byte)(UseHint(hint[row][j], result[j]) | (UseHint(hint[row][j + 1], result[j + 1]) << 4));
            }

            commitment.Absorb(w1);
        }

        Span<byte> expected = stackalloc byte[CommitmentHashSize];
        commitment.Squeeze(expected);
        return expected.SequenceEqual(commitmentHash);
    }

    /// <summary>
    /// The raw public key in a SubjectPublicKeyInfo (DER, or the base64 body of a <c>-----BEGIN PUBLIC KEY-----</c>
    /// PEM, as <c>openssl pkey -pubout</c> writes it), or <c>null</c> if it isn't an ML-DSA-87 key.
    /// </summary>
    public static byte[]? ParsePublicKey(string base64)
    {
        byte[] der;
        try
        {
            der = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return null;
        }

        return der.Length == SpkiPrefix.Length + PublicKeySize && der.AsSpan(0, SpkiPrefix.Length).SequenceEqual(SpkiPrefix)
            ? der[SpkiPrefix.Length..]
            : null;
    }

    // SampleInBall (Algorithm 29): a polynomial with Tau coefficients of +-1.
    private static int[] SampleInBall(ReadOnlySpan<byte> seed)
    {
        var shake = Shake.Create256();
        shake.Absorb(seed);
        Span<byte> signBytes = stackalloc byte[8];
        shake.Squeeze(signBytes);
        var signs = BitConverter.ToUInt64(signBytes);
        if (!BitConverter.IsLittleEndian)
        {
            signs = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(signs);
        }

        var c = new int[N];
        for (var i = N - Tau; i < N; i++)
        {
            int j;
            do
            {
                j = shake.SqueezeByte();
            }
            while (j > i);

            c[i] = c[j];
            c[j] = (signs & 1) == 1 ? Q - 1 : 1;
            signs >>= 1;
        }

        return c;
    }

    // RejNTTPoly (Algorithm 30) for ExpandA's entry A[row][column], already in the NTT domain.
    private static void SampleNtt(ReadOnlySpan<byte> rho, byte column, byte row, int[] a)
    {
        var shake = Shake.Create128();
        shake.Absorb(rho);
        shake.Absorb([column, row]);
        Span<byte> bytes = stackalloc byte[3];
        var count = 0;
        while (count < N)
        {
            shake.Squeeze(bytes);
            var value = bytes[0] | (bytes[1] << 8) | ((bytes[2] & 0x7F) << 16);
            if (value < Q)
            {
                a[count++] = value;
            }
        }
    }

    // UseHint (Algorithm 40) with Decompose (Algorithm 36), for gamma2 = (q - 1) / 32: 16 possible high bits.
    private static int UseHint(bool hint, int r)
    {
        var r0 = r % (2 * Gamma2);
        if (r0 > Gamma2)
        {
            r0 -= 2 * Gamma2;
        }

        int r1;
        if (r - r0 == Q - 1)
        {
            r1 = 0;
            r0--;
        }
        else
        {
            r1 = (r - r0) / (2 * Gamma2);
        }

        if (!hint)
        {
            return r1;
        }

        return r0 > 0 ? (r1 + 1) & 15 : (r1 - 1) & 15;
    }

    // SimpleBitUnpack with 10 bits per coefficient.
    private static int[] UnpackT1(ReadOnlySpan<byte> bytes)
    {
        var result = new int[N];
        for (var i = 0; i < N; i++)
        {
            result[i] = (int)ReadBits(bytes, i * 10, 10);
        }

        return result;
    }

    // BitUnpack(gamma1 - 1, gamma1): 20 bits per coefficient, each gamma1 minus the stored value.
    private static int[] UnpackZ(ReadOnlySpan<byte> bytes)
    {
        var result = new int[N];
        for (var i = 0; i < N; i++)
        {
            result[i] = Gamma1 - (int)ReadBits(bytes, i * 20, 20);
        }

        return result;
    }

    // HintBitUnpack (Algorithm 21): Omega indices, then where each of the K polynomials' indices end. Null if malformed.
    private static bool[][]? UnpackHint(ReadOnlySpan<byte> y)
    {
        var h = new bool[K][];
        var index = 0;
        for (var i = 0; i < K; i++)
        {
            h[i] = new bool[N];
            var end = y[Omega + i];
            if (end < index || end > Omega)
            {
                return null;
            }

            var first = index;
            while (index < end)
            {
                if (index > first && y[index - 1] >= y[index])
                {
                    return null;
                }

                h[i][y[index]] = true;
                index++;
            }
        }

        for (var i = index; i < Omega; i++)
        {
            if (y[i] != 0)
            {
                return null;
            }
        }

        return h;
    }

    private static uint ReadBits(ReadOnlySpan<byte> bytes, int bitOffset, int bitCount)
    {
        uint value = 0;
        for (var i = 0; i < bitCount; i++)
        {
            var bit = bitOffset + i;
            value |= (uint)((bytes[bit >> 3] >> (bit & 7)) & 1) << i;
        }

        return value;
    }

    private static void ToField(int[] polynomial)
    {
        for (var i = 0; i < N; i++)
        {
            polynomial[i] = (int)Mod(polynomial[i]);
        }
    }

    // NTT (Algorithm 41), coefficients in [0, q).
    private static void Ntt(int[] w)
    {
        var m = 0;
        for (var length = 128; length >= 1; length /= 2)
        {
            for (var start = 0; start < N; start += 2 * length)
            {
                long zeta = Zetas[++m];
                for (var j = start; j < start + length; j++)
                {
                    var t = zeta * w[j + length] % Q;
                    w[j + length] = (int)Mod(w[j] - t);
                    w[j] = (int)((w[j] + t) % Q);
                }
            }
        }
    }

    // NTT^-1 (Algorithm 42), coefficients in [0, q).
    private static void InverseNtt(int[] w)
    {
        var m = N;
        for (var length = 1; length < N; length *= 2)
        {
            for (var start = 0; start < N; start += 2 * length)
            {
                long zeta = Q - Zetas[--m];
                for (var j = start; j < start + length; j++)
                {
                    long t = w[j];
                    w[j] = (int)((t + w[j + length]) % Q);
                    w[j + length] = (int)(zeta * Mod(t - w[j + length]) % Q);
                }
            }
        }

        for (var j = 0; j < N; j++)
        {
            w[j] = (int)(w[j] * InverseN % Q);
        }
    }

    private static int[] CreateZetas()
    {
        var zetas = new int[N];
        for (var i = 0; i < N; i++)
        {
            var reversed = 0;
            for (var bit = 0; bit < 8; bit++)
            {
                reversed |= ((i >> bit) & 1) << (7 - bit);
            }

            long power = 1;
            for (var e = 0; e < reversed; e++)
            {
                power = power * 1753 % Q;
            }

            zetas[i] = (int)power;
        }

        return zetas;
    }

    private static long Mod(long value)
    {
        var result = value % Q;
        return result < 0 ? result + Q : result;
    }
}

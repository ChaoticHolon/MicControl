using System.Text;
using MicControl.Security;

namespace MicControl.Tests;

public sealed class MLDsaTests
{
    // Python's hashlib (OpenSSL), for the empty message, "abc", and 512 bytes (more than one block at both rates).
    [Theory]
    [InlineData("", "7f9c2ba4e88f827d616045507605853ed73b8093f6efbc88eb1a6eacfa66ef263cb1eea988004b93", "46b9dd2b0ba88d13233b3feb743eeb243fcd52ea62b81b82b50c27646ed5762fd75dc4ddd8c0f200")]
    [InlineData("616263", "5881092dd818bf5cf8a3ddb793fbcba74097d5c526a6d35f97b83351940f2cc844c50af32acd3f2c", "483366601360a8771c6863080cc4114d8db44530f8f1e1ee4f94ea37e78b5739d5a15bef186a5386")]
    [InlineData("*", "8890ed204d2289e172e9ae68481823770820908060a4df3351a3f184ebb6dd0f9d231560680f2c65", "a1d71885b0a841f03d1dc7f2738a15cc984071a17ffed5ecacb9f58720a473be1f2d28b96d543a36")]
    public void Shake_MatchesFips202(string messageHex, string shake128, string shake256)
    {
        var message = messageHex == "*" ? [.. Enumerable.Range(0, 512).Select(i => (byte)i)] : Convert.FromHexString(messageHex);

        Assert.Equal(shake128, Convert.ToHexStringLower(Squeeze(Shake.Create128(), message, 40)));
        Assert.Equal(shake256, Convert.ToHexStringLower(Shake.Hash256(message, 40)));
    }

    [Fact]
    public void Shake_SqueezesAcrossBlocks_AndAbsorbsInPieces()
    {
        // The last 20 of 300 bytes of SHAKE256 of 136 "a"s (exactly one block), from hashlib.
        var whole = Shake.Hash256(Encoding.ASCII.GetBytes(new string('a', 136)), 300);
        Assert.Equal("03153b68204daa45a23735cae20fd6f006f1857f", Convert.ToHexStringLower(whole.AsSpan(280)));

        var pieces = Shake.Create256();
        pieces.Absorb(Encoding.ASCII.GetBytes(new string('a', 100)));
        pieces.Absorb(Encoding.ASCII.GetBytes(new string('a', 36)));
        var output = new byte[300];
        pieces.Squeeze(output.AsSpan(0, 7));
        pieces.Squeeze(output.AsSpan(7, 200));
        pieces.Squeeze(output.AsSpan(207));
        Assert.Equal(whole, output);
        Assert.Throws<InvalidOperationException>(() => pieces.Absorb([1]));
    }

    public static TheoryData<string, string, string, string> OpenSslSignatures()
    {
        var data = new TheoryData<string, string, string, string>();
        string? key = null;
        foreach (var line in File.ReadAllLines(TestDataPath("ml-dsa-87.txt")).Where(l => l.Length > 0 && l[0] != '#'))
        {
            var parts = line.Split(' ');
            if (parts[0] == "key")
            {
                key = parts[1];
            }
            else
            {
                data.Add(key!, parts[1] == "-" ? "" : parts[1], parts[2] == "-" ? "" : parts[2], parts[3]);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(OpenSslSignatures))]
    public void Verify_AcceptsOpenSslsSignatures_AndRejectsAnyChange(string spki, string context, string messageHex, string signatureBase64)
    {
        var key = MLDsa87.ParsePublicKey(spki)!;
        var contextBytes = Encoding.UTF8.GetBytes(context);
        var message = Convert.FromHexString(messageHex);
        var signature = Convert.FromBase64String(signatureBase64);

        Assert.True(MLDsa87.Verify(key, message, contextBytes, signature));

        Assert.False(MLDsa87.Verify(key, [.. message, 0], contextBytes, signature));
        Assert.False(MLDsa87.Verify(key, message, Encoding.UTF8.GetBytes(context + "x"), signature));
        if (message.Length > 0)
        {
            var changedMessage = message.ToArray();
            changedMessage[^1] ^= 1;
            Assert.False(MLDsa87.Verify(key, changedMessage, contextBytes, signature));
        }

        // The commitment hash, z (first and last coefficients) and the hint.
        foreach (var index in new[] { 0, 63, 64, 100, 64 + (7 * 640) - 1, MLDsa87.SignatureSize - 9, MLDsa87.SignatureSize - 1 })
        {
            var changed = signature.ToArray();
            changed[index] ^= 0x04;
            Assert.False(MLDsa87.Verify(key, message, contextBytes, changed), $"signature byte {index} changed");
        }

        foreach (var index in new[] { 0, 31, 32, MLDsa87.PublicKeySize - 1 })
        {
            var changed = key.ToArray();
            changed[index] ^= 0x01;
            Assert.False(MLDsa87.Verify(changed, message, contextBytes, signature), $"key byte {index} changed");
        }

        Assert.False(MLDsa87.Verify(key.AsSpan(1), message, contextBytes, signature));
        Assert.False(MLDsa87.Verify(key, message, contextBytes, signature.AsSpan(1)));
        Assert.False(MLDsa87.Verify(key, message, contextBytes, [.. signature, 0]));
    }

    [Fact]
    public void Verify_RefusesMalformedHints_AndLongContexts()
    {
        var (key, context, message, signature) = FirstVector();
        Assert.True(MLDsa87.Verify(key, message, context, signature));

        // A polynomial's hint count beyond omega (75), and counts that go down.
        var tooMany = signature.ToArray();
        tooMany[^1] = 76;
        Assert.False(MLDsa87.Verify(key, message, context, tooMany));
        var decreasing = signature.ToArray();
        decreasing[^8] = 5;
        decreasing[^7] = 4;
        Assert.False(MLDsa87.Verify(key, message, context, decreasing));
        Assert.False(MLDsa87.Verify(key, message, new byte[256], signature));
    }

    [Fact]
    public void ParsePublicKey_TakesOnlyAnMLDsa87SubjectPublicKeyInfo()
    {
        var spki = File.ReadAllLines(TestDataPath("ml-dsa-87.txt")).First(l => l.StartsWith("key ", StringComparison.Ordinal))[4..];
        var der = Convert.FromBase64String(spki);

        Assert.Equal(MLDsa87.PublicKeySize, MLDsa87.ParsePublicKey(spki)!.Length);
        Assert.Equal(der[^MLDsa87.PublicKeySize..], MLDsa87.ParsePublicKey(spki));
        Assert.Null(MLDsa87.ParsePublicKey(""));
        Assert.Null(MLDsa87.ParsePublicKey("not base64!"));
        Assert.Null(MLDsa87.ParsePublicKey(Convert.ToBase64String(der[..^1])));
        var otherOid = der.ToArray();
        otherOid[17] = 0x12; // ML-DSA-65's OID
        Assert.Null(MLDsa87.ParsePublicKey(Convert.ToBase64String(otherOid)));
        Assert.Null(MLDsa87.ParsePublicKey("AAAAC3NzaC1lZDI1NTE5AAAAIHC0MKnhahW8Q7x0I7c668eNRXgz7uRR/BO1oUVpHzzr"));
    }

    // .NET's ML-DSA, a second independent implementation, where the OS has one (Windows 11, OpenSSL 3.5).
    [Fact]
    public void Verify_AcceptsDotNetsSignatures_WhereTheOsHasMLDsa()
    {
        if (!System.Security.Cryptography.MLDsa.IsSupported)
        {
            return;
        }

        using var dotnetKey = System.Security.Cryptography.MLDsa.GenerateKey(System.Security.Cryptography.MLDsaAlgorithm.MLDsa87);
        var key = dotnetKey.ExportMLDsaPublicKey();
        var context = "miccontrol-release"u8.ToArray();
        for (var length = 0; length < 2000; length += 397)
        {
            var message = System.Security.Cryptography.RandomNumberGenerator.GetBytes(length);
            var signature = dotnetKey.SignData(message, context);
            Assert.True(MLDsa87.Verify(key, message, context, signature));
            Assert.False(MLDsa87.Verify(key, message, "git"u8, signature));
        }
    }

    internal static string TestDataPath(string name) =>
        Path.Combine(Ui.ScreenshotTests.RepositoryRoot(), "Sources", "MicControl.Tests", "TestData", name);

    // The first key's signature with a context and a 64-byte message.
    private static (byte[] Key, byte[] Context, byte[] Message, byte[] Signature) FirstVector()
    {
        var lines = File.ReadAllLines(TestDataPath("ml-dsa-87.txt")).Where(l => l.Length > 0 && l[0] != '#').ToList();
        var parts = lines.First(l => l.StartsWith("sig miccontrol-release ", StringComparison.Ordinal) && l.Split(' ')[2].Length == 128).Split(' ');
        return (MLDsa87.ParsePublicKey(lines[0][4..])!, Encoding.UTF8.GetBytes(parts[1]), Convert.FromHexString(parts[2]), Convert.FromBase64String(parts[3]));
    }

    private static byte[] Squeeze(Shake shake, byte[] message, int length)
    {
        shake.Absorb(message);
        var output = new byte[length];
        shake.Squeeze(output);
        return output;
    }
}

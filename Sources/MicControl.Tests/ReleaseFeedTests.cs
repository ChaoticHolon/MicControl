using System.Security.Cryptography;
using System.Text;
using MicControl.Installation;
using MicControl.Updates;

namespace MicControl.Tests;

public sealed class ReleaseFeedTests
{
    private const string Base = "https://github.com/ChaoticHolon/MicControl/releases/download/v2.1.0/";

    private static string Release(string tag = "v2.1.0", string asset = "MicControl-Setup-2.1.0.exe", string url = Base + "MicControl-Setup-2.1.0.exe",
        bool draft = false, bool prerelease = false, string? sumsUrl = Base + "SHA512SUMS", string? signatureUrl = Base + "SHA512SUMS.sig", string? mlDsaSignatureUrl = null) => $$"""
        {
          "tag_name": "{{tag}}", "draft": {{(draft ? "true" : "false")}}, "prerelease": {{(prerelease ? "true" : "false")}},
          "assets": [
            { "name": "notes.txt", "browser_download_url": "https://example.com/notes.txt" },
            {{(sumsUrl is null ? "" : $"{{ \"name\": \"SHA512SUMS\", \"browser_download_url\": \"{sumsUrl}\" }},")}}
            {{(signatureUrl is null ? "" : $"{{ \"name\": \"SHA512SUMS.sig\", \"browser_download_url\": \"{signatureUrl}\" }},")}}
            {{(mlDsaSignatureUrl is null ? "" : $"{{ \"name\": \"SHA512SUMS.ml-dsa-87.sig\", \"browser_download_url\": \"{mlDsaSignatureUrl}\" }},")}}
            { "name": "{{asset}}", "browser_download_url": "{{url}}", "digest": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" }
          ]
        }
        """;

    // SecurityTests.Sums lists the SHA-512 of these bytes for MicControl-Setup-2.1.0.exe.
    private static readonly byte[] Setup = Encoding.UTF8.GetBytes("installer bytes");

    private static string Sha512Hex => Convert.ToHexStringLower(SHA512.HashData(Setup));

    [Fact]
    public void Parse_FindsTheSetup_ItsChecksums_AndTheirSignature()
    {
        var release = ReleaseFeed.Parse(Release());

        Assert.NotNull(release);
        Assert.Equal(new Version(2, 1, 0), release.Version);
        Assert.Equal("MicControl-Setup-2.1.0.exe", release.FileName);
        Assert.Equal(new Uri(Base + "MicControl-Setup-2.1.0.exe"), release.SetupUrl);
        Assert.Equal(new Uri(Base + "SHA512SUMS"), release.Sha512SumsUrl);
        Assert.Equal(new Uri(Base + "SHA512SUMS.sig"), release.SignatureUrl);
    }

    [Fact]
    public void Parse_RefusesAReleaseThatCantBeVerifiedOrIsntFinal()
    {
        // GitHub's own digest no longer counts: anyone who can edit the release can change it.
        Assert.Null(ReleaseFeed.Parse(Release(signatureUrl: null)));
        Assert.Null(ReleaseFeed.Parse(Release(sumsUrl: null)));
        Assert.Null(ReleaseFeed.Parse(Release(signatureUrl: "http://example.com/SHA512SUMS.sig")));
        Assert.Null(ReleaseFeed.Parse(Release(sumsUrl: "http://example.com/SHA512SUMS")));
        Assert.Null(ReleaseFeed.Parse(Release(url: "http://example.com/MicControl-Setup-2.1.0.exe")));
        Assert.Null(ReleaseFeed.Parse(Release(draft: true)));
        Assert.Null(ReleaseFeed.Parse(Release(prerelease: true)));
    }

    [Fact]
    public void VerifiedSha512_OnlyFromSumsSignedByATrustedKey()
    {
        var release = ReleaseFeed.Parse(Release())!;
        var sums = Encoding.UTF8.GetBytes(SecurityTests.Sums);
        var trusted = new TrustedReleaseKeys([SecurityTests.ReleaseKey], []);

        Assert.Equal(Sha512Hex, ReleaseFeed.VerifiedSha512(release, sums, new(SecurityTests.GoodSignature), trusted));
        Assert.Null(ReleaseFeed.VerifiedSha512(release, sums, new(SecurityTests.OtherKeySignature), trusted));
        Assert.Null(ReleaseFeed.VerifiedSha512(release, sums, new(SecurityTests.GitNamespaceSignature), trusted));
        Assert.Null(ReleaseFeed.VerifiedSha512(release, sums, new(SecurityTests.GoodSignature), trusted with { Ed25519 = [] }));
        Assert.Null(ReleaseFeed.VerifiedSha512(release, [.. sums, (byte)'\n'], new(SecurityTests.GoodSignature), trusted));
        // Signed, but for another file name: nothing to check the setup against.
        var other = ReleaseFeed.Parse(Release("v2.2.0", "MicControl-Setup-2.2.0.exe"))!;
        Assert.Null(ReleaseFeed.VerifiedSha512(other, sums, new(SecurityTests.GoodSignature), trusted));
    }

    [Fact]
    public void VerifiedSha512_OnceAnMLDsaKeyIsTrusted_NeedsBothSignatures()
    {
        var release = ReleaseFeed.Parse(Release(mlDsaSignatureUrl: Base + "SHA512SUMS.ml-dsa-87.sig"))!;
        var sums = Encoding.UTF8.GetBytes(SecurityTests.Sums);
        var mlDsa = MLDsaSums.Read();
        var trusted = new TrustedReleaseKeys([SecurityTests.ReleaseKey], [mlDsa.Key]);

        Assert.Equal(Sha512Hex, ReleaseFeed.VerifiedSha512(release, sums, new(SecurityTests.GoodSignature, mlDsa.Good), trusted));
        Assert.Equal(Sha512Hex, ReleaseFeed.VerifiedSha512(release, sums, new(SecurityTests.GoodSignature, mlDsa.Good), trusted with { MLDsa87 = ["junk", mlDsa.Key] }));

        // Either signature alone isn't enough, and a release can't pass by leaving one out.
        Assert.Null(ReleaseFeed.VerifiedSha512(release, sums, new(SecurityTests.GoodSignature), trusted));
        Assert.Null(ReleaseFeed.VerifiedSha512(release, sums, new(SecurityTests.OtherKeySignature, mlDsa.Good), trusted));
        Assert.Null(ReleaseFeed.VerifiedSha512(release, sums, new("", mlDsa.Good), trusted));
        Assert.Null(ReleaseFeed.VerifiedSha512(release, sums, new(SecurityTests.GoodSignature, mlDsa.Other), trusted));
        Assert.Null(ReleaseFeed.VerifiedSha512(release, sums, new(SecurityTests.GoodSignature, mlDsa.Git), trusted));
        Assert.Null(ReleaseFeed.VerifiedSha512(release, sums, new(SecurityTests.GoodSignature, []), trusted));
        Assert.Null(ReleaseFeed.VerifiedSha512(release, [.. sums, (byte)'\n'], new(SecurityTests.GoodSignature, mlDsa.Good), trusted));

        // A copy that trusts no ML-DSA key yet (1.0.0) checks Ed25519 only.
        Assert.Equal(Sha512Hex, ReleaseFeed.VerifiedSha512(release, sums, new(SecurityTests.GoodSignature, mlDsa.Other), trusted with { MLDsa87 = [] }));
        Assert.Equal("Ed25519 + ML-DSA-87", trusted.Algorithms);
        Assert.Equal("Ed25519", (trusted with { MLDsa87 = [] }).Algorithms);
    }

    [Fact]
    public void Parse_FindsTheMLDsaSignature_WhenTheReleaseHasOne()
    {
        Assert.Null(ReleaseFeed.Parse(Release())!.MLDsaSignatureUrl);
        Assert.Equal(new Uri(Base + "SHA512SUMS.ml-dsa-87.sig"), ReleaseFeed.Parse(Release(mlDsaSignatureUrl: Base + "SHA512SUMS.ml-dsa-87.sig"))!.MLDsaSignatureUrl);
        Assert.Null(ReleaseFeed.Parse(Release(mlDsaSignatureUrl: "http://example.com/SHA512SUMS.ml-dsa-87.sig"))!.MLDsaSignatureUrl);
    }

    [Fact]
    public void ReleaseKeys_AreEd25519PublicKeys_ListedInDocsReleaseSigners()
    {
        Assert.All(ReleaseKeys.Trusted, k => Assert.NotNull(MicControl.Security.SshSignature.ParsePublicKey(k)));

        // tools/Signing.ps1 and anyone checking a download by hand use docs/release_signers; the app uses ReleaseKeys.
        var signers = File.ReadAllLines(Path.Combine(Ui.ScreenshotTests.RepositoryRoot(), "docs", "release_signers"))
            .Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith('#'))
            .ToList();
        Assert.All(signers, l => Assert.StartsWith($"release@miccontrol namespaces=\"{ReleaseFeed.SignatureNamespace}\" ssh-ed25519 ", l, StringComparison.Ordinal));
        Assert.Equal(
            ReleaseKeys.Trusted.Select(k => k.Split(' ')[1]).Order(StringComparer.Ordinal),
            signers.Select(l => l.Split(' ')[3]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ReleaseKeys_MLDsa87_AreListedInDocsReleaseSignersPem()
    {
        Assert.All(ReleaseKeys.TrustedMLDsa87, k => Assert.NotNull(MicControl.Security.MLDsa87.ParsePublicKey(k)));

        // The PEM blocks of docs/release_signers.ml-dsa-87.pem, for openssl and tools/Signing.ps1.
        var keys = new List<string>();
        StringBuilder? current = null;
        foreach (var line in File.ReadAllLines(Path.Combine(Ui.ScreenshotTests.RepositoryRoot(), "docs", "release_signers.ml-dsa-87.pem")))
        {
            if (line == "-----BEGIN PUBLIC KEY-----")
            {
                current = new StringBuilder();
            }
            else if (line == "-----END PUBLIC KEY-----" && current is not null)
            {
                keys.Add(current.ToString());
                current = null;
            }
            else
            {
                current?.Append(line.Trim());
            }
        }

        Assert.Null(current);
        Assert.Equal(ReleaseKeys.TrustedMLDsa87.Order(StringComparer.Ordinal), keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("{0}  MicControl-Setup-2.1.0.exe\n")]
    [InlineData("{0} *MicControl-Setup-2.1.0.exe\r\n")] // binary mode marker, Windows line ending
    [InlineData("{1}  Other.exe\n{0}  micontrolng-typo.exe\n{0}  MicControl-Setup-2.1.0.exe")]
    public void FindSha512_ReadsSha512sumFormat(string format)
    {
        var sums = string.Format(System.Globalization.CultureInfo.InvariantCulture, format, Sha512Hex.ToUpperInvariant(), new string('a', 128));

        Assert.Equal(Sha512Hex, ReleaseFeed.FindSha512(sums, "MicControl-Setup-2.1.0.exe"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc  MicControl-Setup-2.1.0.exe")] // not a SHA-512
    [InlineData("{0}  MicControl-Setup-2.0.0.exe")] // another file
    public void FindSha512_WithoutAnEntry_ReturnsNull(string format)
    {
        var sums = string.Format(System.Globalization.CultureInfo.InvariantCulture, format, Sha512Hex);

        Assert.Null(ReleaseFeed.FindSha512(sums, "MicControl-Setup-2.1.0.exe"));
    }

    [Theory]
    [InlineData("v2.1.0", "MicControl-Setup-2.0.0.exe")] // installer for another version
    [InlineData("nightly", "MicControl-Setup-2.1.0.exe")] // tag isn't a version
    public void Parse_WithoutAMatchingSetup_ReturnsNull(string tag, string asset)
    {
        Assert.Null(ReleaseFeed.Parse(Release(tag, asset)));
    }

    [Theory]
    [InlineData("2.1.0", "2.0.0.0", true)]
    [InlineData("2.0.0", "2.0.0.0", false)] // the assembly version has a fourth part
    [InlineData("v2.0.1", "2.0.0", true)]
    [InlineData("2.0.0", "2.1.0", false)]
    [InlineData("10.0.0", "9.9.9", true)]
    public void IsNewer_ComparesVersions(string latest, string current, bool expected)
    {
        Assert.True(ReleaseFeed.TryParseVersion(latest, out var l));
        Assert.Equal(expected, ReleaseFeed.IsNewer(l, Version.Parse(current)));
    }

    [Theory]
    [InlineData(InstallScope.AllUsers)]
    [InlineData(InstallScope.CurrentUser)]
    public void SilentInstallArguments_RunTheSetupSilently_InTheSameScope_AndRelaunch(InstallScope scope)
    {
        var command = SetupCommand.Parse(ReleaseFeed.SilentInstallArguments(scope).Split(' '), "MicControl-Setup-2.1.0.exe");

        Assert.Equal(new SetupCommand(SetupMode.Install, Silent: true, Scope: scope, Relaunch: true), command);
    }

    [Fact]
    public async Task Matches_ChecksTheContent()
    {
        var token = TestContext.Current.CancellationToken;

        Assert.True(await ReleaseFeed.MatchesAsync(new MemoryStream(Setup), Sha512Hex, token));
        Assert.True(await ReleaseFeed.MatchesAsync(new MemoryStream(Setup), Sha512Hex.ToUpperInvariant(), token));
        Assert.False(await ReleaseFeed.MatchesAsync(new MemoryStream([1, 2, 3]), Sha512Hex, token));
    }

    [Fact]
    public void FindSha512_IgnoresAByteOrderMark()
    {
        var hash = new string('a', 128);

        Assert.Equal(hash, ReleaseFeed.FindSha512($"\uFEFF{hash}  MicControl-Setup-2.1.0.exe\r\n", "MicControl-Setup-2.1.0.exe"));
    }

    [Theory]
    [InlineData("MicControl-Setup-9.9.9.exe")] // a release's signed checksums attached to a newer tag
    [InlineData("x/MicControl-Setup-2.1.0.exe")]
    [InlineData("MicControl-Setup-2.1.0.exe.bak")]
    [InlineData("MicControl-Setup-2.1.0")]
    public void VerifiedSha512_ChecksumsOfAnotherFile_VerifyNothing(string fileName)
    {
        var release = new InstallerRelease(new Version(9, 9, 9), new Uri(Base + "s.exe"), fileName, new Uri(Base + "SHA512SUMS"), new Uri(Base + "SHA512SUMS.sig"));

        Assert.Null(ReleaseFeed.VerifiedSha512(release, Encoding.UTF8.GetBytes(SecurityTests.Sums), new(SecurityTests.GoodSignature), new([SecurityTests.ReleaseKey], [])));
    }

    [Fact]
    public void Parse_AnHttpCopyOfTheSetupListedAfterTheHttpsOne_OffersNothing()
    {
        var json = Release().Replace("\"assets\": [", $$"""
            "assets": [ { "name": "MicControl-Setup-2.1.0.exe", "browser_download_url": "{{Base}}first.exe" },
            """, StringComparison.Ordinal);
        Assert.NotNull(ReleaseFeed.Parse(json));

        Assert.Null(ReleaseFeed.Parse(Release(url: "http://example.com/MicControl-Setup-2.1.0.exe")));
        Assert.Null(ReleaseFeed.Parse(Release(url: "file:///C:/Windows/notepad.exe")));
        Assert.Null(ReleaseFeed.Parse(Release(asset: "../MicControl-Setup-2.1.0.exe")));
    }

    // A test ML-DSA-87 key and OpenSSL's signatures of SecurityTests.Sums (TestData/ml-dsa-87-sums.txt).
    private sealed record MLDsaSums(string Key, byte[] Good, byte[] Git, byte[] Other)
    {
        public static MLDsaSums Read()
        {
            var fields = File.ReadAllLines(MLDsaTests.TestDataPath("ml-dsa-87-sums.txt"))
                .Where(l => l.Length > 0 && l[0] != '#')
                .ToDictionary(l => l.Split(' ')[0], l => l.Split(' ')[1], StringComparer.Ordinal);
            return new(fields["key"], Convert.FromBase64String(fields["good"]), Convert.FromBase64String(fields["git"]), Convert.FromBase64String(fields["other"]));
        }
    }
}

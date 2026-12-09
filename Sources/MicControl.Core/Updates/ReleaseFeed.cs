using System.Security.Cryptography;
using System.Text.Json;
using MicControl.Installation;
using MicControl.Security;

namespace MicControl.Updates;

/// <summary>A published installer: its version, where to download it, and the signed checksums that verify it.</summary>
/// <param name="Sha512SumsUrl">The release's <c>SHA512SUMS</c>.</param>
/// <param name="SignatureUrl">The developer's Ed25519 signature of it, <c>SHA512SUMS.sig</c>.</param>
/// <param name="MLDsaSignatureUrl">
/// The developer's ML-DSA-87 signature of it, <c>SHA512SUMS.ml-dsa-87.sig</c>; <c>null</c> for releases made before
/// 1.0.1 carried one.
/// </param>
public sealed record InstallerRelease(Version Version, Uri SetupUrl, string FileName, Uri Sha512SumsUrl, Uri SignatureUrl, Uri? MLDsaSignatureUrl = null);

/// <summary>
/// The signatures of a release's <c>SHA512SUMS</c>, one file per algorithm, each named after it. A new algorithm gets
/// a new file, so older copies of MicControl keep checking the signatures they know.
/// </summary>
/// <param name="Ssh">The armored <c>SHA512SUMS.sig</c> (OpenSSH's SSHSIG format, which names its key type).</param>
/// <param name="MLDsa87">The raw <c>SHA512SUMS.ml-dsa-87.sig</c>, or <c>null</c> if the release has none.</param>
public sealed record ReleaseSignatures(string Ssh, byte[]? MLDsa87 = null);

/// <summary>The keys a copy of MicControl trusts, per algorithm (<see cref="ReleaseKeys"/>).</summary>
/// <param name="Ed25519">As <c>ssh-keygen</c> prints them: <c>ssh-ed25519 AAAA… comment</c>.</param>
/// <param name="MLDsa87">Base64 SubjectPublicKeyInfo, the body of <c>openssl pkey -pubout</c>'s PEM.</param>
public sealed record TrustedReleaseKeys(IReadOnlyList<string> Ed25519, IReadOnlyList<string> MLDsa87)
{
    /// <summary>The keys built into this version.</summary>
    public static TrustedReleaseKeys BuiltIn { get; } = new(ReleaseKeys.Trusted, ReleaseKeys.TrustedMLDsa87);

    /// <summary>The algorithms a release must be signed with: every one this copy trusts a key for.</summary>
    public string Algorithms => MLDsa87.Count == 0 ? "Ed25519" : $"Ed25519 + {Security.MLDsa87.AlgorithmName}";
}

/// <summary>
/// Reads MicControl releases from GitHub and decides what to install. The installer is
/// <c>MicControl-Setup-&lt;version&gt;.exe</c>, the app itself (see <see cref="SetupCommand"/>), attached to each release.
/// </summary>
public static class ReleaseFeed
{
    public const string LatestReleaseUrl = "https://api.github.com/repos/ChaoticHolon/MicControl/releases/latest";

    public const string SetupFilePrefix = SetupCommand.SetupFilePrefix + "-";

    /// <summary>Checksums file attached to each release, in <c>sha512sum</c> format.</summary>
    public const string Sha512SumsFileName = "SHA512SUMS";

    /// <summary>
    /// <c>ssh-keygen -Y sign -n miccontrol-release</c>'s signature of <see cref="Sha512SumsFileName"/>, made with the
    /// developer's release key (<see cref="ReleaseKeys"/>) on their own PC.
    /// </summary>
    public const string SignatureFileName = Sha512SumsFileName + ".sig";

    /// <summary>
    /// The ML-DSA-87 (FIPS 204) signature of <see cref="Sha512SumsFileName"/>, raw, with the context string
    /// <see cref="SignatureNamespace"/>: <c>openssl pkeyutl -sign -rawin -pkeyopt context-string:miccontrol-release</c>
    /// with the developer's post-quantum release key (<see cref="ReleaseKeys.TrustedMLDsa87"/>).
    /// </summary>
    public const string MLDsaSignatureFileName = Sha512SumsFileName + ".ml-dsa-87.sig";

    /// <summary>
    /// What release signatures are made for (<c>ssh-keygen -n</c>, ML-DSA's context string), so no other signature of
    /// those keys passes.
    /// </summary>
    public const string SignatureNamespace = "miccontrol-release";

    /// <summary>
    /// The installer in GitHub's "latest release" JSON, or <c>null</c> when there is nothing safe to install:
    /// a draft or prerelease, a tag that isn't a version, or no matching setup, <c>SHA512SUMS</c> and signature over
    /// HTTPS.
    /// </summary>
    public static InstallerRelease? Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (IsTrue(root, "draft") || IsTrue(root, "prerelease")
            || !root.TryGetProperty("tag_name", out var tag) || !TryParseVersion(tag.GetString(), out var version)
            || !root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var expectedName = $"{SetupFilePrefix}{version.ToString(3)}.exe";
        Uri? setupUrl = null;
        Uri? sumsUrl = null;
        Uri? signatureUrl = null;
        Uri? mlDsaSignatureUrl = null;
        foreach (var asset in assets.EnumerateArray())
        {
            var name = Text(asset, "name");
            if (string.Equals(name, expectedName, StringComparison.OrdinalIgnoreCase))
            {
                setupUrl = HttpsUrl(asset);
            }
            else if (string.Equals(name, Sha512SumsFileName, StringComparison.Ordinal))
            {
                sumsUrl = HttpsUrl(asset);
            }
            else if (string.Equals(name, SignatureFileName, StringComparison.Ordinal))
            {
                signatureUrl = HttpsUrl(asset);
            }
            else if (string.Equals(name, MLDsaSignatureFileName, StringComparison.Ordinal))
            {
                mlDsaSignatureUrl = HttpsUrl(asset);
            }
        }

        return setupUrl is null || sumsUrl is null || signatureUrl is null
            ? null
            : new InstallerRelease(version, setupUrl, expectedName, sumsUrl, signatureUrl, mlDsaSignatureUrl);
    }

    /// <summary>
    /// The SHA-512 that a <c>SHA512SUMS</c> file (<c>sha512sum</c> format: "hash  name" or "hash *name" per line) lists
    /// for <paramref name="fileName"/>, or <c>null</c> if it isn't listed.
    /// </summary>
    public static string? FindSha512(string sums, string fileName)
    {
        foreach (var line in sums.Split('\n'))
        {
            // A byte order mark (from an editor or Windows PowerShell 5.1's UTF-8) isn't part of the hash.
            var trimmed = line.Trim().TrimStart('\uFEFF');
            var space = trimmed.IndexOf(' ', StringComparison.Ordinal);
            if (space != 128 || !trimmed[..space].All(Uri.IsHexDigit))
            {
                continue;
            }

            var name = trimmed[(space + 1)..].TrimStart().TrimStart('*');
            if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed[..space].ToLowerInvariant();
            }
        }

        return null;
    }

    /// <summary>
    /// The SHA-512 the setup must have: its entry in <paramref name="sha512Sums"/>, but only when every algorithm in
    /// <paramref name="trusted"/> signed exactly those bytes with one of its keys: Ed25519 always, and ML-DSA-87 as
    /// soon as a key for it is trusted, so a quantum computer that forges one of them alone gets nothing installed and
    /// a release can't pass by leaving a signature out. <c>null</c> otherwise: an unsigned release is never installed.
    /// </summary>
    public static string? VerifiedSha512(InstallerRelease release, ReadOnlySpan<byte> sha512Sums, ReleaseSignatures signatures, TrustedReleaseKeys trusted)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(signatures);
        ArgumentNullException.ThrowIfNull(trusted);
        return IsSigned(sha512Sums, signatures, trusted)
            ? FindSha512(System.Text.Encoding.UTF8.GetString(sha512Sums), release.FileName)
            : null;
    }

    /// <summary>Whether every algorithm <paramref name="trusted"/> has keys for signed <paramref name="sha512Sums"/>.</summary>
    public static bool IsSigned(ReadOnlySpan<byte> sha512Sums, ReleaseSignatures signatures, TrustedReleaseKeys trusted)
    {
        ArgumentNullException.ThrowIfNull(signatures);
        ArgumentNullException.ThrowIfNull(trusted);
        if (!SshSignature.Verify(sha512Sums, signatures.Ssh, SignatureNamespace, trusted.Ed25519))
        {
            return false;
        }

        if (trusted.MLDsa87.Count == 0)
        {
            return true;
        }

        if (signatures.MLDsa87 is not { } mlDsa)
        {
            return false;
        }

        var context = System.Text.Encoding.UTF8.GetBytes(SignatureNamespace);
        foreach (var key in trusted.MLDsa87)
        {
            if (MLDsa87.ParsePublicKey(key) is { } publicKey && MLDsa87.Verify(publicKey, sha512Sums, context, mlDsa))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Accepts "2.1.0" or "v2.1.0"; the result always has major, minor and build.</summary>
    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        var trimmed = text?.Trim().TrimStart('v', 'V');
        if (!Version.TryParse(trimmed, out var parsed))
        {
            return false;
        }

        version = Normalize(parsed);
        return true;
    }

    /// <summary>Compares ignoring missing parts, so 2.0.0 equals the assembly version 2.0.0.0.</summary>
    public static bool IsNewer(Version latest, Version current) => Normalize(latest) > Normalize(current);

    /// <summary>
    /// Arguments for a silent update in the same scope as the current install; the new setup starts the app again
    /// when it's done.
    /// </summary>
    public static string SilentInstallArguments(InstallScope scope) =>
        new SetupCommand(SetupMode.Install, Silent: true, Scope: scope, Relaunch: true).ToArguments();

    public static async Task<bool> MatchesAsync(Stream content, string sha512, CancellationToken cancellationToken = default)
    {
        var hash = await SHA512.HashDataAsync(content, cancellationToken).ConfigureAwait(false);
        return string.Equals(Convert.ToHexStringLower(hash), sha512, StringComparison.OrdinalIgnoreCase);
    }

    private static Version Normalize(Version v) => new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0));

    private static Uri? HttpsUrl(JsonElement asset) =>
        Uri.TryCreate(Text(asset, "browser_download_url"), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri : null;

    private static bool IsTrue(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

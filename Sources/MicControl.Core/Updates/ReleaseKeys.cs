namespace MicControl.Updates;

/// <summary>
/// Public keys whose signatures of a release's <c>SHA512SUMS</c> the updater accepts, one list per algorithm. A
/// release must be signed with every algorithm that has a key here (see <see cref="ReleaseFeed.IsSigned"/>). The
/// private keys never leave the developer's PC. To change keys, ship a version that trusts both the old and the new
/// key, sign the following releases with the new one, and drop the old key a release later.
/// </summary>
public static class ReleaseKeys
{
    /// <summary>Ed25519 keys as <c>ssh-keygen</c> prints them (<c>tools\Signing.ps1 NewReleaseKey</c>), also in <c>docs/release_signers</c>.</summary>
    public static IReadOnlyList<string> Trusted { get; } =
    [
        "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIHC0MKnhahW8Q7x0I7c668eNRXgz7uRR/BO1oUVpHzzr MicControl release key 2026-10",
    ];

    /// <summary>
    /// ML-DSA-87 keys (FIPS 204, post-quantum): base64 SubjectPublicKeyInfo, the body of the PEM that
    /// <c>tools\Signing.ps1 NewMLDsaReleaseKey</c> writes, also in <c>docs/release_signers.ml-dsa-87.pem</c>.
    /// </summary>
    public static IReadOnlyList<string> TrustedMLDsa87 { get; } =
    [
        // MicControl ML-DSA-87 release key 2026-12, SHA256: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",
    ];
}

<#
.SYNOPSIS
Sets up and uses MicControl's signing keys. Runs in Windows PowerShell 5.1 and PowerShell 7.

.DESCRIPTION
GitSigning     Signs your commits and tags, so GitHub shows them as Verified. Run it once per PC.
CloudKey       Makes the key cloud sessions sign their commits with (.claude/hooks/git-signing.sh).
NewReleaseKey       Makes the release key. The updater only installs releases whose SHA512SUMS it has signed.
NewMLDsaReleaseKey  Makes the post-quantum (ML-DSA-87) release key, which signs SHA512SUMS next to the release key.
SignRelease         Checks a draft release made by the Release workflow, signs its SHA512SUMS with both release
                    keys and publishes it.
Status              Shows what is set up.

The commit, cloud and release keys are Ed25519 and made by ssh-keygen (OpenSSH ships with Windows 10 and 11). The
ML-DSA-87 release key is made and used by OpenSSL 3.5 or later (OpenSSH has no post-quantum signatures yet). Private
keys stay on this PC, except the cloud key, which is meant to live in the cloud environment.

.EXAMPLE
tools\Signing.ps1 GitSigning

.EXAMPLE
tools\Signing.ps1 SignRelease v1.0.0
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidateSet('GitSigning', 'CloudKey', 'NewReleaseKey', 'NewMLDsaReleaseKey', 'SignRelease', 'Status')]
    [string]$Action,

    [Parameter(Position = 1)]
    [string]$Tag,

    [string]$Repository = 'ChaoticHolon/MicControl'
)

Set-StrictMode -Version 3
$ErrorActionPreference = 'Stop'

$Email = 'ChaoticHolon@users.noreply.github.com'
$Namespace = 'miccontrol-release'
$SignersPath = 'docs/release_signers'
$OnWindows = [Environment]::OSVersion.Platform -eq 'Win32NT'
$SshDir = Join-Path $HOME '.ssh'
$GitKey = Join-Path $SshDir 'github_signing_ed25519'
$ReleaseKey = Join-Path (Join-Path $HOME '.miccontrol') 'release_signing_ed25519'
# ML-DSA-87 (FIPS 204): an encrypted PKCS#8 PEM and its public key, made by OpenSSL. The app checks its signatures
# itself (Security/MLDsa87.cs), with the context string $Namespace.
$MLDsaKey = Join-Path (Join-Path $HOME '.miccontrol') 'release_signing_ml-dsa-87.pem'
$MLDsaPublicKey = Join-Path (Join-Path $HOME '.miccontrol') 'release_signing_ml-dsa-87.pub.pem'
$MLDsaSignersPath = 'docs/release_signers.ml-dsa-87.pem'
$MLDsaSignatureName = 'SHA512SUMS.ml-dsa-87.sig'
# OpenSSL reads the passphrase from this variable of this process only (-pass env:), so it never appears in a
# command line.
$PassphraseVariable = 'MICCONTROL_ML_DSA_PASSPHRASE'

# Windows' own OpenSSH: Git for Windows has its own copy, but only Windows' talks to the Windows SSH agent.
$SshKeygen = 'ssh-keygen'
$SshAdd = 'ssh-add'
if ($OnWindows) {
    $SshKeygen = Join-Path $env:WINDIR 'System32\OpenSSH\ssh-keygen.exe'
    $SshAdd = Join-Path $env:WINDIR 'System32\OpenSSH\ssh-add.exe'
    if (-not (Test-Path $SshKeygen)) {
        throw 'The OpenSSH client is missing: Settings > System > Optional features > Add a feature > OpenSSH Client.'
    }
}

function Invoke-Native([string]$File, [string[]]$Arguments) {
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$(Split-Path $File -Leaf) $($Arguments -join ' ') failed (exit code $LASTEXITCODE)"
    }
}

# Start-Process passes the argument string as is, so an empty passphrase ("") survives; Windows PowerShell drops
# empty arguments given to & .
function Start-Native([string]$File, [string]$Arguments) {
    return (Start-Process -FilePath $File -ArgumentList $Arguments -NoNewWindow -Wait -PassThru).ExitCode
}

# ssh-keygen -Y verify reads the signed file from standard input. Its exact bytes go in: PowerShell's own
# redirection would re-encode the text and change its line endings.
function Test-Signature([string]$Signers, [string]$Signature, [string]$Message) {
    $info = New-Object System.Diagnostics.ProcessStartInfo $SshKeygen
    $info.Arguments = "-Y verify -f `"$Signers`" -I release@miccontrol -n $Namespace -s `"$Signature`""
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $true
    $process = [Diagnostics.Process]::Start($info)
    $bytes = [IO.File]::ReadAllBytes($Message)
    $process.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
    $process.StandardInput.Close()
    $process.WaitForExit()
    return $process.ExitCode
}

# 64 bytes from the OS's cryptographic generator, as 128 hex characters (512 bits; the key itself has 256).
function New-Passphrase {
    $bytes = New-Object byte[] 64
    $generator = [Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $generator.GetBytes($bytes)
    }
    finally {
        $generator.Dispose()
    }

    return -join ($bytes | ForEach-Object { $_.ToString('x2') })
}

# An empty passphrase leaves the key unprotected (only the cloud key, which lives in the cloud environment).
function New-SshKey([string]$Path, [string]$Comment, [string]$Passphrase) {
    if ((Start-Native $SshKeygen "-q -t ed25519 -C `"$Comment`" -N `"$Passphrase`" -f `"$Path`"") -ne 0) {
        throw "ssh-keygen couldn't create $Path"
    }
}

function Save-Passphrase([string]$Passphrase, [string]$Entry) {
    Copy-Text $Passphrase 'The generated passphrase'
    Write-Host "Save it in your password manager now, as `"$Entry`"."
    Read-Host 'Press Enter once it is saved' | Out-Null
}

function Clear-Clipboard {
    try { Set-Clipboard -Value ' ' } catch { Write-Verbose 'No clipboard to clear.' }
}

function Test-HasPassphrase([string]$Path) {
    $out = [IO.Path]::GetTempFileName()
    try {
        $options = @{
            FilePath = $SshKeygen; ArgumentList = "-y -P `"`" -f `"$Path`""; NoNewWindow = $true; Wait = $true; PassThru = $true
            RedirectStandardOutput = $out; RedirectStandardError = "$out.err"
        }
        return (Start-Process @options).ExitCode -ne 0
    }
    finally {
        Remove-Item $out, "$out.err" -ErrorAction SilentlyContinue
    }
}

function Get-PublicKey([string]$Path) {
    return (Get-Content "$Path.pub" -Raw).Trim()
}

function Get-Fingerprint([string]$Path) {
    return ((& $SshKeygen -l -f "$Path.pub") -split ' ')[1]
}

function Copy-Text([string]$Text, [string]$What) {
    try {
        Set-Clipboard -Value $Text
        Write-Host "$What is on the clipboard."
    }
    catch {
        Write-Host "$What (copy it from here):"
        Write-Host $Text
    }
}

function Add-ToGitHub([string]$PublicKey, [string]$Title) {
    Copy-Text $PublicKey 'The public key'
    Write-Host ''
    Write-Host 'On the GitHub page that opens:'
    Write-Host "  Title:    $Title"
    Write-Host '  Key type: Signing Key   (not Authentication Key)'
    Write-Host '  Key:      paste, then Add SSH key'
    Start-Process 'https://github.com/settings/ssh/new'
    Read-Host 'Press Enter once GitHub shows the key' | Out-Null
}

function Start-SshAgent {
    $service = Get-Service ssh-agent -ErrorAction SilentlyContinue
    if (-not $service) {
        throw 'The OpenSSH client is missing: Settings > System > Optional features > Add a feature > OpenSSH Client.'
    }

    if ($service.Status -ne 'Running') {
        Write-Host 'Turning on the Windows SSH agent, which keeps the key unlocked for Git (admin prompt, once).'
        Start-Process powershell -Verb RunAs -Wait -ArgumentList '-NoProfile -Command "Set-Service ssh-agent -StartupType Automatic; Start-Service ssh-agent"'
        if ((Get-Service ssh-agent).Status -ne 'Running') {
            throw "The SSH agent didn't start."
        }
    }
}

function Enable-GitSigning {
    if (Test-Path $GitKey) {
        Write-Host "Using the existing key $GitKey"
    }
    else {
        New-Item -ItemType Directory -Force $SshDir | Out-Null
        $passphrase = New-Passphrase
        New-SshKey $GitKey "$Email (commit signing)" $passphrase
        Write-Host "Created your commit signing key $(Get-Fingerprint $GitKey), protected by a random passphrase."
        Save-Passphrase $passphrase 'MicControl commit signing key'
        $passphrase = $null
    }

    $public = Get-PublicKey $GitKey
    if ($OnWindows) {
        Start-SshAgent
        Write-Host 'The SSH agent asks for the passphrase once (paste it from the clipboard or your password manager with'
        Write-Host 'a right-click); after that it keeps the key unlocked, so Git and Visual Studio never ask.'
        Invoke-Native $SshAdd @($GitKey)
        Clear-Clipboard
        $signingKey = "$GitKey.pub"
    }
    else {
        $signingKey = $GitKey
    }

    $allowed = Join-Path $SshDir 'allowed_signers'
    $line = "$Email $public"
    if (-not ((Test-Path $allowed) -and ((Get-Content $allowed) -contains $line))) {
        Add-Content -Path $allowed -Value $line
    }

    $settings = [ordered]@{
        'gpg.format'                  = 'ssh'
        'user.signingkey'             = $signingKey -replace '\\', '/'
        'gpg.ssh.program'             = $SshKeygen -replace '\\', '/'
        'gpg.ssh.allowedSignersFile'  = $allowed -replace '\\', '/'
        'commit.gpgsign'              = 'true'
        'tag.gpgsign'                 = 'true'
    }
    foreach ($name in $settings.Keys) {
        Invoke-Native git @('config', '--global', $name, $settings[$name])
    }

    $current = & git config --global user.email
    if (-not $current) {
        Invoke-Native git @('config', '--global', 'user.name', 'Chaotic Holon')
        Invoke-Native git @('config', '--global', 'user.email', $Email)
    }
    elseif ($current -ne $Email) {
        Write-Warning "Git's user.email is $current. GitHub only shows Verified when the commit's email is one of your account's verified addresses."
    }

    Add-ToGitHub $public "$env:COMPUTERNAME commits"
    Write-Host 'Done: new commits and tags are signed. Check one with: git log --show-signature -1'
}

function New-CloudKey {
    $dir = Join-Path ([IO.Path]::GetTempPath()) ('miccontrol-cloud-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory $dir | Out-Null
    try {
        $key = Join-Path $dir 'cloud_signing_ed25519'
        New-SshKey $key "$Email (cloud sessions)" ''
        Write-Host "Cloud signing key $(Get-Fingerprint $key)"
        Add-ToGitHub (Get-PublicKey $key) 'Claude cloud sessions'

        Copy-Text ([Convert]::ToBase64String([IO.File]::ReadAllBytes($key))) 'The private key (base64)'
        Write-Host ''
        Write-Host 'In claude.ai, open the cloud environment menu in a session''s title bar, then Edit, and add this'
        Write-Host 'environment variable (paste the value after the =):'
        Write-Host '  MICCONTROL_GIT_SIGNING_KEY='
        Write-Host 'Sessions started after that sign their commits.'
        Read-Host 'Press Enter once it is saved (this clears the clipboard and deletes the key from this PC)' | Out-Null
        Clear-Clipboard
    }
    finally {
        Remove-Item -Recurse -Force $dir
    }

    Write-Host 'To revoke it: delete "Claude cloud sessions" from github.com/settings/keys and remove the variable.'
}

function New-ReleaseKey {
    if (Test-Path $ReleaseKey) {
        throw "There's already a release key at $ReleaseKey. A second one needs a new name and a release that trusts both (see ReleaseKeys.cs)."
    }

    New-Item -ItemType Directory -Force (Split-Path $ReleaseKey) | Out-Null
    $passphrase = New-Passphrase
    New-SshKey $ReleaseKey "MicControl release key $(Get-Date -Format yyyy-MM)" $passphrase
    if (-not (Test-HasPassphrase $ReleaseKey)) {
        Remove-Item $ReleaseKey, "$ReleaseKey.pub"
        throw "The release key didn't get its passphrase; nothing was kept, run NewReleaseKey again."
    }

    Write-Host "Created the release key $(Get-Fingerprint $ReleaseKey), protected by a random passphrase. SignRelease asks"
    Write-Host 'for it at every release; the key file plus the passphrase is all anyone would need to sign an update'
    Write-Host 'that every MicControl installs.'
    Save-Passphrase $passphrase 'MicControl release key'
    $passphrase = $null
    Clear-Clipboard

    $public = Get-PublicKey $ReleaseKey
    Copy-Text $public 'The public key'
    Write-Host ''
    Write-Host "Release key $(Get-Fingerprint $ReleaseKey), saved as $ReleaseKey"
    Write-Host 'Next:'
    Write-Host '  1. Send the public key line to Claude (it is public: it goes into the app and docs/release_signers).'
    Write-Host '  2. Back up BOTH files of the key and the passphrase, apart from this PC (e.g. a password manager'
    Write-Host '     entry with the files attached, plus a USB stick in a drawer). Without them, installed copies'
    Write-Host '     can only get a new key from an update signed by this one.'
}

function Get-OpenSsl {
    $command = Get-Command openssl -ErrorAction SilentlyContinue
    if (-not $command) {
        throw 'The ML-DSA release key needs OpenSSL 3.5 or later: scoop install openssl, or winget install -e --id ShiningLight.OpenSSL.Light (then open a new terminal).'
    }

    $algorithms = & $command.Source list -signature-algorithms 2>$null
    if ($LASTEXITCODE -ne 0 -or -not ($algorithms -match 'ML-DSA-87')) {
        throw "$($command.Source) ($(& $command.Source version)) has no ML-DSA-87; it needs OpenSSL 3.5 or later."
    }

    return $command.Source
}

# The base64 body of each PEM block in a file (comment lines before them are skipped, as OpenSSL does). Wrap calls in
# @(...): PowerShell unrolls a one-element result to the string itself, and [0] of that is its first letter.
function Get-PemBodies([string]$Path) {
    $bodies = @()
    $current = $null
    foreach ($line in Get-Content $Path) {
        $line = $line.Trim()
        if ($line -like '-----BEGIN *') {
            $current = ''
        }
        elseif ($line -like '-----END *') {
            if ($null -ne $current) {
                $bodies += $current
            }

            $current = $null
        }
        elseif ($null -ne $current) {
            $current += $line
        }
    }

    return $bodies
}

function Set-Passphrase([string]$Passphrase) {
    [Environment]::SetEnvironmentVariable($PassphraseVariable, $Passphrase, 'Process')
}

function Clear-Passphrase {
    [Environment]::SetEnvironmentVariable($PassphraseVariable, $null, 'Process')
}

function Read-Passphrase([string]$Prompt) {
    $secure = Read-Host $Prompt -AsSecureString
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try {
        return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
    }
    finally {
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
    }
}

function Get-MLDsaFingerprint {
    $body = @(Get-PemBodies $MLDsaPublicKey)[0]
    $hash = [Security.Cryptography.SHA256]::Create()
    try {
        return 'SHA256:' + [Convert]::ToBase64String($hash.ComputeHash([Convert]::FromBase64String($body))).TrimEnd('=')
    }
    finally {
        $hash.Dispose()
    }
}

function New-MLDsaReleaseKey {
    if (Test-Path $MLDsaKey) {
        throw "There's already an ML-DSA release key at $MLDsaKey. A second one needs a new name and a release that trusts both (see ReleaseKeys.cs)."
    }

    $openssl = Get-OpenSsl
    New-Item -ItemType Directory -Force (Split-Path $MLDsaKey) | Out-Null

    # The passphrase is settled before any key exists: one the password manager generated, or one made here.
    # Every prompt is masked, so a paste in the wrong place never shows it.
    $passphrase = Read-Passphrase 'Paste a passphrase your password manager generated (right-click), or just press Enter to have one generated'
    if (-not $passphrase) {
        $passphrase = New-Passphrase
        Copy-Text $passphrase 'The generated passphrase'
        Write-Host 'Save it in your password manager now, as "MicControl ML-DSA release key".'
    }
    elseif ($passphrase.Length -lt 32) {
        throw 'That passphrase is shorter than 32 characters; use a generated one. Nothing was created.'
    }
    else {
        Write-Host 'Make sure it is saved in your password manager as "MicControl ML-DSA release key".'
    }

    # Proof that the password manager has it: it must be pasted back from there. An empty answer (a stray Enter
    # from the paste) just asks again.
    $confirmed = $false
    for ($try = 0; $try -lt 3 -and -not $confirmed; $try++) {
        $again = Read-Passphrase 'Paste it back from your password manager to confirm (right-click), then Enter'
        if (-not $again) {
            continue
        }

        if ($again -cne $passphrase) {
            Clear-Clipboard
            throw "That isn't the same passphrase. Nothing was created; run NewMLDsaReleaseKey again."
        }

        $confirmed = $true
    }

    Clear-Clipboard
    if (-not $confirmed) {
        throw 'No passphrase was pasted back. Nothing was created; run NewMLDsaReleaseKey again.'
    }

    Set-Passphrase $passphrase
    $passphrase = $null
    $again = $null
    $created = $false
    try {
        Invoke-Native $openssl @('genpkey', '-algorithm', 'ML-DSA-87', '-aes-256-cbc', '-pass', "env:$PassphraseVariable", '-out', $MLDsaKey)
        if ((Get-Content $MLDsaKey -TotalCount 1) -ne '-----BEGIN ENCRYPTED PRIVATE KEY-----') {
            throw "The ML-DSA release key didn't get its passphrase."
        }

        Invoke-Native $openssl @('pkey', '-in', $MLDsaKey, '-passin', "env:$PassphraseVariable", '-pubout', '-out', $MLDsaPublicKey)
        $created = $true
    }
    finally {
        Clear-Passphrase
        # Never leave a half-made key behind.
        if (-not $created) {
            Remove-Item $MLDsaKey, $MLDsaPublicKey -ErrorAction SilentlyContinue
            Write-Host 'Nothing was kept; run NewMLDsaReleaseKey again.'
        }
    }

    Write-Host 'Created the ML-DSA-87 release key, protected by that passphrase. SignRelease asks for it at every release,'
    Write-Host 'after the Ed25519 release key''s.'
    Write-Host ''
    Write-Host "ML-DSA-87 release key $(Get-MLDsaFingerprint), saved as $MLDsaKey"
    Write-Host "Public key (also in $MLDsaPublicKey; it is public: it goes into the app and $MLDsaSignersPath):"
    Get-Content $MLDsaPublicKey | Write-Host
    Write-Host 'Next: back up BOTH files of the key and the passphrase, apart from this PC, like the Ed25519 release key.'
}

# Signs with the Ed25519 release key. The passphrase is read here, masked (a * per character), and handed to
# ssh-keygen through SSH_ASKPASS, which asks a helper that prints it from this process's environment: it is never
# on a command line or on disk. A wrong or empty passphrase asks again, up to three times.
function Write-SshSignature([string]$File) {
    $helper = Join-Path ([IO.Path]::GetTempPath()) ('miccontrol-askpass-' + [guid]::NewGuid().ToString('N') + '.cmd')
    Set-Content -Path $helper -Encoding ASCII -Value '@powershell -NoProfile -NonInteractive -Command "[Console]::Out.WriteLine($env:MICCONTROL_SSH_PASSPHRASE)"'
    $saved = @{}
    foreach ($name in 'SSH_ASKPASS', 'SSH_ASKPASS_REQUIRE', 'DISPLAY') {
        $saved[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
    }

    try {
        [Environment]::SetEnvironmentVariable('SSH_ASKPASS', $helper, 'Process')
        [Environment]::SetEnvironmentVariable('SSH_ASKPASS_REQUIRE', 'force', 'Process')
        if (-not $saved['DISPLAY']) {
            [Environment]::SetEnvironmentVariable('DISPLAY', 'miccontrol', 'Process')
        }

        for ($try = 1; $try -le 3; $try++) {
            $passphrase = ''
            while (-not $passphrase) {
                $passphrase = Read-Passphrase 'Paste the passphrase saved as "MicControl release key" (right-click), then Enter'
            }

            [Environment]::SetEnvironmentVariable('MICCONTROL_SSH_PASSPHRASE', $passphrase, 'Process')
            $passphrase = $null
            Remove-Item "$File.sig" -ErrorAction SilentlyContinue
            & $SshKeygen -Y sign -f $ReleaseKey -n $Namespace $File
            $code = $LASTEXITCODE
            [Environment]::SetEnvironmentVariable('MICCONTROL_SSH_PASSPHRASE', $null, 'Process')
            if ($code -eq 0) {
                return
            }

            Write-Host 'ssh-keygen couldn''t use the key with that passphrase. Check you pasted "MicControl release key" (not the ML-DSA one).'
        }

        throw 'The Ed25519 release key wasn''t unlocked after three tries; nothing was published. Run SignRelease again.'
    }
    finally {
        [Environment]::SetEnvironmentVariable('MICCONTROL_SSH_PASSPHRASE', $null, 'Process')
        foreach ($name in $saved.Keys) {
            [Environment]::SetEnvironmentVariable($name, $saved[$name], 'Process')
        }

        Remove-Item $helper -ErrorAction SilentlyContinue
    }
}

function Get-Sha512Sums([string]$Path) {
    $entries = @{}
    foreach ($line in Get-Content $Path) {
        if ($line -match '^([0-9a-fA-F]{128}) [ *](.+)$') {
            $entries[$Matches[2]] = $Matches[1].ToLowerInvariant()
        }
        elseif ($line.Trim()) {
            throw "SHA512SUMS has a line that isn't a checksum: $line"
        }
    }

    return $entries
}

function Publish-Release {
    if ($Tag -cnotmatch '^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') {
        throw 'Give the release tag, e.g.: tools\Signing.ps1 SignRelease v1.0.0'
    }

    if (-not (Test-Path $ReleaseKey)) {
        throw "No release key at $ReleaseKey (restore your backup there, or run NewReleaseKey)."
    }

    if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
        throw 'SignRelease uses the GitHub CLI. Install it and sign in once: winget install --id GitHub.cli -e; gh auth login'
    }

    $release = & gh release view $Tag -R $Repository --json isDraft,assets,url | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0) {
        throw "There's no release for $Tag yet: wait for the Release workflow to finish."
    }

    if (-not $release.isDraft) {
        throw "$Tag is already published, and released files are final."
    }

    $names = @($release.assets | ForEach-Object { $_.name })
    foreach ($signature in 'SHA512SUMS.sig', $MLDsaSignatureName) {
        if ($names -contains $signature) {
            throw "The draft for $Tag already has a $signature; delete it from the draft to sign again."
        }
    }

    if ($names -notcontains 'SHA512SUMS') {
        throw "The draft for $Tag has no SHA512SUMS."
    }

    $dir = Join-Path ([IO.Path]::GetTempPath()) ('miccontrol-release-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory $dir | Out-Null
    try {
        Write-Host "Downloading the draft's files..."
        Invoke-Native gh @('release', 'download', $Tag, '-R', $Repository, '-D', $dir)

        $sums = Join-Path $dir 'SHA512SUMS'
        $listed = Get-Sha512Sums $sums
        foreach ($name in $names | Where-Object { $_ -ne 'SHA512SUMS' }) {
            if (-not $listed.ContainsKey($name)) {
                throw "$name is attached to the draft but not listed in SHA512SUMS."
            }
        }

        foreach ($name in $listed.Keys) {
            $file = Join-Path $dir $name
            if (-not (Test-Path $file)) {
                throw "SHA512SUMS lists $name, which isn't attached to the draft."
            }

            if ((Get-FileHash $file -Algorithm SHA512).Hash.ToLowerInvariant() -ne $listed[$name]) {
                throw "$name doesn't match its SHA512SUMS entry: don't publish this draft."
            }

            Write-Host "  $name matches SHA512SUMS"
        }

        # The key must be one this release trusts; docs/release_signers at the tag lists the same keys as ReleaseKeys.cs.
        $public = Get-PublicKey $ReleaseKey
        $signers = Join-Path $dir 'release_signers'
        & gh api "repos/$Repository/contents/$($SignersPath)?ref=$Tag" -H 'Accept: application/vnd.github.raw' | Set-Content -Path $signers
        $keyField = ($public -split ' ')[1]
        if (-not (Select-String -Path $signers -SimpleMatch $keyField -Quiet)) {
            throw "$Tag doesn't trust the key $ReleaseKey ($SignersPath at that tag doesn't list it), so its updater would refuse its own signature."
        }

        # The same for the ML-DSA key, once the tag's version trusts one: its updater then refuses releases without it.
        $mlDsaSigners = Join-Path $dir 'release_signers.ml-dsa-87.pem'
        $mlDsaTrusted = @()
        # Older tags have no such file (gh then fails). Windows PowerShell turns a native command's error output into a
        # terminating error under 'Stop', so not here.
        $ErrorActionPreference = 'Continue'
        $mlDsaFile = & gh api "repos/$Repository/contents/$($MLDsaSignersPath)?ref=$Tag" -H 'Accept: application/vnd.github.raw' 2>$null
        $found = $LASTEXITCODE -eq 0
        $ErrorActionPreference = 'Stop'
        if ($found) {
            $mlDsaFile | Set-Content -Path $mlDsaSigners
            $mlDsaTrusted = @(Get-PemBodies $mlDsaSigners)
        }

        $signMLDsa = $false
        if ($mlDsaTrusted.Count -gt 0 -or (Test-Path $MLDsaKey)) {
            if (-not (Test-Path $MLDsaKey)) {
                throw "$Tag trusts an ML-DSA release key, but there's none at $MLDsaKey."
            }

            if ($mlDsaTrusted -notcontains @(Get-PemBodies $MLDsaPublicKey)[0]) {
                throw "$Tag doesn't trust the ML-DSA key $MLDsaKey ($MLDsaSignersPath at that tag doesn't list it). Copies that trust it would refuse this release; add it to ReleaseKeys.cs and $MLDsaSignersPath first."
            }

            $openssl = Get-OpenSsl
            $signMLDsa = $true
        }

        Write-Host ''
        Write-Host "Passphrase 1 of 2: the Ed25519 release key $(Get-Fingerprint $ReleaseKey)."
        Write-SshSignature $sums

        # The same check the updater makes, by OpenSSH itself.
        if ((Test-Signature $signers "$sums.sig" $sums) -ne 0) {
            throw "The new signature doesn't verify against $SignersPath; nothing was published."
        }

        $mlDsaSignature = Join-Path $dir $MLDsaSignatureName
        if ($signMLDsa) {
            # An empty answer (a stray Enter from the paste) asks again.
            $passphrase = ''
            while (-not $passphrase) {
                Write-Host ''
                Write-Host "Passphrase 2 of 2: the ML-DSA-87 release key $(Get-MLDsaFingerprint)."
                $passphrase = Read-Passphrase 'Paste the passphrase saved as "MicControl ML-DSA release key" (right-click), then Enter'
            }

            Set-Passphrase $passphrase
            $passphrase = $null
            try {
                Invoke-Native $openssl @('pkeyutl', '-sign', '-inkey', $MLDsaKey, '-passin', "env:$PassphraseVariable", '-rawin', '-in', $sums, '-out', $mlDsaSignature, '-pkeyopt', "context-string:$Namespace")
            }
            finally {
                Clear-Passphrase
            }

            # The check the updater makes, by OpenSSL itself, against the key the tag lists.
            Invoke-Native $openssl @('pkeyutl', '-verify', '-pubin', '-inkey', $MLDsaPublicKey, '-rawin', '-in', $sums, '-sigfile', $mlDsaSignature, '-pkeyopt', "context-string:$Namespace")
        }

        $answer = Read-Host "Publish $Tag ($($release.url)) now? [y/N]"
        if ($answer -notmatch '^[yY]') {
            Write-Host 'Not published; the draft is unchanged.'
            return
        }

        $upload = @("$sums.sig")
        if ($signMLDsa) {
            $upload += $mlDsaSignature
        }

        Invoke-Native gh (@('release', 'upload', $Tag) + $upload + @('-R', $Repository))
        Invoke-Native gh @('release', 'edit', $Tag, '-R', $Repository, '--draft=false', '--latest')
        Write-Host "Published $Tag. Installed copies are offered it on their next update check."
    }
    finally {
        Remove-Item -Recurse -Force $dir
    }
}

function Show-Status {
    foreach ($key in @(@{ Name = 'Commit signing key'; Path = $GitKey }, @{ Name = 'Release key'; Path = $ReleaseKey })) {
        if (Test-Path $key.Path) {
            Write-Host "$($key.Name): $(Get-Fingerprint $key.Path)  ($($key.Path))"
        }
        else {
            Write-Host "$($key.Name): none"
        }
    }

    foreach ($name in 'gpg.format', 'user.signingkey', 'commit.gpgsign', 'tag.gpgsign', 'user.email') {
        Write-Host ("git {0}: {1}" -f $name, (& git config --global $name))
    }

    if ($OnWindows) {
        $service = Get-Service ssh-agent -ErrorAction SilentlyContinue
        $state = if ($service) { $service.Status } else { 'not installed' }
        Write-Host "SSH agent: $state"
    }

    if (Test-Path $MLDsaKey) {
        Write-Host "ML-DSA release key: $(Get-MLDsaFingerprint)  ($MLDsaKey)"
    }
    else {
        Write-Host 'ML-DSA release key: none'
    }

    $openssl = Get-Command openssl -ErrorAction SilentlyContinue
    $opensslState = if ($openssl) { & $openssl.Source version } else { 'not installed (needed for the ML-DSA release key)' }
    Write-Host "OpenSSL: $opensslState"

    $gh = if (Get-Command gh -ErrorAction SilentlyContinue) { 'installed' } else { 'not installed (needed for SignRelease)' }
    Write-Host "GitHub CLI: $gh"
}

switch ($Action) {
    'GitSigning' { Enable-GitSigning }
    'CloudKey' { New-CloudKey }
    'NewReleaseKey' { New-ReleaseKey }
    'NewMLDsaReleaseKey' { New-MLDsaReleaseKey }
    'SignRelease' { Publish-Release }
    'Status' { Show-Status }
}

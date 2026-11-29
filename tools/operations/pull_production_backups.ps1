#Requires -Version 5.1
[CmdletBinding()]
param(
    [string]$Destination = 'D:\Backups\MyShoppingList',
    [string]$IdentityFile,
    [string]$KnownHostsFile,
    [switch]$Initialize,
    [string]$Decrypt
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security
$root = [IO.Path]::GetFullPath($Destination)
if (-not (Test-Path -LiteralPath $root)) { $null = New-Item -ItemType Directory -Path $root }
if ((Get-Item -LiteralPath $root).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Backup root must not be a reparse point.' }
$owner = [Security.Principal.WindowsIdentity]::GetCurrent().Name
& icacls.exe $root /inheritance:r /grant:r "${owner}:(OI)(CI)F" 'SYSTEM:(OI)(CI)F' | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Could not restrict local backup permissions.' }
$lock = [IO.File]::Open((Join-Path $root '.pull.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    # Only stale, uniquely named partial files owned by this pull protocol are removed.
    foreach ($partial in Get-ChildItem -LiteralPath $root -File -Filter '*.part') {
        if ($partial.Name -match '^[0-9]{8}T[0-9]{6}Z\.[a-f0-9]{32}\.part$' -and $partial.LastWriteTimeUtc -lt [DateTime]::UtcNow.AddDays(-1) -and -not ($partial.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Remove-Item -LiteralPath $partial.FullName
        }
    }
    $thumbFile = Join-Path $root 'recipient-thumbprint.txt'
    if ($Initialize) {
        if (Test-Path -LiteralPath $thumbFile) { throw 'Recipient already initialized; explicit rotation required.' }
        $cert = New-SelfSignedCertificate -Subject 'CN=MyShoppingList Backup Recovery' -CertStoreLocation 'Cert:\CurrentUser\My' -KeyAlgorithm RSA -KeyLength 3072 -KeyExportPolicy Exportable -KeyUsage KeyEncipherment,DataEncipherment -NotAfter (Get-Date).AddYears(10)
        [IO.File]::WriteAllText($thumbFile, $cert.Thumbprint, [Text.Encoding]::ASCII)
        $pem = "-----BEGIN CERTIFICATE-----`n" + [Convert]::ToBase64String($cert.RawData, [Base64FormattingOptions]::InsertLineBreaks) + "`n-----END CERTIFICATE-----`n"
        [IO.File]::WriteAllText((Join-Path $root 'backup-recipient.pem'), $pem, [Text.Encoding]::ASCII)
        Write-Output 'Recipient initialized in the current Windows user certificate store. Only backup-recipient.pem may be installed on the VPS. Export a password-protected recovery PFX separately before relying on these backups.'
        return
    }
    if (-not (Test-Path -LiteralPath $thumbFile)) { throw 'Initialize the Windows recipient first.' }
    $thumb = ([IO.File]::ReadAllText($thumbFile)).Trim()
    if ($thumb -notmatch '^[A-Fa-f0-9]{40}$') { throw 'Invalid recipient thumbprint.' }
    $cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$thumb"
    if (-not $cert.HasPrivateKey) { throw 'Recovery private key unavailable to this Windows user.' }
    function Verify-Package([string]$Package, [string]$ExpectedStamp) {
        # Decrypt only inside the owner-protected destination. Never extract archive paths.
        $temporary = Join-Path $root ([Guid]::NewGuid().ToString('N') + '.verify.tar')
        try {
            $cms = New-Object Security.Cryptography.Pkcs.EnvelopedCms
            $cms.Decode([IO.File]::ReadAllBytes($Package))
            $certs = New-Object Security.Cryptography.X509Certificates.X509Certificate2Collection
            $null = $certs.Add($cert)
            $cms.Decrypt($certs)
            [IO.File]::WriteAllBytes($temporary, $cms.ContentInfo.Content)
            $members = @(& tar.exe -tf $temporary)
            if ($LASTEXITCODE -ne 0 -or $members.Count -ne 4 -or (@($members | Sort-Object) -join ',') -ne 'database.dump,keys-config.tgz,manifest.json,tables.jsonl') { throw 'Invalid backup archive members.' }
            $manifest = (& tar.exe -xOf $temporary manifest.json) -join "`n" | ConvertFrom-Json
            if ($LASTEXITCODE -ne 0 -or $manifest.version -ne 1 -or $manifest.stamp -ne $ExpectedStamp -or (@($manifest.files.PSObject.Properties.Name | Sort-Object) -join ',') -ne 'database.dump,keys-config.tgz,tables.jsonl') { throw 'Invalid backup manifest.' }
            foreach ($name in @('database.dump', 'keys-config.tgz', 'tables.jsonl')) {
                $expectedHash = [string]$manifest.files.$name
                if ($expectedHash -notmatch '^[a-f0-9]{64}$') { throw 'Invalid manifest checksum.' }
                $info = New-Object Diagnostics.ProcessStartInfo
                $info.FileName = (Get-Command tar.exe).Source
                $info.Arguments = '-xOf "' + $temporary + '" ' + $name
                $info.UseShellExecute = $false; $info.CreateNoWindow = $true
                $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true
                $process = New-Object Diagnostics.Process; $process.StartInfo = $info
                $null = $process.Start(); $errors = $process.StandardError.ReadToEndAsync()
                $sha = [Security.Cryptography.SHA256]::Create()
                try { $hash = ([BitConverter]::ToString($sha.ComputeHash($process.StandardOutput.BaseStream))).Replace('-', '').ToLowerInvariant() } finally { $sha.Dispose() }
                if (-not $process.WaitForExit(30000)) { $process.Kill(); throw 'Archive verification timed out.' }
                if ($process.ExitCode -ne 0 -or $hash -ne $expectedHash) { throw 'Backup member integrity check failed.' }
                $process.Dispose()
            }
        } finally { if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary } }
    }
    if ($Decrypt) {
        $path = [IO.Path]::GetFullPath($Decrypt)
        if (-not $path.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase) -or [IO.Path]::GetFileName($path) -notmatch '^[0-9]{8}T[0-9]{6}Z\.p7m$') { throw 'Select a downloaded backup within the destination.' }
        Verify-Package $path ([IO.Path]::GetFileNameWithoutExtension($path))
        $out = [IO.Path]::ChangeExtension($path, '.tar')
        if (Test-Path -LiteralPath $out) { throw 'Refusing to overwrite a decrypted archive.' }
        $envelope = New-Object Security.Cryptography.Pkcs.EnvelopedCms
        $envelope.Decode([IO.File]::ReadAllBytes($path))
        $collection = New-Object Security.Cryptography.X509Certificates.X509Certificate2Collection
        $null = $collection.Add($cert)
        $envelope.Decrypt($collection)
        [IO.File]::WriteAllBytes($out, $envelope.ContentInfo.Content)
        Write-Output 'Decrypted archive created in the protected backup directory. Verify its manifest before recovery; never restore over a live database.'
        return
    }
    if (-not $IdentityFile -or -not $KnownHostsFile) { throw 'Explicit backup-only identity and pinned known-hosts files are required.' }
    foreach ($p in @($IdentityFile, $KnownHostsFile)) { if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { throw 'SSH configuration file missing.' } }
    function Remote([string]$Command, [string]$OutputFile) {
        # All arguments are fixed or validated. Pass paths with Windows command-line quoting.
        foreach ($p in @($IdentityFile, $KnownHostsFile)) { if ($p.Contains('"') -or $p.Contains("`n") -or $p.Contains("`r")) { throw 'Invalid SSH path.' } }
        $info = New-Object Diagnostics.ProcessStartInfo
        $info.FileName = (Get-Command ssh.exe).Source
        $info.Arguments = '-T -o BatchMode=yes -o IdentitiesOnly=yes -o StrictHostKeyChecking=yes -o ConnectTimeout=15 -o ServerAliveInterval=15 -o ServerAliveCountMax=3 -i "' + $IdentityFile + '" -o "UserKnownHostsFile=' + $KnownHostsFile + '" msl-backup-pull@139.99.238.160 "' + $Command + '"'
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
        $process = New-Object Diagnostics.Process
        $process.StartInfo = $info
        $null = $process.Start()
        $errors = $process.StandardError.ReadToEndAsync()
        if ($OutputFile) {
            $stream = [IO.File]::Open($OutputFile, 'CreateNew', 'Write', 'None')
            try { $copy = $process.StandardOutput.BaseStream.CopyToAsync($stream); if (-not $copy.Wait(600000)) { $process.Kill(); throw 'Backup download timed out.' } } finally { $stream.Dispose() }
            $text = $null
        } else {
            $read = $process.StandardOutput.ReadToEndAsync()
            if (-not $read.Wait(600000)) { $process.Kill(); throw 'Backup request timed out.' }
            $text = $read.Result
        }
        if (-not $process.WaitForExit(30000)) { $process.Kill(); throw 'Backup SSH request did not finish.' }
        if ($process.ExitCode -ne 0) { throw 'Backup SSH request failed; retry when connectivity is available.' }
        $process.Dispose()
        return $text
    }
    $catalog = (Remote 'list' '') | ConvertFrom-Json
    if ($catalog.version -ne 1) { throw 'Unsupported catalog.' }
    foreach ($stamp in $catalog.sets) {
        if ($stamp -notmatch '^[0-9]{8}T[0-9]{6}Z$') { throw 'Invalid catalog set.' }
        $expected = (Remote "checksum $stamp" '').Trim()
        if ($expected -notmatch '^[a-f0-9]{64}$') { throw 'Invalid remote checksum.' }
        $target = Join-Path $root ($stamp + '.p7m')
        if (Test-Path -LiteralPath $target) {
            if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expected) { throw 'Existing backup differs; preserved for inspection.' }
            Verify-Package $target $stamp
            continue
        }
        $part = Join-Path $root ($stamp + '.' + [Guid]::NewGuid().ToString('N') + '.part')
        try {
            $null = Remote "fetch $stamp" $part
            if ((Get-FileHash -LiteralPath $part -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expected) { throw 'Downloaded backup checksum mismatch.' }
            Verify-Package $part $stamp
            [IO.File]::Move($part, $target)
            [IO.File]::WriteAllText(($target + '.sha256'), ($expected + '  ' + [IO.Path]::GetFileName($target) + "`n"), [Text.Encoding]::ASCII)
            Write-Output "Verified encrypted backup: $stamp"
        } finally { if (Test-Path -LiteralPath $part) { Remove-Item -LiteralPath $part } }
    }
    Write-Output 'Pull complete. No local copies were pruned. VPS operations do not depend on this task.'
} finally { $lock.Dispose() }

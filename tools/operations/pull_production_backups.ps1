#Requires -Version 5.1
[CmdletBinding()]
param(
    [string]$Destination = 'D:\Backups\MyShoppingList',
    [string]$IdentityFile,
    [string]$KnownHostsFile,
    [switch]$Initialize,
    [string]$Decrypt,
    [string]$VerifyOnly,
    [scriptblock]$VerifiedAction
)
$ErrorActionPreference = 'Stop'
function Test-BackupArchive([byte[]]$Bytes, [string]$Stamp) {
    # Isolated Python reads an in-memory tar. No member is extracted to a path.
    $code = @'
import hashlib, io, json, sys, tarfile
def unique(pairs):
    if len(dict(pairs)) != len(pairs):
        raise ValueError()
    return dict(pairs)
def verify():
    data = sys.stdin.buffer.read(268435457)
    if len(data) > 268435456:
        return False
    names = {'database.dump','keys-config.tgz','tables.jsonl'}
    hashes = {}
    manifest = None
    with tarfile.open(fileobj=io.BytesIO(data), mode='r:') as tar:
        for item in tar:
            if item.type not in (b'0',b'\0') or item.sparse or not 0 < item.size <= len(data):
                return False
            if item.name == 'manifest.json' and manifest is None and item.size < 8192:
                manifest = json.loads(tar.extractfile(item).read(), object_pairs_hook=unique)
            elif item.name in names and item.name not in hashes:
                hashes[item.name] = hashlib.file_digest(tar.extractfile(item), 'sha256').hexdigest()
            else:
                return False
        if any(data[tar.offset:]):
            return False
    return (set(hashes) == names and manifest == {'version':1,'stamp':sys.argv[1],'files':hashes})
sys.exit(0 if verify() else 1)
'@
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = (Get-Command python.exe | Select-Object -First 1).Source
    $info.Arguments = '-I -B -c "' + $code + '" ' + $Stamp
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardError = $true
    # Windows PowerShell inherits the console preamble for redirected stdin.
    $previousEncoding = [Console]::InputEncoding
    try {
        [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
        $proc = [Diagnostics.Process]::Start($info)
    } finally { [Console]::InputEncoding = $previousEncoding }
    try {
        $errors = $proc.StandardError.ReadToEndAsync()
        $proc.StandardInput.BaseStream.Write($Bytes,0,$Bytes.Length)
        $proc.StandardInput.BaseStream.Close()
        if (-not $proc.WaitForExit(60000) -or $proc.ExitCode -ne 0) { throw 'Backup archive integrity check failed.' }
    } finally {
        if (-not $proc.HasExited) { $proc.Kill() }
        $proc.Dispose()
    }
}

function Read-Bounded([IO.Stream]$Source, [IO.Stream]$Sink, [long]$Limit) {
    $buffer = New-Object byte[] 65536
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $total = 0L
    while ($true) {
        $read = $Source.ReadAsync($buffer,0,$buffer.Length)
        if (-not $read.Wait(60000) -or $timer.Elapsed.TotalMinutes -gt 10) { throw 'Backup download timed out.' }
        if (!$read.Result) { break }
        $total += $read.Result
        if ($total -gt $Limit) { throw 'Backup response too large.' }
        $Sink.Write($buffer,0,$read.Result)
    }
}

function Assert-Receipt([string]$Stamp,[string]$Hash,[string]$Reply) {
    if ($Stamp -cnotmatch '^[0-9]{8}T[0-9]{6}Z\z' -or $Hash -cnotmatch '^[a-f0-9]{64}\z' -or $Reply.Trim() -cne 'ok') {
        throw 'Backup acknowledgement refused.'
    }
}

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
        $file = Get-Item -LiteralPath $Package
        if ($file.Length -gt 256MB -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unsafe package.' }
        $cms = New-Object Security.Cryptography.Pkcs.EnvelopedCms
        $cms.Decode([IO.File]::ReadAllBytes($Package))
        $certs = New-Object Security.Cryptography.X509Certificates.X509Certificate2Collection
        $null = $certs.Add($cert)
        $cms.Decrypt($certs)
        Test-BackupArchive $cms.ContentInfo.Content $ExpectedStamp
        if ($VerifyOnly -and $VerifiedAction) { & $VerifiedAction $cms.ContentInfo.Content }
    }
    if ($VerifyOnly) {
        $path = [IO.Path]::GetFullPath($VerifyOnly)
        if ([IO.Path]::GetDirectoryName($path) -ne $root -or [IO.Path]::GetFileName($path) -cnotmatch '^[0-9]{8}T[0-9]{6}Z\.p7m\z') { throw 'Select a protected backup.' }
        if ((Get-FileHash -LiteralPath $path).Hash -ne ([IO.File]::ReadAllText($path+'.sha256') -split ' ')[0]) { throw 'Local checksum mismatch.' }
        Verify-Package $path ([IO.Path]::GetFileNameWithoutExtension($path))
        return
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
        $info.Arguments = '-T -o ClearAllForwardings=yes -o ForwardAgent=no -o UpdateHostKeys=no -o BatchMode=yes -o IdentitiesOnly=yes -o StrictHostKeyChecking=yes -o ConnectTimeout=15 -o ServerAliveInterval=15 -o ServerAliveCountMax=3 -i "' + $IdentityFile + '" -o "UserKnownHostsFile=' + $KnownHostsFile + '" msl-backup-pull@139.99.238.160 "' + $Command + '"'
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
        $process = New-Object Diagnostics.Process
        $process.StartInfo = $info
        $null = $process.Start()
        $errors = $process.StandardError.ReadToEndAsync()
        try {
            if ($OutputFile) {
                $stream = [IO.File]::Open($OutputFile, 'CreateNew', 'Write', 'None')
                try { Read-Bounded $process.StandardOutput.BaseStream $stream 256MB } finally { $stream.Dispose() }
                $text = $null
            } else {
                $stream = New-Object IO.MemoryStream
                try {
                    Read-Bounded $process.StandardOutput.BaseStream $stream 64KB
                    $text = [Text.Encoding]::ASCII.GetString($stream.ToArray())
                } finally { $stream.Dispose() }
            }
            if (-not $process.WaitForExit(30000) -or $process.ExitCode -ne 0) { throw 'Backup SSH request failed.' }
            return $text
        } finally {
            if (-not $process.HasExited) { $process.Kill() }
            $process.Dispose()
        }
    }
    $catalog = (Remote 'list' '') | ConvertFrom-Json
    if ($catalog.version -ne 1 -or !$catalog.sets.Count -or $catalog.sets.Count -gt 128 -or (($catalog.sets | Sort-Object -Unique) -join ',') -cne ($catalog.sets -join ',')) { throw 'Unsupported catalog.' }
    foreach ($stamp in $catalog.sets) {
        if ($stamp -notmatch '^[0-9]{8}T[0-9]{6}Z$') { throw 'Invalid catalog set.' }
        $expected = (Remote "checksum $stamp" '').Trim()
        if ($expected -notmatch '^[a-f0-9]{64}$') { throw 'Invalid remote checksum.' }
        $target = Join-Path $root ($stamp + '.p7m')
        if (Test-Path -LiteralPath $target) {
            if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expected) { throw 'Existing backup differs; preserved for inspection.' }
            if (!(Test-Path -LiteralPath ($target+'.sha256'))) {
                [IO.File]::WriteAllText(($target+'.sha256'), ($expected + '  ' + $stamp + ".p7m`n"), [Text.Encoding]::ASCII)
            }
            if (([IO.File]::ReadAllText($target+'.sha256') -split ' ')[0] -ne $expected) { throw 'Existing sidecar differs.' }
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
    Assert-Receipt $stamp $expected (Remote "ack $stamp $expected" '')
    $receipt = Join-Path $root 'last-success.json'
    $temp = $receipt + '.new'
    [IO.File]::WriteAllText($temp, (@{stamp=$stamp;sha256=$expected;verified=[DateTime]::UtcNow.ToString('o')} | ConvertTo-Json))
    if (Test-Path -LiteralPath $receipt) { [IO.File]::Replace($temp,$receipt,[Management.Automation.Language.NullString]::Value) } else { [IO.File]::Move($temp,$receipt) }
    Write-Output 'Pull complete. No local copies were pruned. VPS operations do not depend on this task.'
} finally { $lock.Dispose() }

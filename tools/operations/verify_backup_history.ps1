# Called by verify_backup_restore.ps1 only after operator comparison with the VPS index.
param(
    [Parameter(Mandatory=$true)][string]$Package,
    [Parameter(Mandatory=$true)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$Expected,
    [Parameter(Mandatory=$true)][scriptblock]$Verify,
    [switch]$CloudCopy
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security
$base = 'D:\Backups\MyShoppingList'
$directory = Join-Path $base 'History'
$file = [IO.Path]::GetFullPath($Package)
$parents = @()
if ($CloudCopy) {
    $parent='D:\Backups\Cloud\RecoveryTests\myshoppinglist'
    $parents=@('D:\Backups\Cloud','D:\Backups\Cloud\RecoveryTests',$parent)
    $stamp=[IO.Path]::GetFileNameWithoutExtension($file)
    if ($stamp -ceq 'recovery') { $stamp='history'; $name='recovery.p7m' }
    elseif ($stamp -cmatch '^[0-9]{8}T[0-9]{6}Z\z') { $name=$stamp+'.p7m' }
    else { throw 'Invalid recovery identity.' }
    $directory=Join-Path $parent $stamp
} else { $name='recovery.p7m' }
if ($file -ne (Join-Path $directory $name)) { throw 'Use the protected recovery package.' }
foreach ($path in @($base,$directory,$file)+$parents) {
    if ((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected reparse point.' }
}
if ((Get-Item -LiteralPath $file).Length -gt 256MB) { throw 'Oversized history package.' }
$watch=[Diagnostics.Stopwatch]::StartNew()
$bytes=[IO.File]::ReadAllBytes($file)
$sha=[Security.Cryptography.SHA256]::Create()
try { $hash=[BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-','') } finally { $sha.Dispose() }
if ($hash -ne $Expected) { throw 'History source digest mismatch.' }
if($CloudCopy){ "IntegrityMs=$($watch.ElapsedMilliseconds)"; $watch.Restart() }
$thumb=[IO.File]::ReadAllText((Join-Path $base 'recipient-thumbprint.txt')).Trim()
if ($thumb -notmatch '^[a-f0-9]{40}$') { throw 'Invalid certificate reference.' }
$certificate=Get-Item -LiteralPath "Cert:\CurrentUser\My\$thumb"
if (!$certificate.HasPrivateKey) { throw 'Recovery identity unavailable.' }
$collection=New-Object Security.Cryptography.X509Certificates.X509Certificate2Collection
$null=$collection.Add($certificate)
$envelope=New-Object Security.Cryptography.Pkcs.EnvelopedCms
$envelope.Decode($bytes)
$envelope.Decrypt($collection)
if($CloudCopy){ "DecryptionMs=$($watch.ElapsedMilliseconds)" }
& $Verify $envelope.ContentInfo.Content

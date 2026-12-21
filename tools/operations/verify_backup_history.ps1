# Called by verify_backup_restore.ps1 only after operator comparison with the VPS index.
param(
    [Parameter(Mandatory=$true)][string]$Package,
    [Parameter(Mandatory=$true)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$Expected,
    [Parameter(Mandatory=$true)][scriptblock]$Verify
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security
$base = 'D:\Backups\MyShoppingList'
$directory = Join-Path $base 'History'
$file = [IO.Path]::GetFullPath($Package)
if ($file -ne (Join-Path $directory 'recovery.p7m')) { throw 'Use the protected history package.' }
foreach ($path in $base,$directory,$file) {
    if ((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected reparse point.' }
}
if ((Get-Item -LiteralPath $file).Length -gt 256MB) { throw 'Oversized history package.' }
$bytes=[IO.File]::ReadAllBytes($file)
$sha=[Security.Cryptography.SHA256]::Create()
try { $hash=[BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-','') } finally { $sha.Dispose() }
if ($hash -ne $Expected) { throw 'History source digest mismatch.' }
$thumb=[IO.File]::ReadAllText((Join-Path $base 'recipient-thumbprint.txt')).Trim()
if ($thumb -notmatch '^[a-f0-9]{40}$') { throw 'Invalid certificate reference.' }
$certificate=Get-Item -LiteralPath "Cert:\CurrentUser\My\$thumb"
if (!$certificate.HasPrivateKey) { throw 'Recovery identity unavailable.' }
$collection=New-Object Security.Cryptography.X509Certificates.X509Certificate2Collection
$null=$collection.Add($certificate)
$envelope=New-Object Security.Cryptography.Pkcs.EnvelopedCms
$envelope.Decode($bytes)
$envelope.Decrypt($collection)
& $Verify $envelope.ContentInfo.Content

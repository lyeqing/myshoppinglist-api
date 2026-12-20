# Load only pure functions. Never contact the host, certificate store or task.
$ErrorActionPreference = 'Stop'
$source = Get-Content (Join-Path $PSScriptRoot 'pull_production_backups.ps1') -Raw
$ast = [Management.Automation.Language.Parser]::ParseInput($source,[ref]$null,[ref]$null)
foreach ($name in 'Read-Bounded','Assert-Receipt','Test-BackupArchive') {
    $node = $ast.Find({ param($item) $item -is [Management.Automation.Language.FunctionDefinitionAst] -and $item.Name -eq $name }, $true)
    . ([scriptblock]::Create($node.Extent.Text))
}
function Reject([scriptblock]$Action) {
    try { & $Action } catch { return }
    throw 'Unexpected acceptance.'
}
$python = (Get-Command python.exe | Select-Object -First 1).Source
& $python -I -B -c "import sys,hashlib; print(sys.version); sys.exit(0 if hasattr(hashlib,'file_digest') else 1)"
if ($LASTEXITCODE) { throw 'Backup verifier requires Python 3.11 or newer.' }
$stamp='20261220T010203Z'
Assert-Receipt $stamp ('a'*64) 'ok'
Reject { Assert-Receipt $stamp ('a'*64) 'no' }
Reject { Assert-Receipt '../' ('a'*64) 'ok' }
Reject { Read-Bounded ([IO.MemoryStream]::new([byte[]](1,2,3))) ([IO.MemoryStream]::new()) 2 }
$code=@'
import tarfile,io,hashlib,json,sys,base64
data = io.BytesIO()
with tarfile.open(fileobj=data,mode='w') as tar:
    files = {n:b'x' for n in ['database.dump','keys-config.tgz','tables.jsonl']}
    files['manifest.json']=json.dumps(dict(version=1,stamp='20261220T010203Z',files={k:hashlib.sha256(v).hexdigest() for k,v in files.items()})).encode()
    if sys.argv[1]=='unknown':
        files['../extra']=b'x'
    if sys.argv[1]=='tamper':
        files['database.dump']=b'y'
    for k,v in files.items():
        item=tarfile.TarInfo(k)
        item.size=len(v)
        tar.addfile(item,io.BytesIO(v))
print(base64.b64encode(data.getvalue()).decode())
'@
foreach ($mode in 'valid','tamper','unknown') {
    $encoded = & $python -I -B -c $code $mode
    if ($LASTEXITCODE -or !$encoded) { throw "Fixture generation failed for $mode" }
    $bytes=[Convert]::FromBase64String($encoded)
    if ($bytes.Length -lt 1024) { throw 'Truncated synthetic archive.' }
    if ($mode -eq 'valid') {
        $initial = [Console]::InputEncoding
        try {
            foreach ($bom in $true,$false) {
                [Console]::InputEncoding = [Text.UTF8Encoding]::new($bom)
                Test-BackupArchive $bytes $stamp
                if ([Console]::InputEncoding.GetPreamble().Length -ne (3 * [int]$bom)) { throw 'Input encoding was not restored.' }
            }
        } finally { [Console]::InputEncoding = $initial }
    }
    else { Reject { Test-BackupArchive $bytes $stamp } }
}
'Windows backup validation passed.'

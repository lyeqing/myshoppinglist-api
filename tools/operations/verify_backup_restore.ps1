param([Parameter(Mandatory=$true)][string]$PostgresBin, [string]$Package, [switch]$AllowEmptyLegacyKeyring, [string]$HistoryDigest, [string]$CloudDigest)
$ErrorActionPreference='Stop'
if ($CloudDigest -and ($HistoryDigest -or $AllowEmptyLegacyKeyring)) { throw 'Select one verification mode.' }
if (($HistoryDigest -or $CloudDigest -or $AllowEmptyLegacyKeyring) -and !$Package) { throw 'Select a recovery package.' }
if ($Package) {
    $mode = if ($HistoryDigest) { 'history' } elseif ($AllowEmptyLegacyKeyring) { 'legacy' } else { 'regular' }
    if ($CloudDigest) {
        $mode = [IO.Path]::GetFileNameWithoutExtension($Package)
        if ($mode -ceq 'recovery') { $mode='history' }
        elseif ($mode -cnotmatch '^[0-9]{8}T[0-9]{6}Z\z') { throw 'Invalid recovery identity.' }
    }
    $recovery = @'
import time
import sys, os, io, tarfile, json, secrets, tempfile, subprocess, socket, pathlib, re, hashlib, ssl
from pathlib import Path

root = Path(sys.argv[2])
bin = Path(sys.argv[1]).resolve(strict=True)
env = {k:v for k,v in os.environ.items() if not k.upper().startswith('PG')}
env.update(PGHOST='127.0.0.1',PGUSER='rehearsal',PGDATABASE='postgres',
           PGPASSWORD=secrets.token_urlsafe(40),PGCLIENTENCODING='UTF8',PGCONNECT_TIMEOUT='5')
def run(exe, *args, data=None, timeout=120):
    return subprocess.run([bin / (exe+'.exe'), *args], input=data,
        stdin=subprocess.DEVNULL if data is None else None, stdout=subprocess.DEVNULL if exe == 'pg_ctl' else subprocess.PIPE,
        stderr=subprocess.DEVNULL, env=env, check=True, timeout=timeout).stdout
def sql(statement):
    return run('psql','-XqAtw','-v','ON_ERROR_STOP=1',data=statement.encode()).decode().strip()
def require(test):
    if not test:
        raise ValueError()
def check_config(data):
    paths = set()
    count = 0
    size = 0
    cert = False
    with tarfile.open(fileobj=io.BytesIO(data), mode='r|gz') as tar:
        for item in tar:
            path = pathlib.PurePosixPath(item.name)
            size += item.size
            require(item.name == str(path) and '..' not in path.parts and '\\' not in item.name
                    and path not in paths and len(paths) < 2048 and size < 32*1024**2
                    and (path.is_relative_to('etc/myshoppinglist') or path.is_relative_to('var/lib/myshoppinglist/keys'))
                    and (item.isdir() or item.type in (b'0', b'\0')))
            paths.add(path)
            if item.isdir():
                continue
            if item.name == 'etc/myshoppinglist/backup-recipient.pem':
                cert = ssl.PEM_cert_to_DER_cert(tar.extractfile(item).read().decode().strip()) == ssl.PEM_cert_to_DER_cert((root/'backup-recipient.pem').read_text().strip())
            if path.parent == pathlib.PurePosixPath('var/lib/myshoppinglist/keys') and re.fullmatch(r'key-[a-f0-9-]{36}\.xml',path.name):
                import xml.etree.ElementTree as xml
                key = xml.fromstring(tar.extractfile(item).read())
                require(key.tag == 'key' and key.get('id') == path.stem[4:])
                count += 1
    require(cert and pathlib.PurePosixPath('var/lib/myshoppinglist/keys') in paths and pathlib.PurePosixPath('etc/myshoppinglist/backend.env') in paths)
    return count
def unique(items):
    require(len(items)==len(dict(items)))
    return dict(items)

def verify_history(data):
    started = time.monotonic()
    contents = {}
    with tarfile.open(fileobj=io.BytesIO(data), mode='r:') as tar:
        for info in tar:
            name = info.name
            require(info.type in (b'0',b'\0') and not info.sparse and name not in contents
                    and len(contents)<50 and 0<=info.size<=len(data)
                    and re.fullmatch(r'[A-Za-z0-9_./-]+',name)
                    and all(p not in ('','.','..') for p in name.split('/')))
            contents[name] = tar.extractfile(info).read()
        require(not any(data[tar.offset:]))
    manifest=json.loads(contents.pop('manifest.json'),object_pairs_hook=unique)
    require(manifest['version']==1 and len(contents)==49)
    require(manifest['files']=={n:hashlib.sha256(v).hexdigest() for n,v in contents.items()})
    require(re.fullmatch(r'msl_refresh_rehearsal_[0-9]{14}',manifest['database']))
    cut=manifest['cutover']
    require(re.fullmatch(r'cutover-[0-9]{8}T[0-9]{6}Z\.dump',cut))
    setup=set(contents)-{cut,'rehearsal.dump','rehearsal.jsonl'}
    require(len(setup)==46 and len({n.split('/')[1] for n in setup})==8
            and all(n.startswith('setup/') for n in setup))
    original='setup/'+cut[:-5]+'/'
    require(contents[cut]==contents[original+'MyShoppingList.dump'])
    print('HistoryValidationMs=%d' % round((time.monotonic()-started)*1000))
    print('Verified 46 historical files across 8 setup directories')
    for name,source in [(cut,original+'tables.jsonl'),('rehearsal.dump','rehearsal.jsonl')]:
        print('Cutover' if name==cut else 'Residual rehearsal')
        restore(contents[name],[json.loads(line) for line in contents[source].splitlines()],0)

def recover():
    require(run('pg_restore','--version').split()[2].startswith(b'18.'))
    data = sys.stdin.buffer.read(268435457)
    require(len(data)<=268435456)
    if sys.argv[3]=='history':
        return verify_history(data)
    with tarfile.open(fileobj=io.BytesIO(data),mode='r:') as tar:
        if sys.argv[3] not in ('regular','legacy'):
            names={'database.dump','tables.jsonl','keys-config.tgz'}
            hashes={}
            manifest=None
            for member in tar:
                require(member.type in (b'0',b'\0') and not member.sparse and 0<member.size<=len(data))
                if member.name=='manifest.json' and manifest is None and member.size<8192:
                    manifest=json.loads(tar.extractfile(member).read(),object_pairs_hook=unique)
                else:
                    require(member.name in names and member.name not in hashes)
                    hashes[member.name]=hashlib.file_digest(tar.extractfile(member),'sha256').hexdigest()
            require(not any(data[tar.offset:]) and set(hashes)==names)
            require(manifest==dict(version=1,stamp=sys.argv[3],files=hashes))
        expected = [json.loads(line) for line in tar.extractfile('tables.jsonl').read().splitlines()]
        checking = time.monotonic()
        keys = check_config(tar.extractfile('keys-config.tgz').read())
        print('ConfigMs=%d' % round((time.monotonic()-checking)*1000))
        dump = tar.extractfile('database.dump').read()
        if not keys:
            require(sys.argv[3]=='legacy' and expected and 'schema' not in expected[0])
            print('DATABASE ONLY: no archived key file')
    restore(dump,expected,keys)

def restore(dump,expected,keys):
    require(expected)
    query = r"""
SET LOCAL TIME ZONE 'UTC';
SELECT format('SELECT json_build_object(''schema'',%L,''table'',%L,''rows'',count(*),''hash'',md5(COALESCE(string_agg(md5(to_jsonb(t)::text),'''' ORDER BY md5(to_jsonb(t)::text) COLLATE "C"),''''))) FROM %I.%I t;',schemaname,tablename,schemaname,tablename)
FROM pg_tables WHERE schemaname !~ '^pg_' AND schemaname <> 'information_schema' ORDER BY schemaname COLLATE "C", tablename COLLATE "C"
\gexec
"""
    if 'schema' not in expected[0]:
        query = query.replace("''schema'',%L,", '').replace('schemaname,tablename,schemaname,tablename','tablename,schemaname,tablename').replace("schemaname !~ '^pg_' AND schemaname <> 'information_schema'", "schemaname='public'")
    with socket.socket() as sock:
        sock.bind(('127.0.0.1',0))
        env['PGPORT'] = str(sock.getsockname()[1])
    work = Path(tempfile.mkdtemp(dir=root,prefix='.restore-'))
    cluster = work / 'cluster'
    try:
        (work/'pass').write_text(env['PGPASSWORD']+'\n')
        run('initdb','-D',cluster,'-U','rehearsal','--auth=scram-sha-256','--pwfile='+str(work/'pass'),'--locale=C','-E','UTF8')
        (work/'pass').unlink()
        run('pg_ctl','-D',cluster,'-l',work/'server.log','-o','-h 127.0.0.1 -p '+env['PGPORT'],'-w','start')
        require(Path(sql('show data_directory;')).resolve() == cluster.resolve())
        started = time.monotonic()
        run('pg_restore','-w','--exit-on-error','--no-owner','--no-privileges','-d','postgres',data=dump, timeout=600)
        restored = time.monotonic()
        actual = [json.loads(row) for row in sql('BEGIN READ ONLY;\n'+query+'\nCOMMIT;').splitlines()]
        require(actual == expected)
        migrations = int(sql('SELECT count(*) FROM "__EFMigrationsHistory";'))
        print('RestoreMs=%d ValidationMs=%d' % (round((restored-started)*1000),round((time.monotonic()-restored)*1000)))
        print('Verified tables=%d rows=%d migrations=%d key_files=%d' % (len(actual),sum(r['rows'] for r in actual),migrations,keys))
    finally:
        if (cluster/'postmaster.pid').exists():
            run('pg_ctl','-D',cluster,'-m','fast','-w','stop')
        require(work.resolve().parent == root.resolve() and work.name.startswith('.restore-') and not (cluster/'postmaster.pid').exists())
        import shutil
        shutil.rmtree(work)
try:
    recover()
except Exception as error:
    line = error.__traceback__
    while line.tb_next and line.tb_next.tb_frame.f_code.co_filename == '<string>':
        line = line.tb_next
    if isinstance(error,subprocess.CalledProcessError):
        print('Failed utility',Path(error.cmd[0]).name,error.returncode)
    print('Rehearsal failed at check',line.tb_lineno,type(error).__name__)
    sys.exit(1)
'@
    $action = {
        param([byte[]]$Archive)
        $info = New-Object Diagnostics.ProcessStartInfo
        $info.FileName = (Get-Command python.exe | Select-Object -First 1).Source
        $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($recovery))
        $info.Arguments = '-I -B -c "import base64;exec(base64.b64decode(''' + $encoded + '''))" "' + $PostgresBin + '" "D:\Backups\MyShoppingList" ' + $mode
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardInput = $true
        $info.RedirectStandardOutput = $true
        # Windows PowerShell inherits the console preamble for redirected stdin.
        $previousEncoding = [Console]::InputEncoding
        try {
            [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
            $proc = [Diagnostics.Process]::Start($info)
        } finally { [Console]::InputEncoding = $previousEncoding }
        try {
            $proc.StandardInput.BaseStream.Write($Archive,0,$Archive.Length)
            $proc.StandardInput.BaseStream.Close()
            $proc.StandardOutput.ReadToEnd()
            $proc.WaitForExit()
            if ($proc.ExitCode) { throw 'Isolated restore failed. Check protected temporary directory.' }
        } finally { $proc.Dispose() }
    }
    if ($CloudDigest) {
        & (Join-Path $PSScriptRoot 'verify_backup_history.ps1') -Package $Package -Expected $CloudDigest -Verify $action -CloudCopy
    } elseif ($HistoryDigest) {
        & (Join-Path $PSScriptRoot 'verify_backup_history.ps1') -Package $Package -Expected $HistoryDigest -Verify $action
    } else {
        & (Join-Path $PSScriptRoot 'pull_production_backups.ps1') -VerifyOnly $Package -VerifiedAction $action
    }
    return
}

# This rehearsal is deliberately restricted to the dedicated local test instance.
if($env:PGHOST -ne '127.0.0.1' -or $env:PGPORT -ne '55432' -or $env:PGDATABASE -notmatch '^MyShoppingList.*Test$' -or -not $env:PGPASSWORD -or -not $env:MYSHOPPINGLIST_TEST_CONNECTION){throw 'Select the isolated local test database and PG credentials first.'}
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$suffix=[guid]::NewGuid().ToString('N')
$schema='codex_backup_'+$suffix
$restore='MyShoppingListRestore_'+$suffix
$backupRoot=Join-Path $repo '.local-backups'
[IO.Directory]::CreateDirectory($backupRoot) | Out-Null
$backup=Join-Path $backupRoot ($schema+'.dump')
$psql=Join-Path $PostgresBin 'psql.exe'
$createdSchema=$false; $createdDatabase=$false
function Sql([string]$database,[string]$statement){
    $result=("SET client_min_messages=warning;`n"+$statement) | & $psql -X -w -qAt -v ON_ERROR_STOP=1 -d $database
    if($LASTEXITCODE -ne 0){throw 'Backup rehearsal SQL failed.'}
    return ($result -join "`n")
}
function Fingerprint([string]$database){
    $query=@"
BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
SELECT format('SELECT json_build_object(''table'',%L,''rows'',count(*),''hash'',md5(COALESCE(string_agg(md5(to_jsonb(t)::text),'''' ORDER BY md5(to_jsonb(t)::text) COLLATE "C"),''''))) FROM %I.%I t;',tablename,schemaname,tablename)
FROM pg_tables WHERE schemaname='$schema' ORDER BY tablename COLLATE "C"
\gexec
COMMIT;
"@
    return Sql $database $query
}
try {
    Sql $env:PGDATABASE ('CREATE SCHEMA "'+$schema+'";') | Out-Null; $createdSchema=$true
    $env:ConnectionStrings__MyShoppingList=$env:MYSHOPPINGLIST_TEST_CONNECTION+';Search Path='+$schema+';Pooling=false'
    $env:UserExtension__PersonalCapturesEnabled='true'; $env:AiIntegration__Enabled='false'; $env:ExtensionBridge__Enabled='false'; $env:Operations__Enabled='false'
    Push-Location $repo
    try { & dotnet ef database update --no-build | Out-Null; if($LASTEXITCODE -ne 0){throw 'Disposable backup schema migration failed.'} }
    finally { Pop-Location }
    $seed=@"
SET search_path TO "$schema";
INSERT INTO "UserAccounts" ("Email","PasswordHash","PasswordSalt","DisplayName","IsTrial","IsActive","IsPaid","ContributionEnabled","ContributionBlocked","CreatedDate","UpdatedDate")
VALUES ('backup-fixture@example.test','fixture','fixture','Backup fixture',false,true,false,false,false,now(),now());
INSERT INTO "UserAccounts" ("Email","PasswordHash","PasswordSalt","DisplayName","IsTrial","IsActive","IsPaid","ContributionEnabled","ContributionBlocked","CreatedDate","UpdatedDate")
VALUES ('other-backup-fixture@example.test','other-private-password-fixture','other-private-salt-fixture','Other private fixture',false,true,false,false,false,now(),now());
INSERT INTO "FeedbackTickets" ("Id","UserAccountId","RequestId","RequestHash","Category","Message","Component","Release","Status","Version","CreatedAt","UpdatedAt")
SELECT gen_random_uuid(),"Id",gen_random_uuid(),repeat('A',64),'bug',CASE WHEN "Id"=1 THEN 'Disposable restore verification' ELSE 'Other private feedback fixture' END,'website','test','new',1,now(),now() FROM "UserAccounts";
INSERT INTO "BillingCustomers" ("UserAccountId","CustomerId","SnapshotJson")
SELECT "Id",CASE WHEN "Id"=1 THEN 'cus_export_fixture' ELSE 'cus_other_fixture' END,'{}'::jsonb FROM "UserAccounts";
INSERT INTO "BillingWebhookEvents" ("Id","CustomerId","Type","ReceivedAt","NextAttemptAt","Attempts","Status")
SELECT 'evt_export_'||"UserAccountId","CustomerId",'invoice.paid',now(),now(),0,'pending' FROM "BillingCustomers";
"@
    Sql $env:PGDATABASE $seed | Out-Null
    $export=Join-Path $backupRoot ($schema+'-account.json')
    & python (Join-Path $PSScriptRoot 'export_account.py') --psql $psql --schema $schema --account-id 1 --output $export | Out-Null
    if($LASTEXITCODE -ne 0){throw 'Read-only account export rehearsal failed.'}
    $exportData=[IO.File]::ReadAllText($export)
    if($exportData.Contains('cus_other_fixture') -or $exportData.Contains('evt_export_2') -or -not $exportData.Contains('evt_export_1')){throw 'Billing export customer ownership failed.'}
    if($exportData.Contains('other-backup-fixture@example.test') -or $exportData.Contains('other-private-password-fixture') -or $exportData.Contains('Other private feedback fixture') -or $exportData.Contains('PasswordHash') -or -not $exportData.Contains('Disposable restore verification')){throw 'Account export isolation or secret-redaction failed.'}
    $before=Fingerprint $env:PGDATABASE
    & (Join-Path $PostgresBin 'pg_dump.exe') -w -Fc --no-owner --no-privileges --schema=$schema --file=$backup $env:PGDATABASE
    if($LASTEXITCODE -ne 0){throw 'Backup dump failed.'}
    Sql $env:PGDATABASE ('CREATE DATABASE "'+$restore+'";') | Out-Null; $createdDatabase=$true
    & (Join-Path $PostgresBin 'pg_restore.exe') -w --exit-on-error --no-owner --no-privileges --dbname=$restore $backup
    if($LASTEXITCODE -ne 0){throw 'Restore failed.'}
    $after=Fingerprint $restore
    if($before -cne $after){throw 'Restored table fingerprints differ from the source.'}
    [pscustomobject]@{result='passed';allTableFingerprintsMatch=$true;backupFile=$backup;disposableOnly=$true} | ConvertTo-Json -Compress
}
finally {
    if($schema -notmatch '^codex_backup_[a-f0-9]{32}$' -or $restore -notmatch '^MyShoppingListRestore_[a-f0-9]{32}$'){throw 'Refusing unsafe cleanup.'}
    if($createdDatabase){Sql $env:PGDATABASE ('DROP DATABASE "'+$restore+'";') | Out-Null}
    if($createdSchema){Sql $env:PGDATABASE ('DROP SCHEMA "'+$schema+'" CASCADE;') | Out-Null}
}

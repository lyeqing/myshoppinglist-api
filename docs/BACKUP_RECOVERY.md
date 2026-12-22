# Recover an encrypted MyShoppingList set

Use a trusted Windows account with the matching RSA certificate and private key, Python 3.11 or later, Windows PowerShell 5.1 and PostgreSQL 18 client and server tools. Keep the recovery PFX and password separate from each other and from the server. Protect the destination with owner and SYSTEM access. Allow room for the full expanded database, WAL and temporary indexes. Treat database dumps as executable input. Only restore packages obtained through the trusted pinned transfer with matching independent evidence.

## Verify without starting PostgreSQL

Run from the API checkout. Select a UTC filename in the protected folder. Both the historic export and the encrypted primary set use the same inner package layout.

```powershell
$package = 'D:\Backups\MyShoppingList\<UTC-stamp>.p7m'
& .\tools\operations\pull_production_backups.ps1 -VerifyOnly $package
```

Compare the sidecar against the protected source digest. The verifier decrypts in memory, checks the exact four regular members and validates the manifest timestamp and three SHA-256 values. A matching hash alone does not authenticate a potentially compromised source. A missing sidecar, mismatched package or failed decryption requires investigation. Keep the original intact.

## Rehearse recovery

```powershell
& .\tools\operations\verify_backup_restore.ps1 -PostgresBin 'D:\PostgreSQL\bin' -Package $package
```

The package option bypasses the development fixture workflow. The script checks the archived backend configuration path, recipient certificate and Data Protection key file identities without applying them. It starts an isolated SCRAM-protected loopback cluster on an ephemeral port under the backup directory. It verifies the connected data directory, restores without ownership or grants and compares UTC row counts and hashes in schema and table order. Old sets have only public-table evidence. Record only aggregate results. A successful database comparison does not exercise the live application, decrypt every business field or reconstruct service roles.

Verify shutdown and absence of the newly created `.restore-*` workspace. After an interruption, identify the exact directory, port and postmaster before intervening. Preserve historical rehearsal material. Do not start the application or send production mail from a restore. Never import private recovery keys onto the VPS.

## Actual recovery requires separate approval

Freeze writers, preserve a current fallback, verify a trusted target and storage, reconstruct restricted roles, review configuration and keys in isolation, reconcile grants and compare all available fingerprints. Test sign-in and representative account/list access under supervision before routing traffic. Retain rollback evidence. The current D: copy shares the workstation failure domain. A replacement-computer test and an independently protected copy remain outstanding.

## Historical packages

For historical exports, verify the protected copy against the original encrypted package and its source manifest. Use the ordinary timestamped path in the main protected directory for the regular command above. If recovery starts with only the history copy, first re-establish the recipient identity and stage the selected timestamp and matching sidecar in an empty protected recovery destination. Never overwrite an existing package.

The oldest legacy export predates the first archived application key. Only for a verified legacy package whose key directory was known to be empty, add `-AllowEmptyLegacyKeyring` to the package command. This still verifies the database, expected directory, recipient and archived configuration. It cannot establish application identity continuity. Never use this exception to bypass unexpected key loss.

For the combined historical package obtain the SHA-256 value for recovery.p7m from the trusted protected source index and compare it independently. With that digest and the PostgreSQL 18 binaries available, run the following from the API checkout.

```powershell
$digest = Read-Host 'Trusted recovery package SHA-256'
& .\tools\operations\verify_backup_restore.ps1 -PostgresBin 'D:\PostgreSQL\bin' -Package 'D:\Backups\MyShoppingList\History\recovery.p7m' -HistoryDigest $digest
```

The verifier checks the exact input location and encrypted digest before decryption, validates the member list, paths and checksums in memory, then compares the duplicate cutover dump and restores each database separately. The cutover has public-table evidence only. The residual rehearsal includes schema-qualified evidence. Zero key files in these database-only results is expected. The setup files are integrity checked as bytes. No configurations, credentials, ownership or grants are activated. Verify both aggregate results and removal of temporary clusters. Preserve any failed package for investigation and never extract an unknown setup archive over a running service.

## Independent retrieval rehearsal

Retrieve the exact version from the approved private store with the verification identity. Use an independent source digest and the designated protected recovery directory. Replace the stamp and digest with the selected trusted values.

```powershell
$stamp = '<UTC-stamp>'
$expected = Read-Host 'Trusted encrypted package SHA-256'
& .\tools\operations\verify_backup_restore.ps1 -PostgresBin 'D:\PostgreSQL\bin' -Package "D:\Backups\Cloud\RecoveryTests\myshoppinglist\$stamp\$stamp.p7m" -CloudDigest $expected
```

For the combined archive use the recovery subpath `myshoppinglist\history\recovery.p7m` with its own independent digest. A cloud copy must pass location, ciphertext and inner manifest checks before its isolated restore. Do not use an empty-keyring exception with the cloud path. The key reference stays in the original protected application directory. Never restore over a running database or execute archived setup scripts.

## Timed and fallback recovery

1. Record incident time in UTC. Preserve the suspect source and stop writes only with incident approval. Determine whether an older clean point is needed. For a missing or invalid latest version, select one complete earlier package with an independent digest. Record its age and potential lost transactions.
2. Retrieve through a restricted reader. Check the exact timestamp, SHA-256 and package contents. Reject missing private credentials, unsafe paths or mismatched references. Keep the recovery identity off application hosts. On workstation loss use a trusted replacement, recover the original private identity and provision fresh reader credentials.
3. Run the appropriate package verifier above. A cloud run reports integrity and decryption milliseconds, plus restore and validation milliseconds per database. Current packages also report configuration checks. Historical restores report archive verification and separate cutover and residual checks. Keep detailed evidence private and record wall time independently to include download, process startup and cleanup.
4. Compare all recorded schema-qualified table fingerprints, migrations and key evidence. Older packages may cover fewer schemas. Never treat a historical database without its own matching key material as a complete replacement. Preserve all newer valid writes for reconciliation.
5. Stop on failure. Check the disposable cluster is stopped and investigate working directories privately. Retry only after establishing trust in the next candidate. Do not direct rehearsal commands at the running application. Use the deployment recovery checklist for a separately authorised cutover.

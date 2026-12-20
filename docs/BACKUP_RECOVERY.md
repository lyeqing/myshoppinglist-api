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

# MyShoppingList production deployment

Status: infrastructure preparation installed, certificate extended, both main CI builds passed, **applications not activated**. Main pushes run tests/builds only; deployments require manual dispatch and PRs are not required. Production import/migrations and initial cutover remain separately approved. Application startup and CI never migrate production. The documentation update authorizes no deployment, activation, data transfer/import or migration.

## Architecture and inspected server

Inspected 29 November 2026: OVH Sydney `139.99.238.160`, Ubuntu 26.04.1 x64, Node 26.13.1/npm 11.20.0, .NET SDK 10.0.115/runtime 10.0.15, PostgreSQL 18.6, Nginx 1.28.3, Certbot 4.0.0. No application database, accounts or services existed. Ports 3001/5001 were free; PostgreSQL was localhost-only; UFW exposed 22/80/443; password/root SSH login was disabled. Reuse these installations.

- Planned routing: website `https://myshoppinglist.win`, HTTPS www redirected to the apex, and independent backend `https://api.myshoppinglist.win` retaining API/health/protocol paths. The existing static website routing remains unchanged until approved cutover.
- Browser requests use the existing website `/api/*` gateway. Gateway/SSR use `http://127.0.0.1:5001` directly. Next.js listens on `127.0.0.1:3001` with SSR, not static export. PostgreSQL remains localhost-only.
- Nginx overwrites forwarding headers. Only verified Cloudflare source networks may supply `CF-Connecting-IP`. Loopback API ingress requires a private credential and exact HTTPS host/client headers. Normal gateway writes use the API public origin; social routes retain their configured website origin. Do not enable arbitrary proxy trust or credentialed wildcard CORS.
- No Docker, software reinstall, Cloudflare email-record changes, paid activation or unattended retailer collection is included. Other projects get their own directories, accounts, database roles and ports. Local development port 3000 remains the owner's.

## Accounts and paths

| Location/account | Purpose and permissions |
| --- | --- |
| `msl-web`, `msl-api` | Separate non-login runtime accounts without sudo |
| `msl-deploy-web`, `msl-deploy-api` | Separate deployment keys; forced command, no forwarding/PTY/general shell through these keys |
| `msl-backup-pull` | Separate forced-command SSH identity; only catalog/checksum/encrypted download, no shell/forwarding/deployment |
| `/srv/myshoppinglist/{frontend,backend}/releases/<sha>` | Root-owned code; only frontend `.next/cache` writable by msl-web |
| Component `current`, `previous` | Root-owned activation/rollback links |
| `/usr/local/libexec/myshoppinglist/` | Root-owned deployment and maintenance scripts |
| `/etc/myshoppinglist/` | Root-owned 0711; env/ingress files 0600; PFX root:msl-api 0640; systemd reads env before dropping privileges |
| `/var/lib/myshoppinglist/keys` | msl-api 0700 persistent protected keys |
| `/var/lib/myshoppinglist/migrations` | root:msl-api 0750; reviewed bundles also root:msl-api 0750 |
| `/var/log/myshoppinglist/backend` | msl-api 0750; persistent across releases |
| `/var/backups/myshoppinglist` | Root-only 0700; completed `sets/<UTC-stamp>`, `daily`/`weekly` references and encrypted export cache |
| `/var/lib/myshoppinglist/monitor` | Root-only SQLite incident/outbox state, independent of PostgreSQL |
| `D:\Backups\MyShoppingList` | Optional Windows pull destination; current user/SYSTEM only, CMS-encrypted backup packages |

## Configuration and secrets

The baseline is `deploy/env/*.env.example`. Systemd environment files are not shell scripts: never source them. No credentials belong in Git, browser variables, artifacts, command arguments or chat.

| Setting | Requirement |
| --- | --- |
| `MYSHOPPINGLIST_PUBLIC_ORIGIN` | Frontend build/runtime `https://myshoppinglist.win` |
| `MYSHOPPINGLIST_API_URL` | Runtime `https://api.myshoppinglist.win` |
| `MYSHOPPINGLIST_INTERNAL_API_URL` | Runtime `http://127.0.0.1:5001` |
| `MYSHOPPINGLIST_INGRESS_SECRET`, `ReverseProxy__IngressSecret`, Nginx ingress include | Same random 64 lowercase hex characters, server only |
| `NEXT_PUBLIC_RELEASE` | Public commit identifier baked at build time |
| `ConnectionStrings__MyShoppingList` | Runtime msl_runtime; separately restricted migration.env uses msl_migrate |
| `ASPNETCORE_ENVIRONMENT`, `ASPNETCORE_URLS`, `AllowedHosts`, `ReverseProxy__*` | Production, loopback 5001, explicit hosts and ingress validation |
| `AccountSecurity__KeyDirectory`, `KeyCertificatePath`, `KeyCertificatePassword` | Persistent key ring and RSA encryption PFX; back up together |
| `Admin__AccountIds__0` | Verified owner's ID in restored database, never inferred from email/name |
| `UserExtension__PersonalCapturesEnabled` | true; legacy ProductImport, PriceRefresh and RetailerSearch explicitly disabled |
| Optional switches | Billing, AI, social, bridge, email, recovery and Operations off initially; incident simulation true |
| Brevo, if separately enabled | EmailDelivery username/SMTP password, verified sender addresses and mandatory STARTTLS on 587 |
| Social, if separately enabled | Provider ClientId/ClientSecret, website origin/callback registration, protected keys |
| AI/OAuth, if separately enabled | Persistent signing/encryption certificates/passwords, issuer/resource, client redirects/scopes/origins; see AI_CONNECTIONS.md |
| GitHub repository Actions secrets | Separate `PRODUCTION_DEPLOY_KEY` per repository; `PRODUCTION_KNOWN_HOSTS` holds independently verified VPS host-key line |

Bootstrap generates ingress credentials and a fresh RSA Data Protection PFX privately. A new key ring does not preserve protected links/tickets or existing OAuth tokens. Inspect local AI signing/encryption certificates and protected-key portability before cutover; export/reprotect required keys through a reviewed process or explicitly revoke incompatible grants/links. Do not copy Windows DPAPI-encrypted keys and assume Linux can decrypt them. Account password hashes/data are independent and remain preserved. The inspected database had zero encrypted outbox payloads; recheck at final backup.

## GitHub release policy — build on push, deploy on manual approval

Both repositories use `main` as their verified default branch (not `master`). Direct pushes to main remain allowed. No mandatory PRs, merges, branch-protection approval or second reviewers are configured. Each repository has two independent workflows:

1. **Test and build** (`build.yml`) runs on every main push. It calls the existing security suite, builds on a GitHub Linux runner and uploads an immutable artifact tagged with commit SHA and attempt. It has no deployment steps or credentials. New pushes cancel obsolete builds, never production deployment.
2. Review the successful build summary: commit, commit date, build date, change list and **build run ID**. Production remains unchanged after any number of pushes.
3. Open **Actions → Deploy tested build → Run workflow**, keep branch **main**, paste that build run ID and click **Run workflow**. That click is deployment approval. No second reviewer or environment approval is required.
4. Deployment verifies the selected run belongs to this repository's build.yml, came from a main push, completed successfully and has an unexpired artifact for the exact SHA/attempt. It downloads the immutable artifact by ID, checks GitHub's archive digest and the package checksum, then deploys without rebuilding. Failed/cancelled/in-progress/foreign/PR builds and missing/expired artifacts fail closed.
5. The deployment summary shows commit/date/build, approving actor and a comparison with the last successful production deployment, including previously unpublished pushes. GitHub Deployments records use the **selected artifact SHA**, which can differ from the workflow's current main SHA. Full changes are linked.

Frontend/backend are approved independently in their own repositories. New deployment requests supersede an older queued request; an active deployment is never automatically cancelled. Explicitly selecting an older successful artifact is allowed, for example for rollback; it is never silently replaced with latest. A shared VPS lock serializes activation across components.

The workflows are committed to main in both repositories; manual dispatch is available but has not been executed. Users need repository write access. Direct push access intentionally permits changing workflow code and is trusted. Store a different `PRODUCTION_DEPLOY_KEY` in each repository's Actions secrets and the verified VPS host-key line in `PRODUCTION_KNOWN_HOSTS`. No deployment secrets are passed to build jobs. No protected-environment or PR gate is configured: manual workflow dispatch is the approval mechanism.

Actions remain pinned to inspected hashes. Frontend uses Node 26.13.1/npm ci/lockfile; backend uses SDK 10.0.115/framework-dependent linux-x64 publish. CI retains fixture browsers, audits and disposable PostgreSQL 18. Test database passwords are fixtures, never production secrets. Artifacts are retained 30 days. Dirty-tree local packages are test artifacts, not certified releases. No builds occur on the VPS.

API artifacts also include EF 10.0.11 bundle/idempotent SQL for separate review; routine deployment never executes them. The same artifact/checksum may be retried. Different artifact bytes for an already installed SHA are rejected; use the original retained artifact or explicit server rollback.

The forced SSH command accepts only `deploy <40-hex-sha> <64-hex-checksum>` and streams a bounded archive. Extraction rejects traversal, links, devices, secret files, excess size and identity mismatches. Checksums detect corruption; trusted Actions access/restricted keys authorize releases. Root-owned home/authorized_keys/scripts prevent removing restrictions. During preparation `/etc/myshoppinglist/deployment-enabled` is **absent**: even valid deployment commands fail before staging or service changes. Only separately approved initial cutover may create that root-owned sentinel.

### Verified CI releases — 29 November 2026

| Component | Tested main revision | Successful Test and build run | Release artifact |
| --- | --- | --- | --- |
| Backend | `886732cfd09ad9b5533952c056f507eb1bb8b790` | [46248468834](https://github.com/lyeqing/myshoppinglist-api/actions/runs/46248468834), attempt 1 | `backend-886732cfd09ad9b5533952c056f507eb1bb8b790-1`, ID `15305103325` |
| Frontend | `893940f19c61e1597f7ff78712d1ca46c5c945a5` | [46242789694](https://github.com/lyeqing/myshoppinglist/actions/runs/46242789694), attempt 1 | `frontend-893940f19c61e1597f7ff78712d1ca46c5c945a5-1`, ID `15302955729` |

Both runs passed their security/test gates and production Linux builds. Backend GitHub results: **3,187 passed, 0 failed, 6 expected opt-in skips (3,193 total)**; separate Windows URL regression: **85 passed, 0 failed**. All 43 failures from the original backend run have passing replacements/results in the isolated full local verification. Registered-only authentication remains unchanged; see [security testing](SECURITY_TESTING.md) for the repair evidence and skip limits.

Both release archives were checked against GitHub's archive digest, package checksum, component/revision manifest and required entry point, with no private environment/local settings files or archive links. The backend selector also accepted its actual successful run through read-only API validation. Migration SQL/bundle generation is packaging evidence, not approval to execute either file. Manual SSH deployment, deployed health checks and rollback remain untested.

Read-only review confirmed these revisions matched main and the artifacts were unexpired. Current expiry: frontend **29 December 2026, 19:00:53 Adelaide daylight time**; backend **29 December 2026, 20:16:21 Adelaide daylight time**. Recheck availability and select exact compatible build IDs at cutover; a later main push does not silently replace a selected release. Rebuild/revalidate if artifacts expire. Both repositories had **zero GitHub deployment records** at review.

Uncommitted backend admin/email changes and frontend admin/gateway/package changes are excluded from these releases. Do not build production from the dirty local tree or imply those edits were certified by CI. They require separate review, approval and successful builds if they are to be included.

## Server installation and recovery reference

The owner approved preparation, which is installed as recorded below. These steps describe fresh setup/recovery; do not blindly rerun bootstrap over the installed state. Data import and application cutover remain unapproved.

1. Repeat `deploy/preflight.sh`. Back up existing Nginx, relevant certificate and PostgreSQL configuration, enabled-site inventory and permissions into a root-only timestamped directory. Never overwrite existing backups. Protect certificate keys.
2. Stage reviewed deployment files and verify revision/checksums. Run `sudo bash deploy/bootstrap.sh --approved` only after approval. It creates accounts/directories, private ingress/encryption material, disabled units and narrow sudoers entries. It neither creates a database nor modifies Nginx or starts services/timers. Existing/partial installation state requires inspection rather than blind reruns.
3. Generate two new ed25519 deployment key pairs privately, install each private key in its repository's Actions secrets and its restricted public-key line from `deploy/ssh/authorized_keys.example` in the matching account. Authorized_keys is root-owned 0644; home/.ssh root-owned 0755. Test shell/forwarding denial. Preserve the owner's independent SSH access. Pin host keys using the already trusted SSH connection, not an unauthenticated scan.
4. Add only the Cloudflare api A record to 139.99.238.160. Do not change email MX/TXT/forwarding. Extend the existing certificate lineage to apex/www/api with the installed Nginx authenticator; coverage was apex/www at initial inspection and now includes api as recorded below. Review Certbot's changes and preserve renewal. Do not install the final API TLS block before certificate coverage exists. A renewal dry run contacts the CA and needs approved execution.
5. Refresh/review the official Cloudflare network lists. Install `nginx/cloudflare-realip.conf` as `/etc/nginx/conf.d/myshoppinglist-cloudflare.conf` and review the site template against `/etc/nginx/sites-available/myshoppinglist`. Preserve its enabled link and the unrelated default site. Run nginx -t before reload and restore the backed-up configuration on failure.

## Database preservation and cutover

Transfer the full local MyShoppingList database: account IDs/hashes, lists/items, products/prices/history, sessions, grants and receipts have relationships. Do not seed replacement users, reset passwords or invoke legacy conversion commands as part of hosting.

The local rehearsal creates an ACL-restricted custom-format dump, detects writes during its source comparison window, restores on a separate PostgreSQL 18 instance at 55432 and compares all public-table fingerprints in UTC. UTC is essential because timestamptz JSON depends on session time zone. Source data remains untouched. No test suite may target the source/live database.

### Preservation checklist

Read-only source review on 29 November 2026 found **57 public tables, 29 applied migrations and 3 accounts**: two registered accounts with active password credentials and one legacy trial account. No active registered account lacked password credentials; encrypted outbox payload count was zero. The applied migration list matches the 29 migrations in the reviewed backend release. These counts are a dated baseline, not a substitute for final frozen-source evidence.

- Preserve all account IDs, password hashes/salts, external identity associations and account state unchanged. Preserve the legacy trial row and its related data without enabling trial authentication or converting it implicitly. Verify the owner's administrator ID privately from the restored data.
- Preserve lists/items, current-list pointers, quantities, preferences, product ownership, prices/history, receipts, research evidence, mutation revisions, sessions and OAuth/device grants as one relational database. Do not selectively copy user tables or reseed identities.
- Freeze writes from local application processes, workers, extensions and connected clients before the final snapshot. Record the freeze time and keep the source frozen through acceptance. If writes resume, stop the handover and take a new verified snapshot; do not discard intervening writes.
- Capture a fresh custom-format dump, end-to-end SHA-256, UTC fingerprints for every public table, migration history, sequence state and required encryption/signing material. Keep the original ACL-restricted local backup. Never commit customer data, credentials or raw account/hash inventories, or upload them to GitHub artifacts.
- Inspect Data Protection key protection and AI/OAuth signing/encryption keys before transfer. Validate any required Windows-to-Linux export/reprotection on disposable data; copying DPAPI-protected files is insufficient. If compatibility cannot be retained, obtain an explicit decision on affected links/grants before revocation or replacement. Recheck encrypted outbox payloads at the final snapshot.
- Preserve password credentials independently of key portability. Plan a fresh production-domain sign-in: localhost browser cookies do not move to the production domain. Retaining session/grant rows does not certify continued credential usability after host, issuer or key changes.
- After separately approved restore, compare source/target fingerprints, account IDs and password hashes privately, constraints/ownership, migration history, sequences and retained receipts/history before any acceptance writes. Record pass/fail evidence without exposing customer records or hashes in the runbook.

Final approved cutover:

1. Agree a short local write-freeze/maintenance window, including workers. Capture a fresh dump, migration history, UTC table fingerprints, sequence state and required key material. Keep the original protected backup. No writes between snapshot and cutover may be discarded.
2. Transfer over the owner's SSH connection, verify SHA-256 end to end and install the dump root-only under `/var/backups/myshoppinglist`. Deployment keys cannot import databases; never place customer backups in GitHub artifacts.
3. After explicit import approval, run `sudo /usr/local/libexec/myshoppinglist/migrate.sh --initialize /var/backups/myshoppinglist/<backup>.dump <sha256> --approved`. It refuses existing database/roles/migration config; generates private passwords, creates msl_migrate owner and msl_runtime DML roles, restores as the owner and installs runtime/default grants. Runtime cannot modify EF history or create/drop schema objects. A partial restore is preserved for inspection, never dropped/reset on retry.
4. On the VPS compare fingerprints, account IDs/hashes, relationships, sequences and retained receipts/history against the frozen source. Check runtime reads/writes and denied DDL/history updates. Run `restore-rehearsal.sh <dump>` against a disposable VPS database. Its count summary proves restoration, not full source equivalence.
5. If migrations are pending, review SQL and rehearse on a disposable restored database before separate approval. Install the reviewed bundle root:msl-api 0750 under `/var/lib/myshoppinglist/migrations`. Run `migrate.sh <bundle> <sha256> --approved`: it backs up first and uses non-root systemd execution with private owner credentials. Recheck grants after new tables/functions. Startup/routine CI never migrate.
6. The inspected database already has all 29 checked-in migrations. Recheck against the approved release. Verify the owner's restored account ID before granting administrator access privately. Review OAuth/key compatibility independently.

## Activation and verification

### Recovery prerequisites and approval boundaries

Before requesting initial cutover approval, resolve and record:

- The approved optional off-server destination is **`D:\Backups\MyShoppingList\`**, pulled by Windows when available. VPS backups and production never depend on it. The Linux-to-Windows encrypted synthetic recovery round trip has passed; export the Windows recovery certificate/PFX to a separately protected recovery location before relying on these copies after Windows profile/machine loss. An unavailable PC means off-server copies may be older than one day. VPS-local backups alone cannot recover VPS/disk loss; no guaranteed 24-hour off-server recovery point or four-hour recovery time is claimed.
- Monitoring runs on the VPS using independent local state and Brevo STARTTLS, from `noreply@myshoppinglist.win` to `dev@myshoppinglist.win`. A fresh labelled test was marked Delivered by Brevo and receipt was confirmed by the owner on 29 November 2026. The approved dev forwarding route and targeted Brevo unblock resolved the earlier bounce. Same-VPS monitoring cannot report complete host/network loss. UptimeRobot Free is recommended for independent public website/API checks; account creation and monitor activation remain owner setup, not completed infrastructure.
- A privately reviewed configuration checklist: verified administrator ID, database roles/grants, ingress consistency, persistent key access, origins/hosts and Cloudflare cache rules. Email/recovery, social, AI, billing and other optional services remain disabled as listed above unless separately configured, approved and validated. Preserved data does not imply these integrations are enabled.
- A maintenance window, the two selected compatible build IDs, acceptance owner and explicit fallback decision. Preserve fresh Nginx/certificate/config backups and the enabled-site inventory. Keep existing personal SSH access available.

Approval of preparation or this document permits none of these operations automatically. Production data transfer/import, any required migration, and initial activation remain separately approved. Do not create `/etc/myshoppinglist/deployment-enabled`, enable/start application units or timers, install the production routing, or dispatch a deployment while those approvals are outstanding.

### Initial cutover order — execute only after the relevant approvals

1. Complete recovery/configuration prerequisites, recheck artifacts and repeat read-only server preflight. Confirm the source migration list against the chosen backend release. Resolve new differences before proceeding; no production migration is currently expected.
2. Start the agreed local write-freeze and capture/verify the fresh preservation snapshot above. Keep the existing website routing and activation lock unchanged during data preparation.
3. With explicit transfer/import approval, transfer and restore using the database procedure above. Preserve partial state on failure. Complete source/target integrity, runtime-grant and disposable restore checks. Any newly required schema migration needs separate SQL review, rehearsal and approval. Do not start either application yet.
4. With explicit initial activation approval, enter the agreed maintenance window, back up the current routing/configuration and install the reviewed Cloudflare trust and production Nginx candidate. Run `nginx -t` before reload and preserve certificate renewal. The API route must be in place before backend deployment because its verifier requires origin/public HTTPS; a missing application can return 502 during this window. Do not claim application readiness from Nginx syntax alone. Review the maintenance/access arrangement in advance; the current scripts do not implement a maintenance page or traffic gate.
5. Enable the two application units without starting missing releases, then create the root-owned activation sentinel. Manually dispatch **only the selected backend build** and wait for deployment plus local/origin/public readiness to pass. Keep the frontend inactive on backend failure. Its first-deploy verifier does not require the inactive frontend.
6. Manually dispatch the selected frontend build. Verify its SSR HTML, gateway unauthenticated 401, direct API health and HTTPS. Record both selected/active revisions and GitHub deployment results. Do not accept both repositories' latest commits implicitly or deploy them concurrently.
7. Perform the full acceptance journeys below using the restored registered account; the owner enters their password. Use controlled acceptance edits with an agreed disposition and check persistence. Enable backup/monitor timers only after the initial backup/restore and monitoring checks succeed. Keep the local source frozen, then designate the VPS as the sole authoritative database and retire/repoint local writers after acceptance. Recheck that optional workers/integrations remain at their approved settings.
8. If acceptance fails, follow the fallback rules below. Once any production/acceptance writes occur, do not resume the old local database as authoritative without accounting for and preserving those writes. End the maintenance window only after acceptance or an explicitly chosen safe fallback.

Thereafter **Run workflow** approves each routine component code deployment. Routine deployments still do not import data or run migrations.

Activation holds a shared server lock across repositories, validates/stages the archive, atomically switches the selected link and restarts only that service. It checks local readiness/schema, origin and public HTTPS, website HTML and unauthenticated gateway status. Failure restores/restarts/verifies previous code; a failed first deployment stops that component. Same revision/checksum retries are accepted; different bytes for the same revision fail closed. Deployment logs record both active revisions. Code rollback never reverses schema changes.

Full acceptance additionally requires an existing-account HTTPS login/reload/logout (owner enters the password), list read/edit persistence, ownership isolation, mobile bearer authorization, client-IP/rate-limit separation, forged-forwarding rejection and a controlled failed-release rollback. Health checks alone do not certify those journeys. Check Cloudflare caching: private/API/account/AI responses must never be blanket-cached.

The **first deployment has no previous application release**. A failed first component activation stops that component; `rollback.sh` cannot restore a nonexistent previous release. Initial fallback is to stop the new application services, restore the backed-up website/Nginx routing, syntax-check/reload it and retain the imported database and logs for diagnosis. This restores the prior static website, not a running earlier application. Do not drop/reimport the database or reset users as fallback. Establish a verified application baseline before claiming automatic previous-release rollback has been exercised; rehearse a controlled failure only under separately approved maintenance conditions, preserving any newer writes.

Manual approved code rollback:

```bash
sudo /usr/local/libexec/myshoppinglist/rollback.sh frontend --approved
sudo /usr/local/libexec/myshoppinglist/rollback.sh backend --approved
```

Prefer compatible additive schema changes. Destructive restores/down migrations require explicit approval and a recovery plan preserving newer customer writes/receipts. Retain migration safeguards that refuse deleting populated receipts.

## Maintenance

- `backup.sh` publishes complete root-only sets containing `database.dump`, `keys-config.tgz`, `tables.jsonl` and `manifest.json`. Dump and UTC public-table fingerprints use the same exported PostgreSQL snapshot. Archive readability and SHA-256 baselines are checked before publication. Retain the newest **7 successful daily dates and 4 ISO weeks**: daily points to the latest success that UTC day; weekly points to its first success. Shared references avoid duplicate dumps; fewer sets exist until enough days/weeks have elapsed. Cleanup removes only unreferenced protocol-named sets/exports after a completed backup, never historical flat dumps or unrelated files. Daily schedule remains 16:30 UTC plus up to 10 minutes jitter (03:00 Adelaide daylight time, 02:00 standard time). Enable the timer only after separately approved database initialization and the initial restore/integrity check. Windows availability is irrelevant to this timer.
- The optional Windows task `MyShoppingListBackupPull` runs at user logon and every four hours while logged on, catching up when available without waking the PC or storing a Windows password. It opens outbound SSH only. Separate backup credentials and the pinned VPS host key live under the protected destination `.ssh` directory. Only the public RSA recipient certificate is on the VPS. Exported packages use OpenSSL CMS AES-256 encryption; the private recovery key remains in the current Windows user certificate store. Pulls check remote SHA-256, decryption, exact archive members, manifest identity and all member hashes before atomic publication. Interrupted `.part` downloads never become backups; old protocol-named partial files are removed after a day. Local completed copies are never automatically pruned. Off-server backup freshness is opportunistic, not guaranteed while the PC is off.
- `monitor.py` runs every five minutes after approved activation: website HTTP 200/HTML, API readiness, a read-only database connection, frontend/backend/PostgreSQL/Nginx service state, disk usage below 85%, available memory at least 10%, origin/public certificate validity with a 30-day expiry threshold, backup job failure and a complete backup no older than 26 hours. Freshness checks inspect metadata; full byte checks run during export/recovery. Alerts/recovery transitions are deduplicated in root-only SQLite; SMTP failures retain ordered retry state with a 15-minute retry delay and at most five sends per invocation. Flapping pending queues are bounded. Check execution success is distinct from healthy results; expected outages queue alerts without triggering a generic failure/recovery loop. Crashes use `OnFailure` notification units. SMTP always requires STARTTLS on 587 and the existing private Brevo credentials in root-only `monitor.env`. No application outbox/database is required for delivery. Timers remain disabled during preparation and the monitor exits without probes while activation is locked.
- API files retain existing 10 MiB rolling limits and 14-file retention, using a persistent log symlink. Frontend uses journald. Nginx logs omit query strings/referrers/cookies/authentication. Verify installed logrotate rules cover new `/var/log/nginx/*.log` files; inspect journal/disk growth before changing shared host policy.
- Keep current/previous and at least five successful releases. Older release deletion is manual: inspect canonical paths/active links, then approve removal of only obsolete SHA-named directories. Retained releases count toward disk monitoring.
- Operational commands: systemctl status myshoppinglist-frontend/myshoppinglist-backend; journalctl -u myshoppinglist-backend; systemctl list-timers 'myshoppinglist-*'; df -h /; ss -lnt; nginx -t. Never print service environments/private payloads for diagnostics.
- Rotate deployment keys independently; test replacements before removing old keys. Rotate shared ingress consistently across all three components during approved maintenance. Keep old decryption certificates until dependent keys/payloads/grants retire.

## Windows recovery and external uptime setup

The pull script is `tools/operations/pull_production_backups.ps1`; its installed copy is `D:\Backups\MyShoppingList\pull_production_backups.ps1`. Run it under the same Windows user who owns the recovery certificate. Manual retry:

```powershell
& 'D:\Backups\MyShoppingList\pull_production_backups.ps1' -IdentityFile 'D:\Backups\MyShoppingList\.ssh\backup_ed25519' -KnownHostsFile 'D:\Backups\MyShoppingList\.ssh\known_hosts'
```

**Recovery-key prerequisite:** export the certificate as a password-protected PFX to a separate protected recovery location, keep its password separately, and verify import/decryption under a disposable Windows profile before claiming recovery after loss of this PC. Do not upload the private PFX to the VPS, GitHub or chat. Only `backup-recipient.pem` belongs on the VPS. The owner exported a password-protected PFX to a separate external drive and reported no errors in a PFX-only, in-memory RSA decryption test on 29 November 2026. Independent-profile/second-PC recovery remains pending by owner choice; same-PC verification does not certify recovery after loss of this profile. Example, run interactively with a location chosen by the owner:

```powershell
$thumb = (Get-Content 'D:\Backups\MyShoppingList\recipient-thumbprint.txt' -Raw).Trim()
$recoveryPassword = Read-Host 'Recovery PFX password (keep separately)' -AsSecureString
Export-PfxCertificate -Cert "Cert:\CurrentUser\My\$thumb" -FilePath '<separate protected recovery location>\MyShoppingList-backup-recovery.pfx' -Password $recoveryPassword -CryptoAlgorithmOption AES256_SHA256 -NoClobber
```

For recovery, import the PFX into the recovery Windows user's certificate store when necessary. Preserve its thumbprint reference and the encrypted package. `-Decrypt` verifies all checksums before writing a protected `.tar` alongside the package and refuses to overwrite an existing archive:

```powershell
& 'D:\Backups\MyShoppingList\pull_production_backups.ps1' -Decrypt 'D:\Backups\MyShoppingList\<UTC-stamp>.p7m'
```

Inspect the four archive members; extract only into a protected, empty recovery directory. The recovered `manifest.json` defines SHA-256 for `database.dump`, `keys-config.tgz` and `tables.jsonl`. Transfer the recovered set over trusted SSH into root-only `/var/backups/myshoppinglist/sets/<UTC-stamp>/` on a recovery host, without overwriting live data. Run `restore-rehearsal.sh .../database.dump` to verify checksums, restore into an owned disposable database, and compare every restored public-table fingerprint. It removes only that disposable database. Rehearse restoration of the protected key ring plus encryption PFX/password together; archive-list/checksum success alone does not prove decryption or application readiness. Actual application/database replacement requires explicit approval, source/target integrity checks and account/list acceptance. Repeat recovery rehearsals after key/schema changes and periodically during maintenance. Do not run the application test suite against the restored production data.

The source database remains authoritative until approved cutover; afterward the VPS is authoritative. Do not resume old local writers after production writes without reconciliation. Keep original account IDs/password hashes and all relational history. The legacy trial account stays preserved and unauthenticated. Review effective local Data Protection configuration at the final snapshot: default-directory DPAPI files alone do not establish which keys the running app uses. Local AI configuration uses ephemeral credentials, so no persistent signing/encryption certificate can simply be copied. AI/email/recovery remain disabled for initial core launch, original keys/data remain retained, and fresh production authentication is required. Never revoke grants or delete protected data implicitly.

Recommend **UptimeRobot Free**, documented as 50 monitors at five-minute intervals and available for commercial use: [free-plan details](https://help.uptimerobot.com/en/articles/11604710-who-should-use-uptimerobot-s-free-plan). After cutover, configure public checks for `https://myshoppinglist.win/`, `https://api.myshoppinglist.win/health/live` and `https://api.myshoppinglist.win/health/ready`, with alerts to `dev@myshoppinglist.win`. Readiness should contain the expected `ready` status, not merely a cached 200. Exclude API/private routes from cache rules. Do not expose PostgreSQL or add authenticated private pages to a third-party monitor. The provider sends its own external notifications; it does not use the VPS's Brevo sender. Its current [SSL help](https://help.uptimerobot.com/en/articles/11358746-monitor-ssl-certificate-expiration-errors-with-uptimerobot) reserves certificate monitoring for paid plans, so origin/public expiry checks remain on the VPS. No third-party account, paid plan or monitor has been activated by this work. Email DNS records were unchanged. The explicitly approved dev forwarding route was added to the existing verified destination; support/admin routes and the disabled catch-all were preserved.

## Evidence and remaining acceptance

Local preparation on 29 November 2026: official checksum-verified Node 26.13.1; Next production build/TypeScript passed; changed-file ESLint passed; 10 frontend ingress/routing/security tests passed; 16 backend ingress/request-security tests passed including production cookie/origin/HTTPS pipeline; 11 Python operations tests passed; 12 desktop/mobile production public-page browser tests and 28 production routing/account-security/social browser tests passed. The original thirteen archive/PR-policy preparation checks were historical and superseded by the manual-approval workflow. Current repository release tests pass: 15 backend and 7 frontend cases covering archive boundaries, successful-build identity, failed/cancelled/in-progress/foreign/expired/mismatched artifacts and non-main dispatch rejection. These tests are included in both existing security workflows. All six workflows' YAML/embedded shell syntax passed. Linux-targeted .NET publish with SDK 10.0.115 and Linux EF bundle/idempotent migration SQL generation passed; no migration was applied. These are local/fixture results, not live provider acceptance.

The protected local backup restored successfully on disposable PostgreSQL 18.6: 57 public-table fingerprints match, 3 accounts, 29 applied migrations, no pending checked-in migrations, zero encrypted outbox payloads. Evidence is in ignored ACL-restricted `.local-backups/production-rehearsal-*`; no customer records/credentials are included here. Raw time-zone-dependent comparison initially differed; the UTC-normalized comparison passed. Windows process-wrapper issues were resolved and the owned cluster was stopped.

Frontend package inspection: no private environment/API configuration or archive links. Its Windows-built package is a test artifact, not the production Linux release. Cloudflare networks matched official published IPv4/IPv6 lists exactly. Syntax/static checks do not certify privileged script behavior on the VPS.

Completed since initial preparation: workflows published to main, successful GitHub security/test/production Linux builds for both components, and immutable artifact/identity checks as recorded above. Still required: final key/configuration review, owner recovery-PFX export and independent-profile recovery verification; optional external uptime account/setup; a fresh frozen-source snapshot and separately approved transfer/import with VPS grants/integrity checks; separately approved manual deployment/initial cutover; existing-account deployed acceptance and a verified rollback baseline/rehearsal. No production data import, initial cutover or paid activation is authorized by preparation or this documentation update.

## Infrastructure preparation status — 29 November 2026

- Installed the four dedicated accounts, root-owned deployment/maintenance scripts, restricted sudoers and six systemd service/timer files. Both application services and both timers are **disabled and inactive**; no release links or application processes were created.
- Generated protected shared ingress credentials and an RSA Data Protection PFX. Verified matching ingress values, root-only environment files, API access to its PFX and denied frontend access to API configuration. Runtime database credentials remain uninitialized placeholders.
- Installed separate forced-command public keys for msl-deploy-web/api. Stored each private key only in ACL-restricted local storage and encrypted matching repository Actions secrets. Pinned the VPS host key through the trusted personal SSH connection. Both keys passed live negative tests: shell command exit 1, port forwarding administratively denied and otherwise valid deployment commands exit 78 while initial cutover is locked.
- Existing Nginx/Let's Encrypt/PostgreSQL/SSH configuration was backed up root-only at `/var/backups/myshoppinglist-setup/20261129T081230Z/before-configuration.tgz`. Certificate changes have an additional root-only backup at `/var/backups/myshoppinglist-setup/certificate-20261129T081931Z/before-certificate.tgz`.
- The owner manually added the proxied Cloudflare A record `api → 139.99.238.160`, TTL Auto. No email DNS records were changed by this work.
- Extended the existing Let's Encrypt lineage to apex, www and api; certificate expiry is **27 February 2027**. Nginx was syntax-checked and reloaded for the certificate; the existing website configuration hash remained unchanged. The certificate renewal dry run passed for all three names. Origin hostname/TLS verification and public HTTPS verification passed for each hostname; these checks do not claim application readiness.
- Staged the production Nginx candidate and Cloudflare trust configuration under `/etc/myshoppinglist/`; validated using `/etc/myshoppinglist/nginx-validation.conf`. They are **not enabled** and do not route traffic to either application.
- `/etc/myshoppinglist/deployment-enabled` remains absent. PostgreSQL still contains only postgres/template databases. No data was copied/imported to the VPS, no migration was run, no application service was enabled/started, and no GitHub deployment was dispatched.
- GitHub direct pushes remain allowed; no branch protection, required PR, environment reviewer or second-reviewer requirement was installed. Published workflows have completed build-only automation; no deployment is triggered by a push.
- A subsequent read-only readiness review confirmed the activation sentinel absent, both application services and both timers disabled/inactive, no listeners on 3001/5001, no application database or release links, and PostgreSQL localhost-only. Active and staged Nginx syntax checks passed; the certificate still covers apex/www/api. This verifies preparation state, not a production application deployment.

## Host backup/monitoring preparation acceptance — 29 November 2026

- Installed the approved host scripts/units, private Brevo monitor configuration, recipient public certificate and restricted `msl-backup-pull` identity. Previous host configuration is protected at `/var/backups/myshoppinglist-setup/host-operations-20261129T102807Z/before-host-operations.tgz`. No original personal/deployment key or application data was replaced.
- Email receipt is confirmed by the owner. The original message hard-bounced because dev had no Cloudflare forwarding route; Brevo then blocked that recipient. With explicit approval, only the dev route to the existing verified destination was added and only dev was unblocked. The fresh confirmation subject `MyShoppingList delivery confirmation - 2026-11-29 10:54 UTC` was marked Delivered at 21:24 Adelaide time and confirmed received. No SMTP credential or unrelated email route/DNS change was made.
- Final Linux preparation suite: **38 passed, 0 failures/skips**. Windows: **32 passed, 6 platform-specific skips** (all six exercised on Linux); existing Python operations suite: **11 passed**. Tests exercise real retention references, corruption refusal, command/path restrictions, notification deduplication/ordering/retries, TLS refusal, memory/freshness logic and CMS encryption/decryption. Live SSH negative checks deny shell commands, traversal/injection and forwarding. The Windows client reached the empty catalog successfully.
- A uniquely named synthetic PostgreSQL source was backed up using the exported-snapshot implementation, restored to a second disposable database, and matched every table fingerprint; a subsequent insert verified sequence restoration. The first rehearsal exposed incorrect fingerprint SQL; it was corrected and fresh rehearsals passed. All owned rehearsal databases were removed. No source/customer database or production data was used.
- Streaming Linux CMS encryption to the Windows recipient passed decryption and all manifest hashes under Windows PowerShell 5.1. A fake-SSH interrupted download was rejected, its partial file removed, and no backup published. Corrupted ciphertext was also rejected without producing a recovery archive. A regression verifies the backup lock is released before network streaming, so Windows availability cannot hold up the scheduled backup. The actual optional Windows task completed against the empty production catalog with result 0. Only synthetic fixtures were downloaded for acceptance. The Windows task is optional and independent of all production operations. The owner has exported a password-protected PFX to a separate external drive and reported no errors in PFX-only in-memory decryption. Independent-profile/second-PC recovery remains pending by owner choice. Keep the password separately from the drive; never upload the private PFX to the VPS, GitHub or chat.
- Application services and VPS backup/monitor timers remain disabled/inactive; activation is locked and the application database is absent. No local write freeze, final database migration/import, production release or routing activation occurred. Coordinate the write-freeze window and obtain explicit approval for final database work and production activation after preparation review.


## Final readiness review and owner steps — 29 November 2026

Preparation and successful CI authorize no local write freeze, production transfer/import, migration, service/routing activation, deployment dispatch or timer activation. Explicit cutover approval is still required.

### Selected releases and manual deployment gate

The exact initial application candidates are the two builds in the verified CI table. Backend archive digest: `sha256:15ec505dd1d2caa65edacf019946687ec2e2221f1570cf297d8161b660c15929`; frontend: `sha256:2970455d3fad9744ab6e474a5d07d34f3807b5915dd1d556bc552c2a907b472c`. Public GitHub metadata verifies successful completed main-push builds, attempt 1, correct repository/workflow and unexpired artifacts. On 30 November 2026 both selected ZIP archives were downloaded and independently verified in memory: GitHub archive SHA-256, embedded build repository/component/revision, TGZ SHA-256, embedded release identity, bounded member sizes, duplicate paths, traversal/link/device rejection and private-environment/configuration exclusion all passed. No package was extracted or deployed. The deploy workflow repeats its checks before activation; recheck availability/expiry before dispatch.

This preparation commit changes no application C# or frontend source. Its CI run validates the host operations but does not automatically replace the selected application candidates. If selecting its newer backend artifact, record the exact successful run/SHA/artifact/digest and review the difference before approval. Do not substitute latest silently or build from unrelated uncommitted application edits.

Both deploy.yml files have only workflow_dispatch triggers. Their push build workflows contain no deployment key or SSH deployment command. Multiple pushes publish no production release. A trusted repository writer must explicitly run Deploy tested build for each component with its successful build run ID. No mandatory PR, second reviewer or automatic deployment after a main/master push is configured. This Actions approval mechanism does not stop a trusted writer from editing workflows. The absent server activation sentinel adds the initial-cutover lock.

### Cloudflare cache review and approved safeguards

Read-only dashboard review found **0 Cache Rules, 0 Cache Response Rules and 0 legacy Page Rules**, Standard caching, Browser Cache TTL **4 hours**, Always Online **off**, and no connected Worker on the overview. The initial review was read-only; the two safeguards below were subsequently applied with explicit owner approval. The staged API Nginx config disables proxy caching and adds no-store on every response. Website gateway/private API responses use no-store; the website proxy preserves application cache headers.

With explicit approval, Browser Cache TTL was changed to **Respect Existing Headers** and an active **Bypass cache** rule was added for every API-host request and all website/www requests except public `/_next/static/` build assets. Persisted dashboard values were rechecked. Rule name: `MyShoppingList private and API cache bypass`; ID `0cdda2afa0b4483fbb7b8c46a5e02aad`. This conservative rule protects authentication, private SSR/account/admin content, private images, errors, OAuth/protocol endpoints and API/health responses without maintaining an incomplete path list. Do not add Cache Everything or ignored-origin Edge TTL rules overriding the bypass. Re-review future rules, Workers and response-header overrides. No DNS, email or bot/security setting was changed by these cache safeguards. To reverse only these cache changes, disable the named rule and restore the previous four-hour Browser Cache TTL after approval; no application release or database restore is involved.

Cloudflare documents its [default cache behavior](https://developers.cloudflare.com/cache/concepts/default-cache-behavior/) and [browser TTL behavior](https://developers.cloudflare.com/cache/how-to/edge-browser-cache-ttl/). After approved activation, repeat anonymous and two-account GETs: no private response may be HIT/STALE/UPDATING or have reusable Age; retain no-store and Set-Cookie. Include login/logout, errors, private attachments and repeated readiness calls. Static-site/configuration checks cannot certify authenticated application isolation.

A live check found Cloudflare returns 403 to Python's default agent, while the same VPS request identified as MyShoppingList-HealthMonitor/1.0 returns 200/HTML. The approved correction sends that explicit agent and retains status/body/redirect/TLS checks, with a request-header regression assertion. The previous installed monitor is backed up at `/var/backups/myshoppinglist-setup/monitor-agent-20261129T111705Z/monitor.py`; the corrected script passed live website and origin/public certificate checks. The final Linux suite passed 38/38, Windows 32/38 with six Linux-only skips, and operations 11/11. Services/timers remain disabled/inactive. No bot/security protection was relaxed. Verify UptimeRobot from its own provider locations; one accepted agent does not establish every monitor can reach the site.

### Recovery PFX and administrator readiness

1. Owner exported the recovery PFX to an approved separate external drive using a hidden SecureString password prompt, AES256_SHA256 and NoClobber. Keep its password separately in secure storage. An exFAT drive does not enforce NTFS account permissions; password protection and secure physical storage matter. Safely eject/disconnect the drive after testing.
2. Owner reported no error in a fresh PowerShell process loading only that PFX with EphemeralKeySet, checking the expected public thumbprint and decrypting a synthetic RSA challenge with the PFX private key. The working certificate was not removed/replaced; the password was never given to the agent or stored in script/command arguments.
3. **Pending by owner choice:** another PC/profile without the original private key must decrypt a synthetic CMS package and verify every manifest hash. Do not test by deleting the working key. Same-PC RSA and earlier CMS round trips do not certify disaster recovery after Windows profile/machine loss. Keep this limitation visible in the final cutover approval.
4. Owner supplied the existing registered administrator sign-in email privately. Verify the exact active non-trial account ID against frozen source and restored target; preserve hashes/state and restrict the private allowlist to approved IDs. No password/reset/replacement user is needed. Configure Admin__AccountIds__0 only after separately approved restore/verification. Never publish customer email/ID/hash inventories here.
5. Preserve all source data, grants and keys/configuration. Production-domain login is fresh; localhost cookies do not move. AI, social, application email/recovery, billing and other optional integrations remain disabled. Recheck outbox/key compatibility at final snapshot; do not revoke incompatible credentials silently.

### UptimeRobot Free guided setup

Use the [Free plan](https://help.uptimerobot.com/en/articles/11604710-who-should-use-uptimerobot-s-free-plan), currently 50 monitors at five-minute intervals with HTTP/keyword checks and no credit card. Owner creates/signs into the account, accepts terms personally and verifies the email. With explicit owner approval on 30 November, UptimeRobot external alerts use the owner's existing verified Gmail account directly. VPS Brevo alerts continue to dev@myshoppinglist.win, which forwards to the same inbox. This avoids dependence on Cloudflare email forwarding for external alerts and needs no additional paid notify-only recipient. Do not share account passwords or enter a payment method/paid trial.

Create these monitors paused until approved cutover, or defer saving if the UI cannot create paused monitors:

| Monitor | Target | Expected success |
| --- | --- | --- |
| Website, HTTP(S) availability | https://myshoppinglist.win/ | 200; verify real application content after activation |
| API live, HTTP(S) availability | https://api.myshoppinglist.win/health/live | API HTTP 200 |
| API ready, keyword response-body check | https://api.myshoppinglist.win/health/ready | HTTP 200 and expected ready status; alert when keyword absent |

Use five-minute checks, normal HTTPS validation and the explicitly approved account email contact. The observed Free UI marks custom HTTP methods and custom success-status lists as premium; HTTP availability defaults accept 2xx/3xx and must not be described as a configured strict-200 GET check. Strict GET/200/body/redirect checks are performed by the prepared VPS monitor. After activation verify the external monitor's actual method and response against the API; add the readiness body check below rather than treating a root-domain Up badge as application readiness. Never enter credentials, customer URLs, cookies, API tokens or PostgreSQL endpoints. Validate actual content rather than a cached/challenge page. Confirm a provider test alert/recovery without stopping production. Free certificate-expiry monitoring is not assumed; it remains on the VPS. External setup enables no VPS timers. The owner created and signed into the Free account. Two existing monitors were reused and paused: website ID 804853060 at https://myshoppinglist.win/ and API-live ID 804853071 changed from the API root to https://api.myshoppinglist.win/health/live. Both have five-minute intervals and persisted Paused states. A provider test notification for the paused API-live monitor was submitted and the owner confirmed receipt. No paid trial, additional recipient, API key, integration credential or status page was created. The UI had no create-paused option, so the third readiness monitor was intentionally not saved. After explicit activation approval, create it against /health/ready with keyword `"status":"ready"`, alert when absent, and verify the actual JSON formatting/content. Create/resume the external monitors only at the approved acceptance stage; a paused monitor does not establish live API readiness. Provider outage/recovery behavior still needs controlled acceptance after cutover without deliberately stopping production.

### Final cutover and rollback approval packet

Present exact build IDs/SHAs, administrator verification, open recovery/monitoring limitations, maintenance time and brief expected outage before asking for write-freeze, final transfer/import and activation approval. Preparation/CI approves none of these.

Follow the ordered procedure above: freeze all local writers; capture/retain a fresh full relational dump and keys; verify transfer, restored fingerprints, credentials, sequences/history and grants; rehearse restoration; review any new migration separately; back up routing/certificate/config; activate backend then frontend from exact approved artifacts; complete registered-account/ownership acceptance; establish the initial backup; only then enable approved timers and designate the VPS authoritative. Keep local writers frozen through handover and optional integrations disabled.

On failed first launch, stop newly activated application services, remove the activation sentinel and leave timers disabled. Restore the backed-up prior website routing, syntax-check Nginx and reload; verify the static website. Preserve the imported database, all new acceptance/production writes, logs and key material. No previous application release exists yet. Never drop/reimport data or resume stale local writers automatically; reconcile newer writes before retry or returning authority to local. After a verified baseline exists, failed routine code deployment restores/restarts/verifies the previous compatible component. Schema/data never roll back automatically.


Final read-only server review still found the activation sentinel absent, all application services and backup/monitor timers inactive, no application database, and successful active/staged Nginx syntax checks. PostgreSQL remains loopback-only. No write freeze, data transfer/import, deployment dispatch, application activation or timer enablement occurred.


## Preparation evidence update — 30 November 2026

The approved 15-file operations/runbook change was committed and pushed to main as `ca28c9414a9d108ed344ce4cfbf900486e6b7eb1`. [Test and build run 46256828192](https://github.com/lyeqing/myshoppinglist-api/actions/runs/46256828192) completed successfully in all three jobs: backend validation, Windows URL validation and Linux production build. Its unexpired backend artifact is ID 15309075751, digest `sha256:2e1a695083445f598d7c37caa4a999e32e8882ee7528eb15d0c556b93df1dff0`, expiring 29 December 2026 at 21:59:50 Adelaide daylight time. It is an available alternative, not an automatic substitution for the selected backend build above. Unrelated backend admin/email and frontend application/package edits were excluded from the commit; neither repository has a GitHub deployment record.

Read-only local administrator lookup on 30 November matched exactly one account for the owner's supplied email. It is active, non-trial, has password credentials and matches the single local administrator allowlist entry. No account ID, password hash or credential was printed/published, and no account/database writes occurred. Recheck the identity/state at the final frozen snapshot and restored database before installing the production allowlist; a preparation lookup is not authorization to grant production access now.

The final cutover approval must acknowledge the independently unverified Windows-profile-loss recovery test, the intentionally unsaved readiness monitor and the need to repeat frozen-source/target integrity and deployed registered-account/cache acceptance. UptimeRobot test-email receipt confirms its notification path, not application availability or database readiness. No local write freeze, production data transfer/import, migration, deployment, application activation or VPS timer enablement is authorized by this evidence update.

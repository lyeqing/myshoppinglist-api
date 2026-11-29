# MyShoppingList production deployment

Status: infrastructure preparation installed, certificate extended, **applications not activated**. Main pushes run tests/builds only; deployments require manual dispatch and PRs are not required. Production import/migrations and initial cutover remain separately approved. Application startup and CI never migrate production.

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
| `/srv/myshoppinglist/{frontend,backend}/releases/<sha>` | Root-owned code; only frontend `.next/cache` writable by msl-web |
| Component `current`, `previous` | Root-owned activation/rollback links |
| `/usr/local/libexec/myshoppinglist/` | Root-owned deployment and maintenance scripts |
| `/etc/myshoppinglist/` | Root-owned 0711; env/ingress files 0600; PFX root:msl-api 0640; systemd reads env before dropping privileges |
| `/var/lib/myshoppinglist/keys` | msl-api 0700 persistent protected keys |
| `/var/lib/myshoppinglist/migrations` | root:msl-api 0750; reviewed bundles also root:msl-api 0750 |
| `/var/log/myshoppinglist/backend` | msl-api 0750; persistent across releases |
| `/var/backups/myshoppinglist` | Root-only 0700; customer data and secrets |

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

Direct pushes to main remain allowed. No mandatory PRs, merges, branch-protection approval or second reviewers are configured. Each repository has two independent workflows:

1. **Test and build** (`build.yml`) runs on every main push. It calls the existing security suite, builds on a GitHub Linux runner and uploads an immutable artifact tagged with commit SHA and attempt. It has no deployment steps or credentials. New pushes cancel obsolete builds, never production deployment.
2. Review the successful build summary: commit, commit date, build date, change list and **build run ID**. Production remains unchanged after any number of pushes.
3. Open **Actions → Deploy tested build → Run workflow**, keep branch **main**, paste that build run ID and click **Run workflow**. That click is deployment approval. No second reviewer or environment approval is required.
4. Deployment verifies the selected run belongs to this repository's build.yml, came from a main push, completed successfully and has an unexpired artifact for the exact SHA/attempt. It downloads the immutable artifact by ID, checks GitHub's archive digest and the package checksum, then deploys without rebuilding. Failed/cancelled/in-progress/foreign/PR builds and missing/expired artifacts fail closed.
5. The deployment summary shows commit/date/build, approving actor and a comparison with the last successful production deployment, including previously unpublished pushes. GitHub Deployments records use the **selected artifact SHA**, which can differ from the workflow's current main SHA. Full changes are linked.

Frontend/backend are approved independently in their own repositories. New deployment requests supersede an older queued request; an active deployment is never automatically cancelled. Explicitly selecting an older successful artifact is allowed, for example for rollback; it is never silently replaced with latest. A shared VPS lock serializes activation across components.

Run workflow becomes available after deploy.yml is committed to main. Users need repository write access. Direct push access intentionally permits changing workflow code and is trusted. Store a different `PRODUCTION_DEPLOY_KEY` in each repository's Actions secrets and the verified VPS host-key line in `PRODUCTION_KNOWN_HOSTS`. No deployment secrets are passed to build jobs. No protected-environment or PR gate is configured: manual workflow dispatch is the approval mechanism.

Actions remain pinned to inspected hashes. Frontend uses Node 26.13.1/npm ci/lockfile; backend uses SDK 10.0.115/framework-dependent linux-x64 publish. CI retains fixture browsers, audits and disposable PostgreSQL 18. Test database passwords are fixtures, never production secrets. Artifacts are retained 30 days. Dirty-tree local packages are test artifacts, not certified releases. No builds occur on the VPS.

API artifacts also include EF 10.0.11 bundle/idempotent SQL for separate review; routine deployment never executes them. The same artifact/checksum may be retried. Different artifact bytes for an already installed SHA are rejected; use the original retained artifact or explicit server rollback.

The forced SSH command accepts only `deploy <40-hex-sha> <64-hex-checksum>` and streams a bounded archive. Extraction rejects traversal, links, devices, secret files, excess size and identity mismatches. Checksums detect corruption; trusted Actions access/restricted keys authorize releases. Root-owned home/authorized_keys/scripts prevent removing restrictions. During preparation `/etc/myshoppinglist/deployment-enabled` is **absent**: even valid deployment commands fail before staging or service changes. Only separately approved initial cutover may create that root-owned sentinel.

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

Final approved cutover:

1. Agree a short local write-freeze/maintenance window, including workers. Capture a fresh dump, migration history, UTC table fingerprints, sequence state and required key material. Keep the original protected backup. No writes between snapshot and cutover may be discarded.
2. Transfer over the owner's SSH connection, verify SHA-256 end to end and install the dump root-only under `/var/backups/myshoppinglist`. Deployment keys cannot import databases; never place customer backups in GitHub artifacts.
3. After explicit import approval, run `sudo /usr/local/libexec/myshoppinglist/migrate.sh --initialize /var/backups/myshoppinglist/<backup>.dump <sha256> --approved`. It refuses existing database/roles/migration config; generates private passwords, creates msl_migrate owner and msl_runtime DML roles, restores as the owner and installs runtime/default grants. Runtime cannot modify EF history or create/drop schema objects. A partial restore is preserved for inspection, never dropped/reset on retry.
4. On the VPS compare fingerprints, account IDs/hashes, relationships, sequences and retained receipts/history against the frozen source. Check runtime reads/writes and denied DDL/history updates. Run `restore-rehearsal.sh <dump>` against a disposable VPS database. Its count summary proves restoration, not full source equivalence.
5. If migrations are pending, review SQL and rehearse on a disposable restored database before separate approval. Install the reviewed bundle root:msl-api 0750 under `/var/lib/myshoppinglist/migrations`. Run `migrate.sh <bundle> <sha256> --approved`: it backs up first and uses non-root systemd execution with private owner credentials. Recheck grants after new tables/functions. Startup/routine CI never migrate.
6. The inspected database already has all 29 checked-in migrations. Recheck against the approved release. Verify the owner's restored account ID before granting administrator access privately. Review OAuth/key compatibility independently.

## Activation and verification

Enable application units after approval without starting them until initial artifacts are available. Deploy backend first, then frontend. DNS/certificates/Nginx must be ready for HTTPS verification. CI production secrets may be installed during preparation, but leave the root-only deployment-enabled sentinel absent. Do not dispatch initial deployment or create that sentinel until separate import/cutover approval. Thereafter Run workflow approves each routine code deployment.

Activation holds a shared server lock across repositories, validates/stages the archive, atomically switches the selected link and restarts only that service. It checks local readiness/schema, origin and public HTTPS, website HTML and unauthenticated gateway status. Failure restores/restarts/verifies previous code; a failed first deployment stops that component. Same revision/checksum retries are accepted; different bytes for the same revision fail closed. Deployment logs record both active revisions. Code rollback never reverses schema changes.

Full acceptance additionally requires an existing-account HTTPS login/reload/logout (owner enters the password), list read/edit persistence, ownership isolation, mobile bearer authorization, client-IP/rate-limit separation, forged-forwarding rejection and a controlled failed-release rollback. Health checks alone do not certify those journeys. Check Cloudflare caching: private/API/account/AI responses must never be blanket-cached.

Manual approved code rollback:

```bash
sudo /usr/local/libexec/myshoppinglist/rollback.sh frontend --approved
sudo /usr/local/libexec/myshoppinglist/rollback.sh backend --approved
```

Prefer compatible additive schema changes. Destructive restores/down migrations require explicit approval and a recovery plan preserving newer customer writes/receipts. Retain migration safeguards that refuse deleting populated receipts.

## Maintenance

- backup.sh creates root-only custom-format database dumps, separate key/config archives and checksums; verifies archive readability; retains 14 days locally. Enable its timer only after an initial restore check. Daily schedule is 16:30 UTC with jitter (03:00 Adelaide in daylight saving, 02:00 standard time).
- VPS-local backups do not survive VPS/disk loss. Select an owner-controlled off-server destination, encrypt copies and test recovery there before claiming disaster recovery readiness. No paid destination is configured.
- Local monitoring checks readiness, origin/public HTTPS, disk below 85% and backup age under 26 hours. Failed checks mark its systemd unit failed; no email is sent automatically. Use existing `tools/operations/uptime_probe.py` and SMTP helper on an approved external host/scheduler for independent outage alerts. Same-VPS monitoring cannot reliably report complete VPS loss. No external monitor/live transport is activated.
- API files retain existing 10 MiB rolling limits and 14-file retention, using a persistent log symlink. Frontend uses journald. Nginx logs omit query strings/referrers/cookies/authentication. Verify installed logrotate rules cover new `/var/log/nginx/*.log` files; inspect journal/disk growth before changing shared host policy.
- Keep current/previous and at least five successful releases. Older release deletion is manual: inspect canonical paths/active links, then approve removal of only obsolete SHA-named directories. Retained releases count toward disk monitoring.
- Operational commands: systemctl status myshoppinglist-frontend/myshoppinglist-backend; journalctl -u myshoppinglist-backend; systemctl list-timers 'myshoppinglist-*'; df -h /; ss -lnt; nginx -t. Never print service environments/private payloads for diagnostics.
- Rotate deployment keys independently; test replacements before removing old keys. Rotate shared ingress consistently across all three components during approved maintenance. Keep old decryption certificates until dependent keys/payloads/grants retire.

## Evidence and remaining acceptance

Local preparation on 29 November 2026: official checksum-verified Node 26.13.1; Next production build/TypeScript passed; changed-file ESLint passed; 10 frontend ingress/routing/security tests passed; 16 backend ingress/request-security tests passed including production cookie/origin/HTTPS pipeline; 11 Python operations tests passed; 12 desktop/mobile production public-page browser tests and 28 production routing/account-security/social browser tests passed. The original thirteen archive/PR-policy preparation checks were historical and superseded by the manual-approval workflow. Current repository release tests pass: 15 backend and 7 frontend cases covering archive boundaries, successful-build identity, failed/cancelled/in-progress/foreign/expired/mismatched artifacts and non-main dispatch rejection. These tests are included in both existing security workflows. All six workflows' YAML/embedded shell syntax passed. Linux-targeted .NET publish with SDK 10.0.115 and Linux EF bundle/idempotent migration SQL generation passed; no migration was applied. These are local/fixture results, not live provider acceptance.

The protected local backup restored successfully on disposable PostgreSQL 18.6: 57 public-table fingerprints match, 3 accounts, 29 applied migrations, no pending checked-in migrations, zero encrypted outbox payloads. Evidence is in ignored ACL-restricted `.local-backups/production-rehearsal-*`; no customer records/credentials are included here. Raw time-zone-dependent comparison initially differed; the UTC-normalized comparison passed. Windows process-wrapper issues were resolved and the owned cluster was stopped.

Frontend package inspection: no private environment/API configuration or archive links. Its Windows-built package is a test artifact, not the production Linux release. Cloudflare networks matched official published IPv4/IPv6 lists exactly. Syntax/static checks do not certify privileged script behavior on the VPS.

Still required: Linux CI release artifacts; workflow changes committed to main and manual-dispatch acceptance; fresh frozen-source import and VPS grants/integrity checks; off-server backup/external monitor; existing-account deployed journey and failed-release rollback. See preparation status below. No production data import, initial cutover or paid activation is authorized by preparation.

## Infrastructure preparation status — 29 November 2026

- Installed the four dedicated accounts, root-owned deployment/maintenance scripts, restricted sudoers and six systemd service/timer files. Both application services and both timers are **disabled and inactive**; no release links or application processes were created.
- Generated protected shared ingress credentials and an RSA Data Protection PFX. Verified matching ingress values, root-only environment files, API access to its PFX and denied frontend access to API configuration. Runtime database credentials remain uninitialized placeholders.
- Installed separate forced-command public keys for msl-deploy-web/api. Stored each private key only in ACL-restricted local storage and encrypted matching repository Actions secrets. Pinned the VPS host key through the trusted personal SSH connection. Both keys passed live negative tests: shell command exit 1, port forwarding administratively denied and otherwise valid deployment commands exit 78 while initial cutover is locked.
- Existing Nginx/Let's Encrypt/PostgreSQL/SSH configuration was backed up root-only at `/var/backups/myshoppinglist-setup/20261129T081230Z/before-configuration.tgz`. Certificate changes have an additional root-only backup at `/var/backups/myshoppinglist-setup/certificate-20261129T081931Z/before-certificate.tgz`.
- The owner manually added the proxied Cloudflare A record `api → 139.99.238.160`, TTL Auto. No email DNS records were changed by this work.
- Extended the existing Let's Encrypt lineage to apex, www and api; certificate expiry is **27 February 2027**. Nginx was syntax-checked and reloaded for the certificate; the existing website configuration hash remained unchanged. The certificate renewal dry run passed for all three names. Origin hostname/TLS verification and public HTTPS verification passed for each hostname; these checks do not claim application readiness.
- Staged the production Nginx candidate and Cloudflare trust configuration under `/etc/myshoppinglist/`; validated using `/etc/myshoppinglist/nginx-validation.conf`. They are **not enabled** and do not route traffic to either application.
- `/etc/myshoppinglist/deployment-enabled` remains absent. PostgreSQL still contains only postgres/template databases. No data was copied/imported to the VPS, no migration was run, no application service was enabled/started, and no GitHub deployment was dispatched.
- GitHub direct pushes remain allowed; no branch protection, required PR, environment reviewer or second-reviewer requirement was installed. Publishing these workflows enables build-only automation; no deployment is triggered by a push.

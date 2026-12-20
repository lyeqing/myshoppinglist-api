# Production backup operations

## Publication and transfer

The existing daily timer starts at 16:30 UTC with up to ten minutes of jitter. Under the backup lock the job checks the recipient and available tmpfs space. It stages the dump, fingerprints, configuration and manifest in a private directory under /run. An exported read-only PostgreSQL snapshot binds the dump to the table fingerprints. The configuration archive is collected separately. Avoid concurrent configuration changes.

The job checks the dump catalog, streams the four-member tar through OpenSSL CMS AES-256, validates its envelope and publishes only ciphertext, SHA-256 and version 2 metadata. No private recipient key is required on Linux. A failed job requires checking the success marker, reference links and any abandoned workspace before retry. The Windows verifier limits packages to 256 MiB. Review capacity before growth reaches that limit.

Seven daily and four ISO-week links share sets. The last success each UTC day and first success each ISO week are retained. Existing plaintext sets and their cached encrypted exports are frozen. The protected legacy index binds timestamps to ciphertext hashes. A missing export must be investigated, never silently recreated. New migrations require a successful encrypted backup and integrity gate. The initialization procedure remains separate.

The restricted SSH account supports list, checksum, fetch and ack. The fixed privileged ack command accepts the timestamp and digest on standard input and verifies the latest successful set. Windows rechecks every advertised package before acknowledgement and replaces its local success record only after acceptance. It never prunes local packages. The logon and four-hour schedule requires a logged-on computer.

## Signals and response

The five-minute monitor checks server freshness (26 hours), retention references, retained bytes, recipient expiry (30 days) and the age of the confirmed Windows snapshot (48-hour warning, 72-hour critical). Repeat receipts for old data cannot reset that age. During publication the monitor skips locked backup signals. Inspect the protected integrity and Windows receipt records alongside the current success marker. If Windows is stale, check task status, power, free space, certificate availability and host pinning, then retry the documented pull. Never disable host verification. If a checksum differs, preserve both copies and use the [recovery procedure](BACKUP_RECOVERY.md) on trusted evidence.

SQLite preserves incident history and pending sends. Transitions, escalation, daily reminders and recovery use the existing STARTTLS sender. SMTP retries wait 15 minutes and retain ordering by signal. A provider accepting mail does not prove inbox delivery. A stopped host cannot send its own alerts.

## Controlled cutover and rollback

For a one-time legacy cutover use a reviewed root-owned mode 0700 directory containing the deploy scripts and sudoers subdirectory. Supply protected previous.sha256 with absolute installed script, rule and recipient paths and verified.json mapping each historical UTC stamp to its verified Windows SHA-256. Keep both files outside Git. Preflight syntax, backup integrity, time until the next poll and the Windows task. Run install-backup-hardening.sh --approved under operator supervision. The installer checks locks, drift, pending mail and sudoers, and records a protected rollback directory. It does not run migrations. Run the backup unit and Windows task promptly and inspect all signals. Compare installed bytes after any repair.

For rollback coordinate the backup and deployment locks and suspend competing backup operations during approved maintenance. Preserve the current encrypted sets, SQLite state, receipts and links first. Prefer correcting a failed component in place. Never run the pre-transition retention code against mixed sets. If a full reversal is authorised, isolate the encrypted generation first, reconstruct the saved legacy links and success marker, restore the matching scripts and validated sudoers together, and reconcile unsent mail before selecting an incident database. Restore the protected prior Windows script only with its compatible export protocol. Recheck permissions, timers, application readiness and a fresh recovery test. Restoring old backup scripts would resume plaintext publication.

## Outstanding history

On 20 December 2026 the encrypted cutover preserved nine legacy plaintext sets and cached exports, an older flat dump, setup archives, a residual rehearsal database and historical Windows files. Additional test schemas were included in the full recovery comparison. No historical cleanup or privilege change is authorised by this runbook. Inventory dependencies and obtain a separate decision for each target. Keep specific private identifiers and operational evidence outside this public repository.

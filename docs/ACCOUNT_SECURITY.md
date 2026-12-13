# Password recovery and notification delivery

Social sign-in follow-up (15 November 2026): [Google/Facebook/Microsoft setup](SOCIAL_AUTHENTICATION.md) describes shared sessions, explicit linking, last-method protection and verified password enrollment for social-only accounts. Existing password/recovery behavior remains available. Provider credentials and social schema activation remain separate.

Local implementation, 1 November 2026. This adds working recovery/password-change workflows and optional email transports. It does **not** configure a provider, send external email, change the application database or activate production services. All browser and transport verification uses disposable accounts and a loopback SMTP receiver.

## Production email activation — 13 December 2026

Email delivery is now enabled on the production API using Brevo SMTP (`smtp-relay.brevo.com:587`, mandatory STARTTLS), customer sender `noreply@myshoppinglist.win` and Reply-To `support@myshoppinglist.win`. Credentials were transferred from this project's existing local User Secrets into the protected production `/etc/myshoppinglist/backend.env`; no credentials were added to tracked files or logs. No application binary or database migration was deployed for this activation. Forgot-password recovery remains disabled; administrator operations remain disabled/in simulation.

Preflight confirmed the email-outbox, social-sign-in and account-email-change migrations, persistent Data Protection directory/certificate, an empty email queue, successful STARTTLS connectivity and SMTP authentication from the production host. Protected configuration backup: `/var/backups/myshoppinglist-setup/email-delivery-20261213T042912Z/backend.env`. Backend restart and the deployed service/schema/HTTPS verifier passed. The signed-in production account settings now expose email verification rather than the unavailable message; Google remains connected and password sign-in remains active. Existing shopping test list 2649 still displays 16 items.

Validation: `dotnet test tests/myshoppinglist-api.Tests/myshoppinglist-api.Tests.csproj --no-restore -p:OutputPath=bin/CodexEmailActivation/ --filter "FullyQualifiedName~EmailDeliveryTests|FullyQualifiedName~EmailConfigurationTests|FullyQualifiedName~EmailOutboxTests|FullyQualifiedName~AccountSecurityTests|FullyQualifiedName~SocialAuthenticationTests" --nologo --verbosity minimal` passed **48 tests, 0 failures, 0 skips**, against isolated loopback PostgreSQL schemas with fixture transports and a separate test profile. This included Google-only verified password enrollment and consumed-link rejection; fixtures do not certify live inbox delivery.

A controlled plain-text production SMTP message was accepted by Brevo for the owner's approved test mailbox, subject `MyShoppingList production email delivery test`. This transport test did not exercise the application outbox or issue a verification/reset capability. The owner confirmed actual receipt of the controlled email on 13 December 2026. A complete live Google-only add-password journey remains pending test-account selection. The existing Louis Liu account already has a password and cannot demonstrate first-password enrollment. No password, account email, list, product, price or AI authorization was changed by the activation/test.

Rollback: set `EmailDelivery__Enabled=false` in the protected environment and restart `myshoppinglist-backend.service`, then run `/usr/local/libexec/myshoppinglist/verify-deployment.sh backend`. Restore the recorded configuration backup only after checking for later settings changes. Disabling delivery pauses queued sends/maintenance; review the queue before re-enabling. Successful already-accepted email cannot be recalled. The worker's existing seven-day completed-email metadata retention is active; shopping test data is unaffected.

## Schema and compatibility

`20261101001539_AddAccountRecoveryAndEmailOutbox` adds only `AccountCredentialChanges` and `EmailOutboxMessages`. Existing account/list/product columns are unchanged, so ordinary authentication and shopping reads do not acquire a dependency on the new tables. Apply the migration before using password changes, enabling recovery or processing email. Existing hashes, sessions, ownership keys and saved prices are preserved. No existing accounts are marked verified or assigned new passwords.

The down migration locks both tables and refuses to erase any credential/delivery history. Disable the features and review recovery/retention before rollback. Tests rehearse additive upgrade, customer/catalog preservation, empty rollback and refusal to discard history. No migration was applied to an application/production target.

## Customer workflow

- **Settings → Password and account security** verifies the current password and expected account, validates the new password with the registration policy, then changes credentials under an account-row lock. The user is signed out on all devices. Lists and product data are preserved.
- **Sign in → Forgot password?** acknowledges every syntactically valid email identically. Both known and unknown addresses take the same encrypted enqueue path; account lookup is deferred to the worker. No account-existence result or reset proof is returned through the API.
- Requests for one normalized address are grouped for ten minutes with a database advisory lock, across application instances. Request/complete/change routes also have a five-per-fifteen-minute peer budget and existing CSRF/ingress protections. A bounded pending queue prevents unlimited recovery backlog. Trusted client-IP forwarding behind the website gateway still requires deployment configuration.
- The worker sends a purpose-bound, authenticated-encrypted reset capability to an active registered account's mailbox. It expires within fifteen minutes of the request, contains random entropy, and is tied to the current password hash/salt fingerprint. The capability is created in memory for sending; no reusable plaintext proof is persisted or logged.
- The link uses a URL **fragment**, never a query string. The website removes it from history, holds it only in component memory and accepts same-tab fragment changes. It sends the proof only in the CSRF-protected completion body. Refreshing after removal requires reopening the email link. Recovery pages are noindex/no-referrer and excluded from the public sitemap.
- Completion rechecks expiry and the credential fingerprint under the same account lock as password changes. Exactly one concurrent use can change the credential; the new random salt invalidates this and every older issued reset link, including when the chosen password text is unchanged. Invalid, expired, tampered and used links have the same error. No automatic sign-in occurs.
- Changes revoke all owned browser/native sessions, AI connections, OAuth tokens/authorizations and extension devices, cancel pending extension work and invalidate queued recovery requests atomically with the credential update. Consent rechecks its source session under the account lock, so a stale browser request cannot create a fresh grant after revocation. A password-change notice is queued when delivery is enabled.

Email ownership verification at registration remains unimplemented; the product does not claim that a registration email has been verified. Recovery proves access to the destination mailbox. MFA is not introduced by this work.

## Application email configuration

Defaults remain `EmailDelivery:Enabled=false`, `AccountRecovery:Enabled=false`, and `Operations:SimulateDelivery=true`. Configuration examples are placeholders, not activation:

```json
{
  "EmailDelivery": {
    "Enabled": true,
    "Host": "smtp.example.test",
    "Port": 587,
    "ImplicitTls": false,
    "FromAddress": "alerts@example.test",
    "Username": "configured-through-private-environment",
    "Password": "configured-through-private-environment",
    "TimeoutSeconds": 15,
    "MaximumAttempts": 3
  },
  "AccountRecovery": { "Enabled": true, "WebsiteOrigin": "https://shopping.example.test" },
  "AccountSecurity": {
    "KeyDirectory": "/restricted/persistent/myshoppinglist-keys",
    "KeyCertificatePath": "/restricted/secrets/key-encryption.pfx",
    "KeyCertificatePassword": "configured-through-private-environment"
  },
  "Operations": { "Enabled": true, "SimulateDelivery": false, "IncidentRecipients": ["owner@example.test"] }
}
```

Use mandatory STARTTLS on 587 or `ImplicitTls=true` for a provider requiring TLS on connect (normally 465). MailKit performs normal certificate validation; there is no protocol logging, certificate bypass or opportunistic plaintext fallback. Credentials must be supplied together. Explicit plaintext is allowed only with `AllowLoopbackWithoutTls=true`, an exact loopback IP, no credentials and Development; this is for local fixtures.

Production email/recovery refuses startup without a persistent Data Protection directory and a private RSA key-encryption certificate (at least 2048 bits). Share the protected key ring between replicas; restrict directory/certificate access; back up keys and the certificate independently of PostgreSQL. Losing them prevents queued payload decryption and invalidates pending links. Retain the certificate needed by existing keys when planning rotation. Do not put keys in a public web directory, source control or published artifacts.

Review migration/runtime grants on the two new tables. Select a verified sender and provider, configure the sender's required DNS protections, and verify acceptance, actual inbox delivery, failure/retry and recovery with approved addresses before activation. `sent` means SMTP accepted the message, not proof of inbox delivery.

## Brevo preparation (28 November 2026)

The checked-in SMTP settings now target Brevo using `smtp-relay.brevo.com`, port `587` and mandatory STARTTLS (`ImplicitTls=false`, `AllowLoopbackWithoutTls=false`). Delivery remains disabled and credentials remain blank in tracked configuration. This preparation does not activate password recovery, incident delivery or the independent probe. No Brevo account configuration or external delivery has been verified.

Sender settings use the existing transport and outbox:

| Setting | Configured value | Purpose |
| --- | --- | --- |
| `EmailDelivery:FromAddress` | `noreply@myshoppinglist.win` | Customer account emails and fallback sender |
| `EmailDelivery:CustomerReplyToAddress` | `support@myshoppinglist.win` | Reply-To for customer emails |
| `EmailDelivery:IncidentFromAddress` | `error@myshoppinglist.win` | Administrator incident opening/recovery reports |
| `Operations:IncidentRecipients` | `["admin@myshoppinglist.win"]` | Administrator incident recipients |

Only outbox messages linked to an existing administrator alert-delivery record use the incident sender. Customer security notices use the customer sender, even though they share the `security_alert` kind. This classification is resolved from database metadata at delivery, rather than saved payload flags or recipient addresses; existing queued messages need no migration. Blank optional incident-sender/Reply-To settings preserve single-sender configurations. Enabled delivery validates both optional addresses. Administrator reports have no customer Reply-To header. Existing incident grouping, cooldowns and critical-severity rules remain; this does not send an email for every individual exception. `Operations:Enabled=false` and `Operations:SimulateDelivery=true` remain unchanged.

The owner reports domain authentication and Cloudflare forwarding for `admin@`/`support@` are complete; these have not been independently checked. Verify both outgoing sender addresses in Brevo before live testing. Development credentials can be stored using .NET User Secrets for this project's `UserSecretsId`; Production should use its host's private environment/secret configuration and a separate Brevo SMTP key. User Secrets are stored outside Git as plaintext JSON and are loaded automatically only in Development. Local JSON or environment overrides can supersede User Secrets in this application; check effective configuration without displaying secret values.

### Prepare the Brevo account

1. Choose the sender email address and domain. In Brevo's sender/domain settings, add the domain and publish the exact authentication DNS records Brevo supplies through your DNS provider. Wait for Brevo to confirm authentication; do not invent or copy DNS values from another account.
2. Add and verify the transactional sender. The application's `FromAddress` must match the verified sender address. The existing application generates its own email subjects and bodies, so a Brevo template is not required for this SMTP integration.
3. Open [Settings > SMTP & API > SMTP](https://app.brevo.com/settings/keys/smtp). Copy the displayed SMTP login; it can differ from the account login and sender address.
4. When ready to configure credentials, generate a standard SMTP key named for this application/environment (for example, `MyShoppingList-development`). Store the full key in a password manager immediately. Use this SMTP key as the password, rather than an API key or the Brevo account password. Complete any identity verification in Brevo itself.
5. Check that transactional sending is active in the account and review its current free-plan sending allowance before activation. Brevo may require account activation or approval of a new sending IP. Keys can be deactivated after 90 days without a successful send, so a key prepared now may need reactivation or replacement before future use.

### Supply private runtime configuration

Use the API host's private environment/secret configuration, keeping the actual values out of tracked files, chat, screenshots and shell history. The .NET environment variable names are:

| Variable | Value |
| --- | --- |
| `EmailDelivery__FromAddress` | Verified customer sender; defaults to `noreply@myshoppinglist.win` |
| `EmailDelivery__IncidentFromAddress` | Verified incident sender; defaults to `error@myshoppinglist.win` |
| `EmailDelivery__CustomerReplyToAddress` | Customer support mailbox; defaults to `support@myshoppinglist.win` |
| `EmailDelivery__Username` | SMTP login shown by Brevo |
| `EmailDelivery__Password` | Full Brevo SMTP key |
| `EmailDelivery__Enabled` | `false` during preparation |

The application reads these through its existing .NET configuration; no additional SDK or provider service is needed. Set variables on the process/service that actually runs the API. Environment overrides take precedence over checked-in settings; inspect existing deployment overrides before activation without printing secrets.

### Future activation and verification

After the owner authorizes live delivery, confirm the database schema and protected Data Protection configuration described above, review pending outbox messages, and select an approved test recipient before setting `EmailDelivery__Enabled=true` and restarting the API through its normal host. Enabling delivery starts the outbox worker and may process existing pending messages; it also makes existing account email workflows available where their origin prerequisites are met.

Enable password recovery separately only after setting the correct `AccountRecovery__WebsiteOrigin` and verifying the intended workflow. Keep incident simulation enabled until live incident notifications are authorized. The independent Python monitor uses its separate `MYSHOPPINGLIST_SMTP_*` configuration and is not configured by these API settings.

Verify a controlled message in Brevo's transactional logs and in the recipient's actual inbox, then verify the relevant account journey and failure/retry behavior. Record actual results and limits; SMTP acceptance alone is not evidence of inbox delivery. No external test message was sent during preparation.

Provider references: [Brevo SMTP setup](https://help.brevo.com/hc/en-us/articles/7924908994450-Send-transactional-emails-using-Brevo-SMTP), [SMTP key management](https://help.brevo.com/hc/en-us/articles/7959631848850-Create-and-manage-your-SMTP-keys) and [SMTP troubleshooting/activation](https://help.brevo.com/hc/en-us/articles/115000188150-Troubleshooting-Issues-with-Brevo-SMTP).

### Sender routing verification (28 November 2026)

Final focused regression: **39 passed, 0 failed, 0 skipped**. Filter: `FullyQualifiedName~EmailDeliveryTests|FullyQualifiedName~EmailConfigurationTests|FullyQualifiedName~EmailOutboxTests|FullyQualifiedName~AccountSecurityTests|FullyQualifiedName~OperationsTests`, using `dotnet test tests/myshoppinglist-api.Tests/myshoppinglist-api.Tests.csproj --no-restore -p:OutputPath=bin/CodexBrevoSenders/ --nologo --verbosity minimal`. Compilation succeeded without reported warnings. The initial run without a test database passed 18 and skipped 21; the final run supplied a fresh disposable loopback PostgreSQL cluster, isolated test schemas and a temporary profile so personal SMTP secrets were not loaded. The disposable server was stopped afterward. No application database migration or live email activation occurred.

Local SMTP fixtures verified sender headers and envelope addresses for customer/incident and single-sender fallback configurations, customer Reply-To, private multiple recipients, invalid-address/header-injection rejection and mandatory STARTTLS refusal. Relational tests verified customer security notices cannot select the incident sender through payload flags, incident opening/recovery classification across retry, and existing account recovery/incident regressions. Fixtures do not verify Brevo credentials, actual sender approval, Cloudflare forwarding, live inbox delivery or a deployed customer journey. The independent monitor remains a separate configuration and was not changed.

## Durable delivery, privacy and incidents

The shared PostgreSQL outbox encrypts recipients/content with Data Protection. Only fixed message kinds are accepted. Claim leases are committed before network calls; SMTP does not hold customer locks. Multiple workers use `FOR UPDATE SKIP LOCKED`, claim tokens, bounded attempts/timeouts and delayed retries. Successful/terminal jobs clear encrypted payloads. Completed metadata is retained for seven days while the email worker is enabled. Disabling the worker pauses its maintenance; review retained pending jobs when turning delivery off.

Transport is **at least once**: if SMTP accepts a message but recording the result fails, a later retry may duplicate it. Stable message IDs support provider deduplication but do not promise exactly-once inbox delivery. Reset links remain single-use despite duplicate emails. Failed jobs remain truthful `failed` records, never `sent`. Logs contain fixed categories/message references rather than SMTP exception strings, addresses or links.

Existing incident grouping/cooldowns remain. Real critical incidents enter the same outbox using their unique delivery IDs; repeated dispatch cannot create a second queued intent. Administrator `simulation:*` incidents never enter the live outbox, even when SMTP is enabled. Multiple private alert recipients are blind-copied. The dashboard distinguishes simulation, pending, sent and failed outcomes and does not claim that a configured recipient proves delivery.

Failed/not-configured sends do not consume the successful-send cooldown. A live recovery notification waits for the corresponding opening notification to be accepted; if that opening fails permanently, recovery is suppressed. Simulations still record their own open/recovery outcomes without entering live delivery. The independent probe follows the same ordering and cooldown rules.

The generic email outbox is not a customer-export endpoint. Its encrypted payloads are not included by the account export tool. Credential-change timestamps contain no passwords/proofs. Support-reviewed account deletion should also cancel pending messages for the known account address and review the seven-day email metadata retention.

## Independent outage email

The Python uptime probe can now deliver from its own SQLite outbox while the application/PostgreSQL is unavailable. It must run outside that failure domain. The default remains simulation, in `uptime-simulation.sqlite3`; explicit live mode uses a separate `uptime-live.sqlite3`, so simulated history cannot be replayed as live mail.

Configure privately:

- `MYSHOPPINGLIST_MONITOR_ID`: stable, unique environment identifier (letters/digits/dot/underscore/hyphen, at most 64 characters).
- `MYSHOPPINGLIST_INCIDENT_RECIPIENTS`: one to five comma-separated addresses.
- `MYSHOPPINGLIST_SMTP_HOST`, `MYSHOPPINGLIST_SMTP_PORT`, `MYSHOPPINGLIST_SMTP_FROM`.
- Optional matching `MYSHOPPINGLIST_SMTP_USERNAME` / `MYSHOPPINGLIST_SMTP_PASSWORD` and `MYSHOPPINGLIST_SMTP_IMPLICIT_TLS=true` for implicit TLS.

```powershell
python tools/operations/uptime_probe.py --base-url https://api.example.test --state-dir /restricted/persistent/monitor --send-email
```

`--send-email` cannot be combined with `--simulate`. Plaintext SMTP needs `--allow-loopback-smtp`, a loopback health target with `--allow-loopback-http`, an exact loopback SMTP IP and no credentials. Never use that switch for deployment. Delivery attempts use SQLite claims/retries, mandatory TLS and fixed messages; exceptions are not retained. A failed or pending delivery makes the invocation unsuccessful even if health has recovered. Schedule bounded invocations with an appropriate process timeout. Outbox claims recover after an interrupted sender; SMTP delivery may be duplicated after ambiguous acceptance. Finished history is retained for thirty days and CLI output is bounded to fifty records.

Independent placement, scheduling, protected SQLite storage, actual provider credentials and external delivery remain deployment responsibilities. No monitor/scheduler was installed and no external message was sent here.

Design references: [OWASP forgot-password guidance](https://cheatsheetseries.owasp.org/cheatsheets/Forgot_Password_Cheat_Sheet.html) and [MailKit mandatory STARTTLS behavior](https://mimekit.net/docs/html/M_MailKit_Net_Smtp_SmtpClient_ConnectAsync_2.htm).

## Administrator sign-in and tab synchronisation

Administrator routes retain server-side authorization and distinguish signed-out, forbidden and unavailable checks. The access screen reuses the email/password form directly on the requested route; a signed-in non-administrator can explicitly sign out and use another account. Signing in never grants an administrator role, and an unavailable authorization service is not treated as a permission grant.

Successful authentication and logout notify other same-origin tabs using an opaque random notification value, never credentials or account data. Receiving tabs clear/remount private views and refresh server authorization; storage, broadcast and focus handling avoid notification loops. Existing request generation/abort protections still fence late responses. No administrator allowlist, OAuth grant, recovery activation or live account permission is changed by this fix.

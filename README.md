# MyShoppingList API

OVH deployment preparation, automatic main builds and manually approved artifact deployment, data preservation and recovery: [production deployment](docs/PRODUCTION_DEPLOYMENT.md). Preparation is not activation; follow the separate server/import/cutover approvals.

Google, Facebook and Microsoft sign-in, explicit account linking and verified email/password enrollment for social-only accounts: [social authentication setup](docs/SOCIAL_AUTHENTICATION.md). Providers default off; developer credentials, callback registration and the reviewed social migration are required before activation.

Security review and deployment requirements: [audit](docs/SECURITY_AUDIT.md), [architecture](docs/SECURITY_ARCHITECTURE.md), [MCP security](docs/MCP_SECURITY.md), [WebMCP evaluation](docs/WEBMCP_EVALUATION.md), and [test evidence](docs/SECURITY_TESTING.md).

Password changes, recovery, encrypted email delivery and independent outage notifications: [account security setup](docs/ACCOUNT_SECURITY.md). Delivery/recovery are disabled by default; the additive migration is required before enabling these workflows.

For the current local release, verification evidence and unactivated external prerequisites, start with [release readiness](docs/RELEASE_READINESS.md) and the [work plan](docs/MYSHOPPINGLIST_CODEX_WORK_PLAN.md). Test-only billing, simulated delivery and fixture-tested capture are not production payment, delivered-email or retailer-permission claims. Private `appsettings.Local.json` is excluded from published API packages.

The current API requires the current database schema even when optional integrations are disabled. In particular, ordinary session restoration uses `UserCurrentLists`. A `42P01` missing-table error means the selected database/schema must be checked for pending migrations. Back up and verify the target before applying migrations; do not reset the database or create individual tables manually. `/health/ready` checks both connectivity and migration history. See [local schema troubleshooting](docs/RELEASE_READINESS.md#local-schema-troubleshooting).

ASP.NET Core 10 / EF Core / PostgreSQL backend with registered/trial accounts, private products and observations, list planning/comparison, optional browser capture and scoped OAuth MCP. AI research reuses the existing services and requires no paid AI API. The reviewed additive research migration is required before using research routes. Reported AI prices stay unverified and outside basket totals. See [AI setup and research contracts](docs/AI_CONNECTIONS.md) and [migration progress](docs/ai-mcp-migration-plan.md). Stage descriptions below are historical notes, not the current feature inventory.

## Personal-product migration audit

The personal-product redesign retains PostgreSQL. Before proposing legacy-data conversion, run the read-only audit from the API project directory:

```powershell
dotnet run --project myshoppinglist-api.csproj --no-launch-profile -- --audit-personal-products
```

Alternatively, after building, run `dotnet bin/Debug/net10.0/myshoppinglist-api.dll --audit-personal-products` from this directory. The command uses the application's normal configuration, including ignored `appsettings.Local.json` and environment overrides. Check the database and schema names in the JSON report before using its findings. Credentials are not printed.

The command exits without starting the web host, collection workers or retailer transports. It neither creates/migrates the schema nor enables personal mode. Its queries use a PostgreSQL **read-only, repeatable-read transaction**, which is rolled back after the report. It does not require stopping an existing API, although other processes can change the database after the snapshot. Read queries can briefly hold locks needed for a consistent snapshot; avoid concurrent schema maintenance.

The JSON contains aggregate counts only, covering:

- Legacy/private products, retailer mappings and prices, including legacy price history.
- Existing links from lists, Favorites, Essentials, product activities, imports and chosen alternatives. Account-product pairs are potential private-copy candidates, not verified ownership of every attached catalogue value.
- Strict current-price attribution candidates: accepted `PersonalAdd` evidence must agree on account, import/list ownership, product, URLs and original observation date. A `SharedCustomer` contributor ID does not establish personal capture intent. Missing, rejected or inconsistent evidence requires review. Separate counts identify missing account/import links, account/list/product disagreement, URL/date differences and shared-task links, so a failed check is not mistaken for proof that nobody owns the observation.
- Existing private GTIN overlaps and retailer URL/code collisions, plus cross-owner references that require resolution before conversion.

**Legacy price-history rows have an optional observation reference.** The audit counts referenced and unlinked rows separately and distinguishes personal additions from dedicated-worker, shared-customer, server and other observation sources. A matching price or date without a reference does not establish ownership. Shared contributions remain separate even when their contributor account is known.

For personal history, accepted evidence must link an existing account to the same import/list/product and URLs, without a shared-task link or private-parent conflict. The report counts these consistent ownership links independently of timestamp agreement. A timestamp difference requires review; it is not, by itself, proof that the ownership links are invalid. Separate diagnostic counts explain missing links, rejected evidence and account/product/URL disagreements. These are review findings, not authorization to copy or discard history. Existing observation dates remain unchanged. Shared alternative reviews and automatic brand suggestions are also not approved for copying.

The total-history key is now `legacyPriceHistoryRows`. The misleading `legacyPriceHistoryWithoutAttribution` key has been removed. Use `legacyHistoryWithoutObservationReference` for genuinely unlinked history, and the `legacyHistoryWithConsistentPersonalOwnershipLinks` and date-agreement counters to assess linked personal evidence. Diagnostic categories overlap.

The report includes archived, expired and inactive-account references to avoid silently overlooking retained data. Categories may overlap; do not sum reference/conflict counts as distinct rows. The actual copy/retention policy, conflict handling and conversion still require a separate approved plan. No report result authorizes data deletion or feature activation.

Exit code `0` means a report was produced, `1` means configuration/database/schema access failed, and `2` means cancellation through the audit method's cancellation token. Errors omit connection details. Tests in `LegacyProductMigrationAuditTests` use isolated PostgreSQL schemas, fingerprint all table rows before/after, verify database-enforced write rejection, and exercise the command with legacy workers configured on.

## Private-copy conversion — implementation does not deploy itself

The prepared migration is `20261026073219_AddLegacyProductMigrationMaps`. It adds two bookkeeping tables recording each account's original-to-private product and retailer mapping. Unique keys, foreign keys and triggers protect ownership and prevent changing or deleting receipts. Four existing list-item reference constraints become deferrable but remain immediate by default, so a conversion can update parent and child references together inside one transaction. An empty-schema rollback restores the original constraint behaviour; rollback refuses to erase populated receipts.

From the API project directory, preview the conversion without deploying that migration:

```powershell
dotnet run --project myshoppinglist-api.csproj --no-launch-profile -- --plan-personal-product-migration
```

This command is **read-only** and exits without starting the web host or workers. It works with the existing schema. `schemaReady: false` is expected before deployment; exit code `0` only means the preview found no conflicts. Exit code `3` reports conflicts, and `1` reports invalid arguments or database/schema access failure. Adding `--apply` or combining preview with the separate apply command is rejected.

The preview gives aggregate copy/reference counts and a SHA-256 plan hash without displaying account identities, product details or credentials. The hash covers the source data and schema readiness. Data or schema changes require a fresh preview. The initial application-database preview found 39 account-product copies, 59 retailer copies, 7 current prices and 7 history rows; those numbers are a snapshot, not hard-coded migration targets.

The conversion rules are:

- Copy only products already linked to an account through retained lists, preferences, activities, valid import references or deliberately chosen alternatives. Retain inactive/expired-account data without reactivating accounts or changing list expiry/archive state.
- Keep all original legacy products, mappings, prices and history. Remap account-owned references while preserving list/item IDs, quantities, notes, purchase/hidden states, preference selections, activity dates and existing job states. Retired queue payloads, shared alternative reviews and automatic suggestions stay archived; no collection work is started or resumed.
- Copy a current price or history row only when accepted `PersonalAdd` evidence agrees on account, import/list, product and URLs, with no shared-task link. Shared-customer contributions, server/worker data and ambiguous or unlinked observations are not private price sources.
- Preserve original `CheckedDate`, observation `CollectedAt`, source type, currency, price scope, location and other offer fields exactly. Differing timestamps remain different; copied prices are never refreshed or relabelled as today's price. Conversion receipts have their own preparation timestamp.
- Fail on ownership conflicts, unknown product-reference tables, duplicate remapping targets, existing private identity/URL/code overlaps or incomplete receipts. Do not silently merge products or overwrite existing private captures.
- Chosen alternatives keep their saved identity and quantity, but need review before entering totals if qualifying private evidence is unavailable. Shared approval is not promoted to private approval. Users can still undo a saved choice. The initial application preview contained no chosen substitutions.
- Commit copies, receipts and reference updates atomically. Reruns use the receipts to avoid duplicates or replaying old prices over later edits. Reintroduced legacy references require a fresh preview and can be relinked without recopying existing data.

`LegacyProductMigrationService.RehearseAsync` remains **rehearsal-only**. It refuses schemas outside the `codex_migration_` prefix and refuses search paths with fallbacks. The separate `ApplyAsync` method requires the connected database and schema to match the explicit target, an explicit single-schema search path, and the current reviewed preview hash. The tests create unique, isolated schemas and apply the real migrations there; they never apply this migration or conversion to `public`. Locks affect only the selected schema. Deliberately injected failures verify rollback of all copied rows, receipts and reference changes. PostgreSQL sequences can advance after a rolled-back transaction, which is another reason never to rehearse against live data.

Live deployment, conversion and personal-mode activation still require a separate approved procedure: verified backup/recovery, a maintenance window with application writers stopped, schema deployment, a fresh preview and review, an explicitly approved executor, integrity checks, then controlled activation. The preparation does not change application settings or deploy itself. After conversion, do not remove the bookkeeping migration or its receipts to force a downgrade.

### Apply command and live-operation procedure

Implementing or committing this command does not authorize executing it against the application database. Follow these steps in order after approval for the live operation:

1. Confirm the configured server, database and target schema. Take a complete PostgreSQL backup, verify it can be restored to a separate database, and retain the backup securely. Record its identity and the restore-check result outside the application. This command does not create or validate backups.
2. Stop all application/extension writers and collection workers for the maintenance window. Ensure they cannot automatically restart. Do not depend on the command's table locks as a persistent maintenance mode.
3. Deploy the approved EF bookkeeping migration to the confirmed target. Do not run conversion on an outdated or partially deployed schema. Deployment is a separate operation; the apply command never calls EF migration APIs.
4. Run the read-only preview using the same connection and an explicit `Search Path` naming only the target schema. Confirm database/schema, `schemaReady: true`, empty conflicts, counts and retention policy; review the newly generated `planHash`. A preview from before schema deployment or later data changes is stale.
5. After approving that preview, run the separate command below from the API directory with the actual reviewed values. The configured connection supplies the server and database; `--database` confirms the database name and cannot redirect the connection. `--schema` selects exactly one quoted schema, replacing any configured fallback search path. Both acknowledgements are required operator declarations, not automatic proof that the operational steps occurred.

```powershell
dotnet run --project myshoppinglist-api.csproj --no-launch-profile -- --apply-personal-product-migration --database '<reviewed database>' --schema '<reviewed schema>' --plan-hash '<fresh reviewed 64-character hash>' --backup-verified --writers-stopped
```

The command exits without starting the API, collection services or transports. It takes a serializable transaction and locks the reviewed tables against writers before recalculating the preview. Lock acquisition times out after five seconds instead of waiting indefinitely. Wrong targets, stale hashes, conflicts and missing schema guards stop conversion. No automatic retry runs.

Before committing, conversion checks the planned reference-change count, absence of remaining candidate references/conflicts, every mapped scalar in original and copied rows, and fingerprints of untouched accounts, lists, observations, shared suggestions and archived queue payloads. Only the planned product/retailer references and new copies/receipts may differ. Unexpected database-side changes roll back the transaction. This validates stored data; it does not replace testing the user interface after activation.

6. Inspect the aggregate JSON result and run another read-only preview plus integrity checks. A completed conversion should have no remaining candidate references or conflicts. Review retained inactive/expired records and private-price attribution. A rerun requires the **new current hash**, even when it will do nothing; receipts preserve later edits and prevent duplication. Keep writers stopped until validation and the separately approved activation are ready.
7. Enable personal mode only through its separately approved configuration/deployment change, then validate authenticated extension capture, private reads, lists, Favorites, Essentials and comparisons before reopening normal access. Conversion itself never changes feature flags or account/list states.

Apply exits with `0` after a successful validated commit or a validated no-op, `1` on failure, and `2` on cancellation through its method token. Errors omit database credentials and product/account details. A connection failure during commit or output can leave completion unconfirmed: inspect receipts and obtain a fresh preview before deciding whether to retry. Never assume an error proves that nothing committed. Recovery after a committed conversion requires an approved backup restore or explicit forward repair; do not delete receipts or force a downgrade.

## Local setup

### Local personal-mode activation

The local `MyShoppingList.public` conversion has been completed: 39 account-owned products, 59 retailer mappings, 7 current prices and 7 history rows were copied, with 231 reference updates. Original legacy records were retained. The completed conversion reported no remaining candidates or conflicts, and independent row-hash and ownership checks passed. This describes the local rollout, not automatic deployment to other databases.

The approved local configuration in ignored `appsettings.Local.json` enables `UserExtension:PersonalCapturesEnabled` and explicitly sets `ProductImport:Enabled` and `PriceRefresh:Enabled` to `false`, preserving the existing connection string and extension allowlist. Restart the API to load it. The committed defaults remain unchanged; other installations require their own migration and activation approval. Do not disable personal mode to roll back a converted database: legacy reads will not represent the new private catalogue. Keep collection workers disabled while investigating problems.

The separate frontend `playwright.personal.config.ts` runs the unpacked Chromium extension, real API and website against an isolated `codex_activation_` PostgreSQL schema. It uses ports 5392 (test API) and 3001 (website), refuses occupied ports, never stops another server, and verifies that the application's `public` tables remain unchanged. Supply `MYSHOPPINGLIST_TEST_CONNECTION` plus matching `PGHOST`, `PGPORT`, `PGUSER`, `PGPASSWORD` and `PGDATABASE` privately in the process environment; `PSQL_PATH` and `MYSHOPPINGLIST_API_PROJECT` optionally select the installed tools/project. Build the API first, then run `node node_modules/@playwright/test/cli.js test --config playwright.personal.config.ts` from the frontend directory. No credentials belong in Git or command arguments.

The journey opens a fresh Chromium window to exercise native toolbar/side-panel focus. It uses controlled retailer HTML fixtures and disposable accounts, including different prices for two owners. It exercises actual extension toolbar intent, preview/cancel/save, website lists and comparisons, Favorites, Essentials, mobile list editing and account switching. This journey passed during local activation, including verification that no collection tasks were created and public data stayed unchanged. It does not establish that live supermarket pages currently extract correctly. Verify installed Chrome and real retailer pages separately before treating the local extension as a published release.

Requires .NET SDK 10, EF CLI 10.0.11, and PostgreSQL. The database name is exactly `MyShoppingList` (case-sensitive). Supply `ConnectionStrings__MyShoppingList` through the environment or an ignored `appsettings.Local.json`:

```json
{
  "ConnectionStrings": {
    "MyShoppingList": "Host=localhost;Port=5432;Database=MyShoppingList;Username=YOUR_USER;Password=YOUR_PASSWORD"
  }
}
```

Do not commit credentials. The local configuration is loaded before environment overrides. The runtime does not create or migrate databases automatically.

```powershell
dotnet restore myshoppinglist-api.slnx
dotnet ef database update --project myshoppinglist-api.csproj
dotnet run --project myshoppinglist-api.csproj --launch-profile http
```

EF creates the named database if absent when the configured PostgreSQL role has permission. The API listens on `http://localhost:5392`; development Swagger is at `/swagger`. The API exposes liveness, trial/session endpoints, and product-import submission/status. General shopping-list management is not implemented yet.

## Database design

- Shared `Products`, `Shops`, `ShopLocations`, and `ShopProducts` contain catalogue data, independent of account ownership. All five initial shops are seeded; a shop record does not mean a provider is implemented.
- `ShoppingListProducts` references a canonical product, with one row per list/product. Repeat source imports return the existing item without changing its quantity, notes, purchased state, or hidden state.
- Current prices are unique by retailer mapping, optional location, scope, and currency. Separate filtered indexes enforce uniqueness when location is NULL. History preserves currency, promotion details, source, and check time. Amounts use `numeric(18,4)`; timestamps use PostgreSQL `timestamp with time zone` and must be supplied in UTC.
- GTIN is indexed but not unique. Deterministic canonical resolution serialises catalogue writes and rejects ambiguous or contradictory identity data.
- Registered users require credentials; registration/login and active trial conversion are implemented in Stage 8A. Trial accounts have no passwords and require expiry. Sessions store token hashes only.
- `ProductImportJobs` persists quantity, ownership, URL, progress, retry scheduling, and claim lease information. Composite foreign keys enforce matching list ownership and resulting list-item identity.
- `ProductImportRetailerResults` preserves per-shop progress and failures even without a mapping or price. Each job has at most one result per shop.

## Background processing contract

The database is the durable queue. `ProductImportWorker` claims a queued job atomically, assigning a fresh `ClaimToken` and lease with its status transition. `Status` and `ClaimToken` are EF concurrency tokens; stale writes fail instead of silently overwriting a newer claim. Lease renewal and recovery also use guarded writes. Child-result and catalogue writes are fenced inside a transaction that verifies the current claim; a parent concurrency token alone cannot protect child-table writes.

The worker rechecks account/list access and expiry before extraction and persistence, uses the safe outbound transport, and commits source results before running comparisons. Processing and lease renewal use separate scopes/contexts. Each comparison uses its own scope and saves results incrementally. The status endpoint and frontend polling expose partial results at approximately two-second intervals.

Source persistence now validates price-location ownership, normalises GTIN, preserves retry idempotency, and samples price history. Authentication will handle email normalisation. Business operations are not exposed yet.

## Retailer-provider contracts and URL validation

`IShopProductProvider` exposes cancellable extraction, search, and offer operations. Its models preserve original retailer text and optional metadata. Search candidates are not automatically exact matches; the later deterministic matching service makes that decision. An offer records its currency, location, price scope, provenance, and check timestamp separately from product identity.

Operations return a typed success or failure. Temporary timeout, network, rate-limit, and server failures are retryable; access restrictions, unsupported retailers, missing products, and parsing failures are not automatically retried. Failure status distinguishes unavailable data from a product not found. A successful search with no candidates means the search completed normally; an unsuccessful search must return a failure. Source extraction can succeed while its optional offer carries a price-retrieval failure. A null offer means no offer check was performed. Expected provider failures use these results; shutdown/request cancellation must propagate through the supplied token rather than being converted into a retailer failure. Providers must validate extracted values (including positive pack sizes, nonnegative prices, and matching location retailer) before returning success.

The registry knows the five seeded retailer codes and explicitly approved root/www hosts. Coles and Woolworths have automated providers. ALDI supports explicitly initiated extension imports (`ExtensionOnly`), with no automated provider, ALDI search tasks or shared collection. IGA and Foodland remain known but unimplemented. Duplicate codes, conflicting hosts, and providers without a retailer definition fail configuration. The registry is scoped so providers can depend on scoped services. The separate immutable `RetailerCatalog` supplies host policy without resolving provider instances, avoiding circular dependencies with the HTTP client.

### ALDI extension imports

Extension version 0.5.0 supports ALDI product pages. The reader submits bounded main-product JSON-LD and heading/canonical-URL evidence; the API validates these against the full ALDI product ID, retaining leading zeroes. Identity can be saved without a usable price. Invalid currencies, conditional prices, expired/future offers and ambiguous identities are rejected or shown as price unavailable. ALDI prices have unknown scope unless a verified store context is available; no national-price claim is made.

ALDI additions use the existing personal-import endpoint, owned lists, quantity validation, request deduplication and product-history persistence. Website-only ALDI URL submissions return `extension_required`. The source product is saved before comparisons; selected Coles and Woolworths comparisons run sequentially, and failure at one retailer does not discard the source or prevent the other check. Retry resets failed comparison results while retaining completed ones. The ALDI source result is never overwritten with an unsupported-comparison status.

ALDI is read in the original, explicitly opened Add tab. Shared tasks and automatic ALDI searches/refreshes remain disabled; reload a stale ALDI page yourself before retrying. ALDI's published site terms restrict scripted access and content reuse; extension support does not establish permission from ALDI. No access restriction or CAPTCHA is bypassed. See https://www.aldi.com.au/legal-notice. Reload the extension to accept its ALDI host permissions and restart the API to load the new parser. No new database migration is required for ALDI support.

`ProductUrlValidator.Validate` accepts HTTPS on port 443, requires an exact approved hostname, and rejects embedded credentials, literal IP addresses, malformed inputs, internal/unknown hosts, and ambiguous authorities. Fragments are removed while path and query semantics are preserved. It now validates host policy independently of provider availability; callers use the registry's `IsImplemented` to decide whether an operation is supported. An allowed hostname does not imply extraction/search capabilities.

Validation alone does not fetch a page or resolve DNS. `SafeRetailerConnection` checks **all** DNS results using the IPv4/IPv6 destination policy, rejects empty or unsafe results, then connects using a checked numeric endpoint. Normal TLS certificate and hostname verification remains enabled. `RetailerHttpClient` uses `IHttpClientFactory`, forbids automatic redirects, and revalidates every redirect within the same retailer. Proxy routing and cookies are disabled to keep destination checks and anonymous pricing explicit. Connections are pooled briefly; a new connection repeats DNS validation. The client limits the full operation to 20 seconds, the decompressed body to 2 MiB, redirects to three, and response headers to 32 KiB. The `RetailerHttp` settings configure time, body size, and redirects with startup validation. No caller authentication headers or cookies are forwarded.

References: [Microsoft URI hostname handling](https://learn.microsoft.com/en-us/dotnet/api/system.uri.idnhost?view=net-10.0), [IANA IPv4 special-purpose registry](https://www.iana.org/assignments/iana-ipv4-special-registry/), and [IANA IPv6 special-purpose registry](https://www.iana.org/assignments/iana-ipv6-special-registry/).

## Coles extraction (Stage 3A)

The public [Coles product page for code 1849307](https://www.coles.com.au/product/coca-cola-classic-soft-drink-multipack-cans-375ml-10-pack-1849307) was inspected on 2026-09-19. It returned both schema.org Product JSON-LD and `__NEXT_DATA__.props.pageProps.product`. The parser selects by product ID and checks URL/sku consistency; it never treats a recommended product or another pack size as the requested item. Embedded fields supplement JSON-LD or provide a fallback. A reduced fixture documents the exact observed structures without retaining account/session state.

HTML is parsed with AngleSharp 1.8.2, without script execution or external resource loading. GTIN checksums are validated. Missing optional metadata remains null; contradictory GTIN or pack information is left unresolved. The observed title said 10 Pack while its description also mentioned 24 cans, so this fixture intentionally has unknown pack quantity. Conflicting source prices produce an explicit offer failure while preserving the identified product. A multibuy reward is never substituted for the single-pack price; its wording is retained separately.

Prices from anonymous pages have `PriceScope.Unknown` and no claimed user store. They are observed page prices, not national prices or a verified local-store quote. Requested location-specific offers return `NotSupported` for now. A later savings service must determine eligibility for these unverified-location prices. Missing prices return an offer-level parsing failure, not a fabricated zero or a claim that the product is not sold. HTTP 403/access-restriction pages return nonretryable access failures; source extraction has no browser fallback. Stage 6A separately adds browser-rendered searches, with live-access limitations documented below. This stage writes no products, prices, or jobs to the database and exposes no new public endpoint.

The implementation uses [SocketsHttpHandler.ConnectCallback](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.socketshttphandler.connectcallback?view=net-10.0) for checked-address connections and the pinned [AngleSharp package](https://www.nuget.org/packages/AngleSharp/1.8.2) for parsing.

## Source persistence (Stage 3B)

`SourceProductPersistenceService.SaveAsync` accepts an extracted source product plus a processing job ID, account ID, and current claim token. It requires a fresh or cleared scoped DbContext. It checks ownership, account/trial eligibility, list availability, and the unexpired claim before writing, then checks eligibility again before committing. Products, retailer mappings, current prices/history, list items, and the source retailer result are saved atomically. Invalid offers and identity conflicts roll back the operation. An explicit offer-retrieval failure still preserves the identified product and records the failure. The job advances to `CheckingRetailers`; this service does not claim or complete jobs.

Valid GTINs are checksum-checked and padded to 14 digits for comparison. Existing retailer mappings are reused only without identity contradictions. New canonical matches require an equal GTIN, brand plus manufacturer/model identifier, or complete matching brand/variant/pack metadata with supporting title similarity. Contradictory variants, identifiers, or pack data prevent merging. Title similarity alone is insufficient. Missing metadata stays unresolved and does not erase established values; original retailer text is retained on the mapping.

A transaction-scoped PostgreSQL advisory lock serialises the short catalogue write phase, including separate-context concurrent imports. Retailer HTTP work must happen before entering this phase. Row locks follow catalogue, account, list, then job order; future worker and cleanup writers must preserve that order. Lower-level persistence services require a transaction; use the source service as the orchestration entry point. An existing caller transaction is protected with a savepoint and remains the caller's responsibility to commit.

Prices are validated against their retailer and optional active location. Store-specific prices require a location; anonymous prices retain their supplied scope. Currency and scope remain separate current-price keys. Older observations cannot replace newer prices, and conflicting observations at the same timestamp are rejected. Timestamps are aligned to PostgreSQL microsecond precision so identical retries remain idempotent. History is inserted for an initial observation, a price/promotion change, or an unchanged observation after `Price:HistorySampleHours` (default 24); unchanged refreshes still update the current check time.

No database migration or new public endpoint is added in Stage 3B. The worker supplies an already-claimed job and invokes this service in its own scope.

## Durable source-import worker (Stage 3C)

The hosted worker runs one job at a time per application instance. It uses a PostgreSQL `UPDATE ... RETURNING` statement with a `FOR UPDATE SKIP LOCKED` candidate to claim one eligible queued job. Competing instances cannot claim the same row. Claiming, renewal, and recovery lock only job rows and never acquire catalogue/account/list locks afterwards. Source persistence and completion retain the catalogue → account → list → job lock order. No transaction spans a retailer request.

`ProductImport` settings are validated at startup:

| Setting | Default | Purpose |
| --- | --- | --- |
| `Enabled` | `true` | Enable the hosted worker; set `ProductImport__Enabled=false` to disable it. |
| `PollSeconds` | `1` | Idle queue polling interval. |
| `MaxAttempts` | `3` | Maximum claims, including recovered attempts. |
| `LeaseSeconds` | `600` | Time before an unrenewed claim expires. |
| `RenewalSeconds` | `30` | Renewal interval; must be less than half the lease duration. |
| `RetryDelaySeconds` | `30` | Initial retry delay, doubled on later attempts. |

Transient source-provider failures are requeued with a persisted retry date. Provider `RetryAfter` can lengthen the delay, capped at one hour. Invalid URLs, unimplemented source providers, removed products, and other nonretryable source failures finish without retry. Unexpected processing exceptions also have bounded retries. Each claim increments `AttemptCount`. Expired processing claims are recovered in batches of up to 100 on each loop; jobs at their attempt limit finish `Failed`, or `Partial` when a source list item already exists. Previously saved products and prices are retained.

Lease renewal runs in an independent scope while extraction is active. A rejected or failed renewal cancels that processing attempt. On shutdown, cancellation reaches the provider and the worker awaits its processing/renewal tasks. An interrupted SQL claim remains recoverable when its lease expires; it is not marked as a successful import. If a restart occurs after source persistence committed, processing resumes finalisation without fetching or adding that source item again.

The original worker stage implemented source extraction only. Stage 6B now checks other active retailers. Unsupported retailers receive `NotSupported`, never `NotFound`. Imports normally finish `Partial` while retailers remain unsupported or unavailable. Source offer failures preserve the identified product and their specific unavailable/failure result. A complete result can be produced when all expected checks have normal outcomes. Completion rechecks the lease, account, and list; an account/list that becomes unavailable before finalisation cancels the job.

The worker processes SQL jobs created by the Stage 4B submission endpoint. Fresh-price reuse and comparison processing are described under Stage 6B below. No new migration is required. Implementation references: [PostgreSQL queue locking](https://www.postgresql.org/docs/14/sql-select.html) and [scoped services in BackgroundService](https://learn.microsoft.com/en-us/dotnet/core/extensions/scoped-service).

## Free accounts and sessions

Account creation is free. All shopping and AI features require a signed-in, active registered account. Public information pages remain available without an account. This supersedes the historical Stage 4A temporary-trial workflow; no new schema migration is needed.

Display names are optional for browser and mobile registration. Omitted, null, empty and whitespace-only names are stored as an empty string; supplied names are trimmed and limited to 200 characters. Authenticated account responses include the account's stored email address. Customer-facing account labels use the display name, then email when the name is blank, then “My account” if neither is available. Valid social-provider names and existing account names are retained. No data migration is required.

### Account settings

The website's existing `/account/security` page is now Account settings. `AccountProfileService` owns profile editing and email verification; endpoints and the Next.js gateway remain thin. All routes below require an active registered account and recheck the authenticated session and owner in the service. Cookie requests retain browser request protection; mobile bearer credentials can use the same API independently of Next.js.

| Endpoint | Behaviour |
| --- | --- |
| `GET /api/account/profile` | Returns the account's name/email, update revision, password/email-delivery capability and current pending email change. Never returns a proof token. |
| `PUT /api/account/profile` | Accepts `expectedAccountId`, `expectedUpdatedDate`, `displayName`. Trims/limits the optional name to 200 characters and rejects control characters or stale revisions. Does not revoke access or alter email/password. |
| `POST /api/account/email/request` | Accepts `expectedAccountId`, `expectedEmail`, `email`, `currentPassword` (nullable for recent provider proof). Requires current-password verification or existing provider reauthentication within five minutes. Queues a protected verification email and returns `202` with the pending profile. Keeps the current email unchanged. |
| `POST /api/account/email/cancel` | Accepts `expectedAccountId`, `pendingEmailId`. Cancels only that owned request, so stale cancellation cannot cancel a newer request. Clears queued proof payloads when delivery has not finished. |
| `POST /api/account/email/complete` | Accepts `expectedAccountId`, `token`. Requires an unexpired, unused proof bound to this account and requesting session. Rechecks address uniqueness under the shared email advisory lock, updates email/verification time and revokes all sessions, AI/OAuth grants/tokens and extension access/tasks. Returns `204`, removing the browser cookie. |

Email-change proofs reuse `ExternalAuthFlows` with a distinct `email_change` purpose and hashed random tokens; delivery reuses the protected outbox's `signin_email`/`security_alert` contracts. Links last 15 minutes, use `/account/security#email=...`, and require an explicit confirmation POST. Requests have a two-minute account cooldown, the existing recovery security rate limit, and the shared email-queue budget. Another request supersedes the previous proof; expiry, cancellation, credential changes, account/session mismatch and replay all prevent completion. The old and new addresses receive fixed security notices on success. Linked provider subjects and provider-reported email facts are retained; accounts are never merged automatically.

The existing `AccountCredentialService.RevokeAccessAsync` is reused before replacing the old email so its recovery queue is cancelled. Reset-token fingerprints additionally bind to the email and verification timestamp; this invalidates old-address proofs even if the password stayed unchanged or the address later changes back. Deploying this security update also invalidates previously issued reset links; request fresh ones. Display-name edits do not invalidate reset links.

Verification is available only with `EmailDelivery:Enabled=true` and a valid existing `AccountRecovery:WebsiteOrigin` (HTTPS in production, exact HTTP loopback allowed in Development). Password recovery itself can remain disabled. No SMTP provider, live delivery, credentials or spending is enabled by this feature. Production keeps existing persistent Data Protection/TLS requirements. If delivery is unavailable, email changes fail clearly while display-name and existing password controls remain usable.

Additive migration `20261122000100_AddAccountEmailChange` only expands the existing flow-purpose constraint. It adds no table/column and changes no existing customer rows. Prepare a fresh backup and review disposable upgrade/rollback/data-fingerprint results before applying it to an application database. Populated rollback refuses to discard email-change history. Startup never applies the migration automatically. The owner-approved local application migration was applied on 22 November 2026 after a fresh backup and restored-copy rehearsal; all 219 existing data tables and 163 sequences across non-system schemas remained unchanged, with only the public migration-history row added (28 to 29 migrations). The backup and verification reports are retained under ignored `.local-backups/account-settings-20261122-104824/`; all older backups remain intact. The API was left stopped for the owner's rebuild/restart. SMTP configuration and production deployment were not changed. Focused backend checks live in `AccountProfileTests` and `AccountProfileMigrationTests`; the frontend's isolated account-settings journey uses production Next.js, a separate API on 5393, disposable PostgreSQL on 55432 and local SMTP.

Observed verification, 22 November 2026: 58 focused backend tests passed with zero skips, including full customer-table fingerprints across upgrade/empty rollback, populated rollback refusal, stale edits, ownership/session binding, proof expiry/cancellation/replay, uniqueness rechecks, concurrent confirmation, social-only proof, revocation and old recovery-link invalidation. The final build has zero warnings/errors. Both real desktop/mobile API/SMTP journeys and 96 production frontend regressions passed. The subsequent local application migration was verified separately against its fresh backup as recorded above. Live provider delivery and the restarted application's HTTP journey remain unverified.

| Endpoint | Behaviour |
| --- | --- |
| `POST /api/auth/register` | Creates a free registered account, permanent initial list and session; returns `201` and an HttpOnly session cookie. No payment details are required. |
| `POST /api/auth/login` | Signs in to an existing registered account. |
| `POST /api/auth/trial` | Retired: returns `410 Gone` with account-required guidance; creates no account, list, session or cookie. |
| `GET /api/auth/me` | Returns the signed-in registered account, available list ID and session expiry. Legacy trial credentials are rejected. |
| `POST /api/auth/logout` | Revokes only the calling session, clears its cookie and returns `204`. |

Sessions use 256 random bits encoded as lowercase hexadecimal; only SHA-256 hashes are stored. Browser credentials are returned only through the host-only, HttpOnly, `SameSite=Lax` cookie, never in JSON. Cookies are Secure in production and HTTPS development. Session expiry, revocation and registered-account activity are checked on each request, without sliding expiry. Auth responses use `Cache-Control: no-store`.

The authentication handler also accepts a valid opaque session bearer token. An explicit invalid Authorization header never falls back to a cookie. Legacy trial records and fields remain for historical compatibility, but cannot authenticate shopping or AI requests.

Browser mutations, including registration and sign-in, require `X-MyShoppingList-Request: 1`. Cross-site fetch metadata and mismatched origins are rejected. Authenticated bearer calls use their existing protection. Registration and sign-in retain separate request limits. Historical trial rate-limit configuration only bounds requests to the retired endpoint and does not enable trials.

```javascript
await fetch('/api/auth/register', {
  method: 'POST', credentials: 'same-origin',
  headers: { 'Content-Type': 'application/json', 'X-MyShoppingList-Request': '1' },
  body: JSON.stringify({ email, password, displayName })
});
const current = await fetch('/api/auth/me', { credentials: 'same-origin' }).then(r => r.json());
```

Expired or legacy cookies can be explicitly cleared by the website before new registration; signing in opens the selected existing account. Neither action silently merges accounts. AI registration/sign-in returns to the pending permission review; registering does not approve an AI connection. Existing free/paid list limits and AI rollout configuration remain unchanged.

## Import submission and polling (Stage 4B)

`POST /api/shopping-lists/{listId}/products/url` requires a valid session and the browser request header described above. Send JSON:

```json
{ "url": "https://www.coles.com.au/product/your-product", "quantity": 2 }
```

Quantity defaults to 1 when omitted and must be a positive integer. Invalid JSON, fractional quantities, invalid URLs, and unimplemented source retailers return `400`. Coles and Woolworths are implemented source providers as of Stage 5B. Submission validates the URL allow-list but does not fetch or resolve retailer DNS; the worker's safe transport validates resolved addresses and redirects when it connects.

The endpoint checks active account/trial and list access, then creates a durable queued job with pending retailer rows. No retailer lookup runs in the request. Success returns `202 Accepted`, `Cache-Control: no-store`, and a `Location` header pointing to the status URL:

```json
{
  "jobId": 123,
  "status": "Queued",
  "quantity": 2,
  "reused": false,
  "statusUrl": "/api/product-import-jobs/123"
}
```

Submissions are serialised using account then list row locks. The same normalised URL on the same list reuses an existing `Queued` or `Processing` job, including a job waiting for retry. The response has `reused: true` and retains that job's original quantity. URL fragments are removed; path and query semantics are retained. Once a job is terminal, a new submission creates a new job. Final list insertion still preserves an existing item's quantity and notes according to Stage 3B. The response's `quantity` is the job's requested quantity, not necessarily the quantity of an already-existing list item.

Missing or other users' lists return `404`; owned archived/expired lists return `409`. Unauthenticated or expired sessions return `401`. Submission is limited per account per application instance to `ProductImport:SubmissionRequestsPerWindow` (20) per `SubmissionWindowSeconds` (60); excess requests return `429` with `Retry-After`. Reused/invalid submissions count toward the limit. Polling does not consume this submission allowance.

`GET /api/product-import-jobs/{jobId}` requires the owner session and returns status/progress, requested quantity, list-item reference, product metadata when saved, and retailer result DTOs. Missing, other users', or unavailable-list jobs return `404`. Responses are not cached and exclude claim tokens, leases, raw provider error messages, and EF entities.

Each retailer retains its own status, match confidence, cache flag, check time, and error code. `prices` is an array of current shared catalogue observations with amount, currency, location ID, price scope, source, promotions, and individual check times. These observations may have been refreshed by another import; they are not an immutable quotation from this job. Different scopes/currencies/locations stay separate; no cheapest-price or local-price claim is inferred. Unavailable, failed, unsupported, and pending results do not surface old prices as successful checks. Products appear after source persistence commits, even while the job remains `Processing`.

Status projections use a PostgreSQL repeatable-read transaction so a poll observes one coherent database snapshot. See [PostgreSQL transaction isolation](https://www.postgresql.org/docs/17/transaction-iso.html). The Stage 5A frontend polls approximately every two seconds and stops on `Completed`, `Partial`, `Failed`, or `Cancelled`, session/access loss, or component disposal.

## Import discovery (Stage 5A)

`GET /api/shopping-lists/{listId}/imports?pageSize=20&beforeId=123` discovers imports after a page refresh. Both query parameters are optional: page size defaults to 20 and must be 1–50; `beforeId` must be positive when supplied. Results are newest ID first. The response contains `items` with `jobId`, `status`, and `createdDate`, plus `nextBeforeId` (null on the last page). Pass that cursor to fetch older imports; fetch individual status endpoints for product/retailer details. New submissions do not shift cursor pages.

Only the active owner can discover an active, unexpired list. Other users' or unavailable lists return `404`; invalid pagination returns `400`; invalid/expired sessions return `401`. Discovery uses a consistent database snapshot and sends `Cache-Control: no-store`. It does not consume the submission rate limit or fetch retailers. No migration is required. The frontend runs separately in `D:/pra/myshoppinglist` on port 3001 and forwards approved requests through its same-origin gateway.

No migration is required. Tests use a controlled fake retailer to verify that submission returns before extraction completes, then exercise the real hosted worker and polling endpoint without contacting retailer websites.

## Verification

```powershell
dotnet test myshoppinglist-api.slnx
dotnet ef migrations has-pending-model-changes --project myshoppinglist-api.csproj
```

Model and matching tests run without a database. Set `MYSHOPPINGLIST_TEST_CONNECTION` to a migrated PostgreSQL test database to also run relational constraints, optimistic concurrency, source persistence, price-history, and worker tests. Most database tests roll back a transaction. Separate-context concurrent-import and worker tests commit uniquely identified fixtures and delete those fixtures during cleanup. Worker tests are serialised and refuse to run with unrelated active import jobs; stop any application worker against the test database first. PostgreSQL identity sequences may advance. Tests never drop or recreate the database. Without the environment variable, database tests are explicitly reported as skipped.

Authentication integration tests use `Microsoft.AspNetCore.Mvc.Testing` 10.0.11 to exercise the real HTTP pipeline with the worker disabled and a controlled clock. They use the test connection, capture the IDs of accounts they create, and delete only those accounts (and cascading session/list records) during cleanup. They cover cookie/bearer authentication, request protection, trial reuse, expiry, revocation, and rate limiting. See [ASP.NET Core integration testing](https://learn.microsoft.com/en-us/aspnet/core/test/integration-tests?view=aspnetcore-10.0).

Parser/HTTP tests are deterministic and do not contact retailers. One separate opt-in test fetches the public Coles page through the safe transport:

```powershell
$env:MYSHOPPINGLIST_LIVE_COLES = '1'
dotnet test myshoppinglist-api.slnx --filter 'FullyQualifiedName~Live_public_page'
Remove-Item Env:MYSHOPPINGLIST_LIVE_COLES
```

This live check can fail when retailer access or page structures change. It must not be used as an always-on CI dependency.

## Woolworths source imports (Stage 5B)

Woolworths product URLs (`https://www.woolworths.com.au/shop/productdetails/{stockcode}/{slug}`) now use the existing safe HTTP transport and durable import worker. Use the current link from the retailer: an outdated slug can return a not-found page even when that stockcode still exists.

The parser reads matching Product JSON-LD and `__NEXT_DATA__.props.pageProps.pdDetails.Product`. It verifies stockcode and GTIN consistency, ignores recommendations, retains missing pack information as unknown, and rejects marketplace products. Conflicting, variable-weight, or member-only prices remain unavailable instead of being presented as unconditional single-pack prices. The observed JSON-LD unit-price label contains package size, so unit prices use the explicit `CupPrice` and `CupMeasure` fields instead. Prices have unknown store scope; anonymous retailer context is not the user's selected store. An explicit AUD currency is required.

The existing matching and persistence services reuse the canonical product for matching GTINs across Coles and Woolworths, subject to contradiction checks. Stage 6A adds search providers, and Stage 6B connects the other-retailer check after source persistence. No database migration is required.

Deterministic fixtures retain only relevant public product fields and exclude reviews, tracking, and unrelated application state. The optional live extraction check is:

```powershell
$env:MYSHOPPINGLIST_LIVE_WOOLWORTHS = '1'
dotnet test myshoppinglist-api.slnx --filter 'FullyQualifiedName~WoolworthsProductProviderTests.Live_public_page'
Remove-Item Env:MYSHOPPINGLIST_LIVE_WOOLWORTHS
```

Live retailer availability and page formats can change independently of this application.

## Retailer search providers (Stage 6A)

Coles and Woolworths now implement `SearchAsync`. A deterministic query retains brand, name, variant and pack terms. Search reads one rendered results page, ranks and deduplicates product links, then verifies at most five candidate product pages using the existing safe HTTP extractors, two reads at a time. Candidates are evidence for the matching service, never assertions of an exact match. A successful empty search needs explicit empty-state evidence; Coles' “best guesses” beneath “No results for” are excluded. Shells, challenges, timeouts and unreadable candidates return typed failures instead of an empty success. Store-specific searches remain unsupported.

Stage 6A provided the search components; Stage 6B below connects them to background import jobs. The existing frontend polls their results. No database migration is required.

The browser service uses Microsoft.Playwright 1.62.0 with isolated, non-persistent headless Chromium sessions. Service workers, websocket connections, downloads, image/media/font requests and non-search navigations are blocked. A per-search loopback SOCKS5 proxy allows only the selected retailer's exact hosts (plus `cdn0.woolworths.media` for Woolworths scripts). Every connection validates all DNS answers and connects to a checked numeric address, retaining normal browser TLS verification. There is no direct-network fallback. Both request interception and the proxy apply because Chromium can make speculative connections before an intercepted request. Login, existing browser profiles, CAPTCHA solving and access-control bypass are not used.

Settings use the `RetailerSearch` configuration section, or environment variables such as `RetailerSearch__TimeoutSeconds`:

| Setting | Default |
|---|---|
| `Enabled` | `true` |
| `BrowserChannel` | unset: Playwright Chromium; set `chrome` to use installed Chrome |
| `TimeoutSeconds` | 45, including search and candidate retrieval |
| `MaximumConcurrentBrowsers` | 2 per application instance |
| `MaximumCandidates` | 5 (maximum 8) |
| `MaximumRequests` | 180 per browser search |
| `MaximumTransferBytes` | 40 MiB across proxy traffic in both directions |

Install the Playwright browser after building, or configure an installed Chrome channel:

```powershell
dotnet build myshoppinglist-api.slnx
pwsh -File bin/Debug/net10.0/playwright.ps1 install chromium --only-shell
# Alternatively, for an existing local Chrome installation:
$env:RetailerSearch__BrowserChannel = 'chrome'
```

The browser dependency is loaded only when search is invoked. Source extraction and known-mapping refreshes use safe HTTP; an import can now launch the browser when its other-retailer comparison needs search. See the official [Playwright network documentation](https://playwright.dev/dotnet/docs/network) and [browser contexts](https://playwright.dev/dotnet/docs/api/class-browsercontext).

Controlled rendering tests use Playwright Chromium, mocked documents and a rejecting fake DNS resolver; they contact no retailers. Set `MYSHOPPINGLIST_TEST_BROWSER_CHANNEL=chrome` to test an existing Chrome installation instead:

```powershell
$env:MYSHOPPINGLIST_BROWSER_TESTS = '1'
dotnet test myshoppinglist-api.slnx --filter 'FullyQualifiedName~Controlled_browser'
Remove-Item Env:MYSHOPPINGLIST_BROWSER_TESTS
```

Separate opt-in live tests require retailer access and installed Chrome:

```powershell
$env:MYSHOPPINGLIST_LIVE_SEARCH = '1'
dotnet test myshoppinglist-api.slnx --filter 'FullyQualifiedName~Live_search_renders'
Remove-Item Env:MYSHOPPINGLIST_LIVE_SEARCH
```

**Live verification limitation, 2026-09-20:** Woolworths returned HTTP access restriction in the isolated browser; Coles timed out. Both sites displayed results in an ordinary browser session, which does not establish that the server's isolated browser can access them. Live search success is therefore not verified. These failures remain visible as unavailable outcomes; do not advertise reliable automatic comparison on the strength of fixture tests. Source URL importing remains independently implemented.

## Background retailer comparisons (Stage 6B)

After the source transaction commits, `RetailerComparisonService` checks each other active retailer sequentially in a separate dependency scope. Each result is persisted immediately through `RetailerComparisonPersistenceService`; no database transaction or catalogue lock spans network work. A restart with a saved source resumes comparisons without importing the source or incrementing the list quantity again. Completed retailer results are preserved.

The lookup order is:

1. Reuse one active exact mapping when all its stored observations are sufficiently fresh. `ProductImport:ComparisonFreshHours` defaults to 6 (configurable from 1 to 168 hours; environment variable `ProductImport__ComparisonFreshHours`). Cache reuse requires AUD, no store location, an anonymous/online/national scope, no future check time, and no expired or future promotion. Mixed stale/store/currency observations prevent cache reuse because the existing status API exposes all observations for a mapping. Cache results retain their original check time and set `IsFromCache`; they create no price history.
2. Refresh an existing exact mapping through its known product URL using the safe source extractor, and verify the returned identity and retailer product code. Multiple existing exact mappings are treated as ambiguous.
3. When there is no exact mapping, search and apply the existing deterministic matching rules to the bounded candidate set. Persist only a unique exact match. Multiple exact candidates fail explicitly; a likely candidate reports `Likely` without linking it to the canonical product or exposing its price. `NotFound` with `no_verified_match_in_candidates` means no match among the checked candidates, not proof that the entire retailer catalogue lacks the product.

Persistence checks the current canonical identity again under the catalogue lock. It refuses to move another canonical product's mapping, rolls back invalid offers, preserves current-price/history rules, and checks ownership, trial/list eligibility and the current unexpired job lease both before writing and before commit. Anonymous prices keep `PriceScope.Unknown`; no local-store or cheapest-price claim is added.

Timeouts, network errors, rate limiting and server errors retain a `Pending` retailer result and requeue the job with the existing bounded backoff, retry-after handling and attempt limit. Finished retailers are skipped on retry. Once attempts are exhausted, failures become terminal unavailable results. Access restrictions are terminal without retry. Unsupported retailers remain `NotSupported`; source products survive these failures. Recovery of an exhausted claim changes unfinished retailer results to `CheckFailed` with `comparison_interrupted`, preventing permanently running retailer cards.

The existing status API and frontend polling expose comparison results without frontend or schema changes. Shared catalogue prices remain observations with individual scope, currency and check times, rather than immutable job quotations. This integration does not resolve the Stage 6A live-access limitation. Database/provider tests use controlled providers; controlled browser tests use local fixtures. Live retailer checks remain separately opt-in.

## Shopping-list items and editing (Stage 7A)

These authenticated endpoints expose actual `ShoppingListProduct` records, rather than import-history cards. Multiple imports of the same canonical product in a list return one editable item. No schema migration is required. Frontend controls and gateway routes for list editing are a subsequent stage.

`GET /api/shopping-lists/{listId}/items` returns `{ items, nextBeforeId }`. Each item includes its ID, shopping-list ID, product identity/pack metadata, quantity, notes, purchased/hidden state, purchase date, preferred shop ID and added/updated timestamps. Prices and import-job details are not included in this endpoint. Optional query parameters:

| Parameter | Default | Behaviour |
|---|---|---|
| `pageSize` | 20 | 1–50 items |
| `beforeId` | omitted | Positive item ID; returns older IDs in descending order |
| `includeHidden` | false | Include hidden items when true |
| `includePurchased` | true | Exclude purchased items when false |

Deleted canonical products are excluded. Invalid pagination returns 400; missing, other-owner, archived or expired lists return 404. Responses are `Cache-Control: no-store`. Reads use one repeatable-read snapshot and recheck account/list time expiry before returning it.

`PUT /api/shopping-lists/{listId}/items/{itemId}` replaces all four editable fields. All five JSON properties below are required; send `notes: null` to clear notes. Copy `expectedUpdatedDate` exactly from the item's `updatedDate` (UTC `Z` timestamp):

```json
{
  "quantity": 3,
  "notes": "Keep one in the pantry",
  "isPurchased": true,
  "isHidden": false,
  "expectedUpdatedDate": "2026-09-20T00:00:00.123456Z"
}
```

Quantity must be a positive 32-bit integer and notes are limited to 4000 characters. Marking purchased sets `purchasedDate`; editing an already-purchased item preserves that date; unmarking clears it. Hiding preserves the item and does not change its purchased state. Product identity, preferred shop and added date are not editable through this request. Import quantities remain historical; subsequent imports preserve the edited list quantity, notes, purchase state and hidden state.

Successful edits return 200 with the updated item. Invalid/missing fields return 400. A stale `expectedUpdatedDate` returns 409; reload the item and reconcile the edit before resubmitting. No-op edits with the current version preserve timestamps. Changed items receive a strictly increasing timestamp at PostgreSQL microsecond precision, even for rapid edits. A successful request retried with its previous timestamp receives 409 rather than overwriting another update.

Writes lock account, list and item in that order, compatible with source persistence, and recheck eligibility before committing. Concurrent edits with the same timestamp have one winner. Missing items, items from another list, unavailable lists and deleted products return 404 without modification. Expired/invalid sessions are rejected by authentication with 401. Cookie-authenticated writes require the existing `X-MyShoppingList-Request: 1` header and same-origin request checks; failed browser protection returns 403. There is no delete endpoint.

Tests cover pagination/filtering, purchase-date transitions, clearing notes, validation, ownership/expiry, stale concurrent edits, rollback when a trial expires before commit, import retry preservation, real endpoint authentication and browser request protection. Tests use disposable fixture data in the configured `MyShoppingList` database and make no live retailer requests.

## Registered accounts and trial conversion (Stage 8A)

`POST /api/auth/register` accepts `{ "email": "shopper@example.com", "password": "A long unique passphrase 123!", "displayName": "Shopper" }`. With no session it creates a permanent account and shopping list. With a valid active trial session it converts that same account, preserves list IDs, items, quantity, notes, purchased/hidden state and import jobs, and removes expiry from its available lists. Conversion revokes all previous trial sessions and issues a new registered session atomically. Expired or revoked trials cannot be recovered. Concurrent registrations for the same email or conversions of the same trial have only one winner.

Email addresses are trimmed and lowercased, limited to 320 characters, and must have a valid address with a dotted domain. Display names are trimmed, required, and limited to 200 characters. Passwords are not trimmed and must contain 8–1024 characters by default, including at least one digit (0–9), one lowercase letter (a–z), one uppercase letter (A–Z), and one punctuation or symbol character (for example !, @ or #). Whitespace does not count as a special character. These requirements apply to registration; existing passwords remain valid for login. New passwords use randomly salted, versioned PBKDF2-SHA256 hashes with 600,000 iterations and constant-time verification, following the [OWASP password storage guidance](https://cheatsheetseries.owasp.org/cheatsheets/Password_Storage_Cheat_Sheet.html). Passwords and raw session tokens are never returned in response JSON.

Registration returns 201 with the existing `CurrentSessionResponse` shape (`account`, `shoppingListId`, `sessionExpiresDate`) and an HttpOnly, SameSite=Lax session cookie, Secure on HTTPS or outside Development. Invalid fields return 400, an unavailable supplied session returns 401, and duplicate email or already-registered session returns 409. A stale session cookie deliberately blocks registration instead of silently losing the trial: the frontend must explicitly clear its expired session cookie before requesting a fresh account. Starting a new trial is also possible through the existing endpoint.

`POST /api/auth/login` accepts `{ "email": "shopper@example.com", "password": "A long unique passphrase 123!" }` and returns 200 with the same session response and cookie. Unknown accounts, incorrect passwords and inactive accounts share a generic 401 response. Login can replace an expired browser cookie, but an explicitly invalid Authorization header is rejected. Logging into an existing account does not merge or convert a current trial list. Other registered sessions remain valid; logout revokes only the current session. `/api/auth/me` continues to work for both account types.

Both endpoints require the existing browser request protection header and same-origin checks (403 on failure); authenticated bearer requests retain their existing exemption. Responses are not cached. Separate per-IP, in-memory fixed-window limits reject excess requests with 429 and `Retry-After`, before password hashing. These limits reset on process restart and are not shared between instances. Behind the Next.js gateway, requests currently share the proxy's IP; deployment-specific trusted-proxy handling and distributed abuse controls remain future work.

Configuration under `Auth` (environment variables use `Auth__`):

| Setting | Default | Allowed range |
|---|---|---|
| `RegisteredSessionDays` | 30 | 1–90 |
| `MinimumPasswordLength` | 8 | 8–128 |
| `RegistrationRequestsPerWindow` | 5 | 1–100 |
| `RegistrationWindowSeconds` | 3600 | 1–86400 |
| `SignInRequestsPerWindow` | 20 | 1–100 |
| `SignInWindowSeconds` | 900 | 1–86400 |

This stage uses the existing database schema; no migration is required. Tests cover hashing, validation, concurrent registration/conversion, preservation of edited trial data, expiry rollback, session rotation, login, browser protection and rate limits. Frontend registration/login controls and gateway routes belong to Stage 8B. Email ownership verification, password reset/change and account recovery are not implemented in this stage.

## Coles extension queue (current implementation)

Coles source imports and comparisons now use the shared catalogue and the Chrome extension in `D:\pra\myshoppinglist\extensions\coles-worker`. The backend no longer fetches Coles product/search pages or starts a Coles browser. Woolworths retains its existing provider and guarded browser search. This section supersedes the earlier Coles transport and six-hour cache descriptions above.

Freshness for Coles and Woolworths starts at the latest Wednesday 00:00 Australia/Adelaide, including daylight saving. Source imports consult exact active catalogue mappings first. Cache reuse requires current AUD anonymous observations, no expired/future promotion, and no future check timestamp. Other retailers retain the configured comparison freshness interval.

`20260926000100_AddColesExtensionTasks` adds a durable queue with unique product/search keys. The server returns the full eligible waiting list and retained failures. Workers claim one task at a time with a three-minute lease. Successful product evidence is parsed and saved with the completion record in one transaction; only then does the task leave the waiting list. Search tasks produce at most five candidate URLs, each queued for product validation. Server matching rules select exact comparisons. Results are idempotent for the same claim and submission; stale claims cannot overwrite newer assignments.

Unclaimed tasks do not consume attempts. Imports awaiting the extension release their job claims and resume after 30 seconds without using their normal retry budget. Other retailer comparisons continue before the import is deferred. Temporary read/network failures and lost leases have a maximum of three attempts; access restrictions/invalid extraction are terminal. Failed tasks remain available for explicit retry. Retrying resets the queue task and requeues associated failed/partial imports. Completed tasks are retained for idempotency and refreshed after the next catalogue boundary. New unavailable product observations remove older anonymous current-price rows while retaining price history.

Configure a random secret of at least 32 characters through `ColesExtension__WorkerKey`; the default empty value disables worker access. This credential authorizes only worker endpoints, not account/list endpoints. Use the same key in the extension popup and choose Start worker. The extension uses `http://localhost:5392` and polls every 30 seconds. See the extension README for startup, reload and retry instructions. Do not store the worker key in source control. Remote workers require an HTTPS deployment configuration in a later change.

Worker routes (Bearer worker key required; responses are not cached):

- `GET /api/coles-worker/tasks`: full eligible waiting list plus failed tasks.
- `POST /api/coles-worker/tasks/{id}/claim`: `{ "workerId": "stable-worker-id" }`; returns one task and claim token, or 409 if unavailable.
- `POST /api/coles-worker/tasks/{id}/result`: worker ID, claim token, requested URL, success flag and structured evidence or bounded search links. Valid results return `{ "saved": true }`; stale/conflicting claims return 409 and invalid evidence returns 400.
- `POST /api/coles-worker/tasks/{id}/retry`: explicitly retry a failed task.

The extension persists outgoing submissions until acknowledged, reuses one owned tab and processes tasks sequentially. Chrome must remain running; sleeping/offline computers delay processing. It never uploads full HTML, cookies or account state. Browser-observed prices retain unknown store scope.

## Native Android/iOS sessions

The Expo application uses `POST /api/auth/mobile/login` with `{ email, password, device }` and `POST /api/auth/mobile/register` with `{ email, password, displayName, device }`. Both require the existing `X-MyShoppingList-Request: 1` header, retain browser-origin checks and share the existing login/registration rate limits. They return `{ account, shoppingListId, sessionExpiresDate, token }` with `Cache-Control: no-store` and no session cookie. Keep the token in platform-secure storage and use `Authorization: Bearer <token>` for the existing shopping, `/api/auth/me`, and `/api/auth/logout` endpoints. Website cookie responses remain unchanged.

Device metadata is stored on the existing `UserSessions` row. `device` requires `platform` (`android` or `ios`) and `deviceType` (`phone`, `tablet`, `desktop`, `tv`, or `unknown`). Optional fields are `deviceModel`, `osVersion`, `appVersion`, `userAgent`, `latitude`, `longitude`, `locationAccuracy` (metres) and `locationCapturedDate` (UTC). Coordinates must be supplied as a pair and pass range validation. These values are client-reported metadata, not trusted proof of device identity or location. Last-seen time is refreshed when a valid session calls `/auth/me`; it is not a record of every shopping action.

The mobile UI requests location only after the user opts in at login/registration. Denied/unavailable location is omitted and does not block authentication. No background location collection or analytics table is introduced.

Migration `20260928112541_AddSessionDeviceTracking` adds nullable columns to `UserSessions` and coordinate constraints. It is prepared but not automatically applied. Back up and review the target database before applying with the normal `dotnet ef database update` workflow. Until it is applied, the updated API model is incompatible with the old database schema. Existing sessions remain valid after migration and have null device metadata; new browser sessions share the table but do not supply native metadata.

## Product history, Favorites and Essentials

Free and paid registered accounts can use `/products/history`, `/favorites` and `/essentials` in the website. Product history is separate from the paid archived-list history. It records successfully added products, with filters for products previously marked purchased and those not marked purchased. Purchase undo updates the originating activity. Product history is not a receipt or a record of historical purchase prices.

Favorite and Essential are independent account-owned flags. Their badges are available on planning, in-store, archived-history and saved-product cards. Removing a flag does not remove shopping-list items. Essentials are inserted into each newly created list, including automatic default lists, at quantity 1 with blank notes and unchecked purchase state. Changes affect future lists. Deleted catalogue products are excluded. Saved products can also be added to an owned active list at quantity 1; an existing item retains its quantity, notes and purchase state.

`GET /api/account/products` accepts `view=history|favorites|essentials`, `filter=all|purchased|unpurchased`, `search` (at most 100 characters), `offset` and `pageSize` (1–50). It returns the owning account ID, items, total and next offset. Search treats `%` and `_` literally. `GET /api/account/products/preferences?productIds=1,2&expectedAccountId=123` reads up to 50 known products. `PUT /api/account/products/{productId}/preferences` accepts `{ expectedAccountId, kind: "favorite"|"essential", selected }`, changing only the specified flag. `POST /api/shopping-lists/{listId}/products/{productId}` accepts `{ expectedAccountId }` and returns `{ itemId, alreadyOnList }`. Writes use the existing browser protection and rate limit. Unknown or other-account products cannot be enumerated through this API. Trial accounts must register before using the library.

Migration `20261018002609_AddProductLibrary` adds `UserProductPreferences` and `UserProductActivities` and backfills activity from existing retained shopping-list items. Previously deleted items cannot be reconstructed. Deleting a list or item clears the activity's optional item reference and retains product history; deleting an account cascades its private preferences and activity. Import retries reuse the originating activity. List creation, Essentials insertion and activity records commit together under the account lock.

The migration is prepared, not automatically applied. Before running the updated API against an existing database, review and apply it with `dotnet ef database update --configuration Release`, then restart the API. Backend tests named `ProductLibrary` exercise temporary PostgreSQL schemas, including migration upgrade/rollback; the frontend `product-library.spec.ts` covers the user workflows with API fixtures on desktop and mobile.

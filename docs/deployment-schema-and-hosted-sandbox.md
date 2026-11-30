# Release schema and hosted Sandbox — 2026-11-12

## Release contract

Both GitHub release packaging and the Ubuntu manual build export `api/schema/migrations.sql` and `migrations.json` from the compiled EF migration assembly. They travel inside the checksummed API archive. No database is contacted while generating them.

The root-owned release helper, under the deployment lock, verifies that the database migration history is an exact prefix of the release manifest. Unknown migrations, holes and a database newer than the requested release block promotion. If migrations are pending it stops both services, takes and checks a custom PostgreSQL backup of the complete application `public` schema (including its data), encrypts it, applies the idempotent SQL through the restricted `argin_prod_migrator` role over verified TLS, and checks exact migration history before switching `current`. On failure it restarts the current release and rejects deployment. On application health failure only the application is rolled back; the schema is retained.

Future release migrations must remain compatible with the previous application during rollback. Destructive schema changes require a separately planned rollout. An EF migration history check cannot detect arbitrary manual schema drift; compare the physical schema when drift is suspected.

The runtime application keeps `argin_prod_app`, without DDL permissions. The pipeline does not grant its permissions or run uploaded shell scripts as root. SQL executes with database migration privileges, not OS privileges. The client runs as UID/GID 65534 and migration input is prefixed with a random-key restricted-mode command to block psql shell/file meta-commands.

## One-time Ubuntu setup before deploying this change

The current installed helper predates schema migration support. The updated CI and manual command refuse deployment until its capability is `schema-before-promote-v1`; an old helper can no longer silently publish an application without its schema.

1. Commit/review the complete release, including all migration source files. Use that exact clean checkout for installation.
2. Provision `/etc/argintaxpayer/migrations.env`, root-owned mode 0600. Raw `KEY=value` format, without shell quotes or expansion. Keep the dedicated migrator password in this private file, never Git or workflow output:

   ```text
   CONTAINER=argintaxpayer-production-postgres
   PGHOST=127.0.0.1
   PGPORT=5432
   PGDATABASE=argintaxpayer_prod
   PGUSER=argin_prod_migrator
   PGPASSWORD=<existing dedicated migration password>
   PGSSLMODE=verify-full
   PGSSLROOTCERT=<absolute path to the dedicated CA inside the container>
   ```

   The port is 5432 **inside** the container. The helper separately verifies that API configuration targets the dedicated host loopback port 15434. The CA must be a readable **public** certificate outside the private PostgreSQL data directory: the client runs as UID/GID 65534. The psql client must support [restricted mode](https://www.postgresql.org/docs/17/app-psql.html); unsupported clients stop before running migration SQL. Container name and CA path must match the actual deployment, which can differ from older Phase18 examples. Verify migration-role connectivity and privileges before upgrading.
3. Record the existing installed helper SHA256, then run from the clean reviewed checkout:

   ```sh
   sudo sha256sum /usr/local/sbin/argin-taxpayer-release
   sudo bash scripts/phase18-install-deploy-helper.sh --install <full-source-SHA> \
     --replace-helper-sha256 <reviewed-current-helper-SHA256>
   /usr/local/sbin/argin-taxpayer-release --capabilities
   ```

   The installer preserves the previous helper and creates the root-only backup encryption key only if absent. Back up `/etc/argintaxpayer/migration-backup.key` securely: encrypted database backups cannot be recovered without it.
4. Run the normal approved deployment. With the current database baseline, the three pending migrations are applied before the new API/Web become active. Nothing runs against Production during local tests.

The release helper backs up the application `public` schema; unrelated schemas or database-wide role definitions require their own administrative backup. The public CA at `/usr/local/share/argintaxpayer-migration/ca.pem` inside the production container must be provisioned again if that container is recreated.

Encrypted backups reside under `/var/backups/argintaxpayer` (0700). To restore, the operator decrypts a selected backup with `openssl enc -d -aes-256-cbc -pbkdf2 -iter 200000 -pass file:/etc/argintaxpayer/migration-backup.key`, then follows the approved isolated restore process. Never restore over the live database as a routine deploy rollback.

## Sandbox and real Production on one database

`SandboxDatabasePolicy` retains the isolated test database and additionally admits the dedicated prod connection only through the existing `HostedSandboxDeployment` policy: explicit hosted opt-in, approved HTTPS public origin, Sandbox authority origin, dual-authority enablement, exact DB/user/host/port, VerifyFull and dedicated CA. Unknown deployments remain blocked.

The policy is used through legacy Sandbox serial reservation, preparation, arming, send attempts, receipts/failures, inquiries and legal successors. The worker also retains its scoped operation and immutable Sandbox payload/schema checks. Database deployment admission never selects the fiscal environment. Production and Sandbox routing still follows the persisted memory/invoice binding, with their separate key namespaces, serial reservations and authority adapters. No automatic retry or live invoice submission is part of deployment or verification.

## Verification

- A disposable local PostgreSQL instance with database `argintaxpayer_prod`, role `argin_prod_migrator` and TLS applied the prior 83-migration baseline, upgraded to all 86 compiled migrations and successfully replayed the complete idempotent SQL without adding migrations again. Neither live database was changed.
- Focused deployment tests exercise wrong database identity, unknown/holey histories, migration ordering, backup/SQL/verification failures, repeat deployment, manifest validation and versioned build metadata.
- Dual-authority tests cover hosted policy exclusions and persisted operation routing. Provider acceptance still requires an explicitly authorized invoice and actual official inquiry; offline checks do not prove authority acceptance.

Final checks: 1,615 .NET tests passed (55 optional integration/service tests skipped), 746 web tests passed, and focused Python deployment tests passed. TypeScript typecheck passed. Independent read-only code review found two deployment boundary issues; both were corrected and re-reviewed.

## Release migrations on the active restored database

The recovery path admits only the exact migration delta compiled into the reviewed release. The current November 23 release delta is:

- `20261123100000_AddInvoiceBusinessSerials`: creates the annual business serial registry, backfills existing invoice documents and workspaces, and installs insert triggers for future rows.
- `20261123133602_AddCatalogVatRatePercent`: adds a non-null catalog VAT percentage with a zero default and a range constraint.

Later reviewed releases admit one migration at a time. After these two migrations, the next delta is `20261123140000_AddInvoiceDeletionMarkers`. For the baseline ending with all three of those migrations in order, the next delta is only `20261127100000_PreserveRejectedInvoiceBusinessSerial`. It links rejected invoice retries to the original business serial reservation without assigning a new one. Each release still needs its own active database and merged SHA approval.

After the invoice retry serial migration, the next reviewed delta is `20261129130000_AllowMultipleActiveFiscalMemories`. It replaces the unique active-memory index with a taxpayer lookup index and preserves globally unique memory codes. Verify registration and activation against a separate test database. Once a taxpayer has multiple active memories, the former unique index cannot be restored without first reconciling those records.

After that migration, the next reviewed delta is only `20261130100000_ReleaseDeletedInvoiceBusinessSerials`. It removes business serial reservations only when the matching invoice document or workspace was already marked deleted, no matching live document or workspace remains, and no retry references the reservation. Review the generated SQL and the affected rows on a separate restored copy before approving the merged release SHA. Record the encrypted pre-migration backup: serials can be reassigned after release, so the migration has no safe automatic Down operation.

The helper also requires the selected database's applied history to match the complete current-release migration manifest before it considers this delta. It uses the owner of the restored objects (`argin_prod_app`) over the verified production TLS endpoint, verifies the actual database name and role, backs up every schema in the selected database, applies the restricted migration SQL, then verifies exact migration history before application promotion. The original production database and active restore selection stay in place. Any other missing, extra, reordered, or unknown migration remains a refusal.

On the Ubuntu host, install the release helper from a clean checkout of the reviewed source using `scripts/phase18-install-deploy-helper.sh --install <reviewed-source-SHA> --replace-helper-sha256 <installed-helper-hash>`. Obtain the installed hash with `sha256sum /usr/local/sbin/argin-taxpayer-release`. For a reviewed migration release, place exactly two lines in root-owned, mode-0600 `/etc/argintaxpayer/recovery-migration-approved`: the active recovery database name and the full **merged release SHA**, in that order. The protected GitHub `production` environment must also approve that exact release. These two approvals are scoped to the selected database and SHA, including retries.

Before approval, rehearse both migrations on a separate restored copy. Confirm every existing invoice/workspace receives a unique serial within its taxpayer and Persian year, the VAT column defaults existing catalog rows to zero, and invoice/catalog reads still work. After promotion, verify both migration history entries, serial assignments, and catalog VAT values. Record the encrypted pre-migration backup location. Application rollback alone cannot reverse the database migration; if recovery is needed after SQL commits, stop writers and use the encrypted backup through the reviewed restore procedure. Once the deployment is verified, remove the scoped approval file.

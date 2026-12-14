# Agent guidelines

## Access QR project rules

### Commands

Run from the backend repository root:

- Build: `dotnet build AccessQr.sln`.
- Test: `dotnet test AccessQr.sln` (Docker is required for Testcontainers).
- Add a migration as shown in [README.md](README.md#modules-and-migrations), substituting the owning module and context:

  ```sh
  dotnet tool restore
  ConnectionStrings__accessqr='Server=localhost;Database=accessqr;Integrated Security=true;TrustServerCertificate=true' \
    dotnet ef migrations add AddCatalogTable \
    --project src/Modules/AccessQr.Catalogs --startup-project src/AccessQr.Api \
    --context CatalogsDbContext --output-dir Persistence/Migrations
  ```

- Run locally: `dotnet run --project src/AccessQr.AppHost`.
- Check project rules: `scripts/check-rules.sh`.
- Run all local checks: `scripts/check-all.sh` (start Docker and set `Frontend__Path` to the frontend checkout).

### Rules

- Keep HikCentral AppKey, AppSecret and userId, SMTP, Microsoft Graph and Keycloak credentials, connection string and test-user passwords, and one-time-code secrets in user secrets, environment variables, or Key Vault; use empty values or `${...}` placeholders in committed JSON and never hardcode, log, or return secrets from an API (tracked configuration check: `scripts/check-secrets.py`).
- Store and return dates in UTC, use the shared UTC clock instead of server-local time, run jobs in UTC, and treat a missing or invalid whole-hour `x-offset` as 0 (server-local time check: `scripts/check-rules.sh`).
- Give every new entity a time-ordered GUID v7 via the shared kernel and allocate business codes from global sequences (GUID check: `scripts/check-rules.sh`).
- Append audit records in the transaction that records the change; never update or delete them (`BackendTests.Audit_modification_and_deletion_are_rejected`).
- Route every CSV export through the shared CSV writer, which escapes cells starting with `=`, `+`, `-`, or `@` against formula injection (`scripts/check-rules.sh`).
- Write emails in Spanish only (guidance).
- Use the Figma screen named in the issue for layout, labels, and copy, and the issue rules for behavior (guidance).
- Authorize every call on the server; clients may hide unavailable actions but cannot enforce access (guidance).
- Leave deployment, infrastructure, and CI/CD files unchanged (guidance).

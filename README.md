# Access QR backend

.NET 10 modular monolith with Aspire for local development. This checkout is the backend repository root (`backend/` in the backlog); the frontend checkout is separate.

## Build, run and test

Install the .NET 10 SDK and start Docker. On machines using HTTPS for the dashboard, trust the development certificate if you have not already (`dotnet dev-certs https --trust`).

```sh
dotnet build AccessQr.sln
dotnet run --project src/AccessQr.AppHost
dotnet test tests/AccessQr.UnitTests
dotnet test tests/AccessQr.IntegrationTests  # Docker required
dotnet test tests/AccessQr.AppHostTests      # Docker required
```

The dashboard URL appears in the AppHost log. It links to the API and both Mailpit and its SMTP resource details. The AppHost starts SQL Server, Azurite (with `visit-attachments` and `qr-images`), Mailpit and the API. See `GET /health` for readiness (HTTP 200, JSON status `Healthy` or `Degraded`) or `GET /alive` for liveness.

Set `Frontend__Path` on the AppHost to the absolute path of an available frontend pnpm workspace with a `dev` script. Leave it unset for a backend-only run; no checkout layout is assumed. Keycloak and the individual web app resources belong to later tickets.

## Local parameters and secrets

Supply values via user secrets (`dotnet user-secrets set <key> <value> --project <project>`) or the environment (replace `:` with `__`). Never commit real credentials. Azure deployments are expected to source secrets from Key Vault.

| Project | Keys | Local default |
| --- | --- | --- |
| AppHost | `Parameters:sql-password` | Optional; Aspire generates a local SQL password if not provided |
| AppHost | `Frontend:Path` | Unset; frontend is not started |
| API | `ConnectionStrings:accessqr`, `ConnectionStrings:blobs` | AppHost injects the local resources; explicit SQL connection required when running the API directly |
| API | `Smtp:Host`, `Smtp:Port`, `Smtp:Username`, `Smtp:Password` | AppHost injects the host and port; Mailpit requires no authentication |
| API | `HikCentral:BaseUrl`, `HikCentral:AppKey`, `HikCentral:AppSecret`, `HikCentral:UserId` | AppHost injects local mock settings; otherwise blank |
| API | `HikCentral:TrustDevelopmentCertificate` | On in Development, off by default; only allowed in Development or Testing |
| API | `MicrosoftGraph:TenantId`, `MicrosoftGraph:ClientId`, `MicrosoftGraph:ClientSecret` | Blank |
| API | `Keycloak:ClientId`, `Keycloak:ClientSecret` | Blank |

The API's `appsettings.json` defines the non-secret policy defaults. Refresh-token expiry must be capped by maximum session expiry when authentication is implemented.

## HikCentral mock

Aspire builds and starts the development-only HTTPS mock automatically. It uses the same image as the integration-test fixture. Both start with a fresh SQLite database unless you set `HikCentralMock__PersistData=true` for Aspire to use a named volume.

To run it standalone from the backend root:

```sh
docker build -f HikCentralMock/Dockerfile -t accessqr-hikcentral-mock:local . && docker run --rm --name hikcentral-mock -p 127.0.0.1:8443:8443 -e HikCentral__AppKey=local-hikcentral-key -e HikCentral__AppSecret=local-hikcentral-secret accessqr-hikcentral-mock:local
```

The mock generates a development certificate on startup. To trust just this instance with curl, run `docker cp hikcentral-mock:/tmp/hikcentral-mock.pem ./hikcentral-mock.pem` and use `curl --cacert ./hikcentral-mock.pem https://localhost:8443/health`. The `/artemis/api/` operations require signed POST requests. Unsigned `POST /mock/reset` restores the default seed; send `{"seed":"empty"}` to load an empty catalog instead. Keep `HikCentralMock/Seeds/default.json` in sync with U04.1's backend profile seed. Do not deploy this mock or configure a real HikCentral instance with its local credentials.

## Modules and migrations

Modules own their contexts and EF migrations and do not reference each other. Use public contracts or Wolverine messages to communicate across module boundaries. Register module handlers and validators in their own modules. Inject the owning context into a handler to enlist its changes and published messages in Wolverine's EF transaction and SQL outbox. Audit a change via `IAuditWriter.Append` on that same context; only the Audit module owns the migration for `audit.Records`. Do not use bulk SQL or set-based EF operations to change audit records.

Development startup applies module migrations and bootstraps Wolverine's `messaging` schema. Outside Development, deploy the module migrations and Wolverine message storage before starting the API.

To scaffold a migration (example for Catalogs), supply a syntactically valid connection string for design-time service registration; scaffolding does not connect to the database:

```sh
dotnet tool restore
ConnectionStrings__accessqr='Server=localhost;Database=accessqr;Integrated Security=true;TrustServerCertificate=true' \
  dotnet ef migrations add AddCatalogTable \
  --project src/Modules/AccessQr.Catalogs --startup-project src/AccessQr.Api \
  --context CatalogsDbContext --output-dir Persistence/Migrations
```

Use the corresponding module project and context for other modules. Each context uses its own schema and migration history table. The blank modules have no business tables until their feature tickets add them.

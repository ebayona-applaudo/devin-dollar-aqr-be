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

Set `Frontend__Path` on the AppHost to the absolute path of a checkout of the frontend pnpm workspace. The AppHost then runs `pnpm install --frozen-lockfile` once and starts `apps/backoffice` and `apps/webapp` as Vite apps, passing `VITE_API_BASE_URL` (the API endpoint), `VITE_OIDC_ISSUER_URL` and `VITE_OIDC_CLIENT_ID`. Leave it unset for a backend-only run; no checkout layout is assumed.

Run `scripts/check-rules.sh` for the tracked-source and configuration policy checks, or `scripts/check-rules-selftest.sh` to verify that they reject the breaking samples. These commands require Bash, Git, and Python 3.8+ and do not use Docker. To also build and run the full test suite, start Docker and run `Frontend__Path=/absolute/path/to/frontend scripts/check-all.sh`.

## Local parameters and secrets

Supply values via user secrets (`dotnet user-secrets set <key> <value> --project <project>`) or the environment (replace `:` with `__`). Never commit real credentials. Azure deployments are expected to source secrets from Key Vault.

| Project | Keys | Local default |
| --- | --- | --- |
| AppHost | `Parameters:sql-password` | Optional; Aspire generates a local SQL password if not provided |
| AppHost | `Frontend:Path` | Unset; frontend is not started |
| AppHost | `Parameters:microsoft-user-password` | Generated and saved on first run; password of every employee of the "Microsoft" stand-in realm |
| AppHost | `Parameters:tenant-admin-password`, `Parameters:ext-host-password` | Generated and saved on first run; passwords of the local external accounts |
| AppHost | `Parameters:tenant-admin-otp-secret`, `Parameters:ext-host-otp-secret` | Generated and saved on first run; one-time-code secrets of the external accounts (the authenticator key is the secret in Base32) |
| AppHost | `Parameters:idle-timeout-seconds` | Optional, default 1800; seconds without activity before a session ends, set as the realm's SSO session idle and as `VITE_IDLE_TIMEOUT_SECONDS` of both web apps |
| AppHost | `Parameters:keycloak-password`, `Parameters:keycloak-microsoft-client-secret` | Generated and saved on first run; Keycloak `admin` password and broker client secret |
| AppHost | `Keycloak:PersistData` | `false`; when `true`, Keycloak keeps its data in the `accessqr-keycloak-data` volume |
| API | `ConnectionStrings:accessqr`, `ConnectionStrings:blobs` | AppHost injects the local resources; explicit SQL connection required when running the API directly |
| API | `Smtp:Host`, `Smtp:Port`, `Smtp:Username`, `Smtp:Password` | AppHost injects the host and port; Mailpit requires no authentication |
| API | `Smtp:SenderAddress`, `Smtp:SenderName`, `Smtp:Security`, `Smtp:TimeoutSeconds` | Set the relay's sender address; the name defaults to AccessQR, security to StartTls, and timeout to 30 seconds. AppHost selects a test address and disables TLS for local Mailpit only |
| API | `Email:EnabledTypes:<NotificationType>`, `Email:Language`, `Email:BackofficeBaseUrl`, `Email:WebAppBaseUrl` | Types are enabled unless set to false; language is always `es`; AppHost sets both link URLs |
| API | `Email:KeyRingPath` | For deployed replicas, point all instances to the same persistent, access-restricted Data Protection key directory so queued email data can be decrypted after restarts |
| API | `HikCentral:BaseUrl`, `HikCentral:AppKey`, `HikCentral:AppSecret`, `HikCentral:UserId` | AppHost injects local mock settings; otherwise blank |
| API | `HikCentral:TrustDevelopmentCertificate` | On in Development, off by default; only allowed in Development or Testing |
| API | `HikCentral:CallTimeout`, `HikCentral:RetryDelays` | 60 seconds per attempt; opt-in delays of 5, 15 and 30 seconds |
| API | `HikCentral:HealthCheckTimeout` | 5 seconds for the readiness check; keep shorter than the platform probe timeout |
| API | `HikCentral:HealthCheckCacheDuration` | 30 seconds per API instance; caches both healthy and degraded results |
| API | `MicrosoftGraph:TenantId`, `MicrosoftGraph:ClientId`, `MicrosoftGraph:ClientSecret` | Blank; required when `Directory:Provider` is `Graph` |
| API | `Directory:Provider` | `Graph`; `Fake` in Development, the AppHost and the tests |
| API | `Cors:AllowedOrigins` | Frontend origins, e.g. `Cors__AllowedOrigins__0` and `Cors__AllowedOrigins__1`; defaults to `http://localhost:5173` and `http://localhost:5174` in Development only; the AppHost injects the Backoffice and WebApp origins when `Frontend:Path` is set |
| API | `Keycloak:ClientId`, `Keycloak:ClientSecret` | Blank |
| API | `Auth:Authority`, `Auth:Audience`, `Auth:RequireHttpsMetadata` | AppHost injects the `accessqr` realm address; audience `accessqr-api`; HTTPS metadata required outside Development |
| API | `Seed:Path` | `seed/accessqr-seed.json`; loaded at every Development start after the migrations |
| API | `Areas:SeedFile` | `seed/areas.json` relative to the API binary by default, or an absolute path; loaded at every API start |

The API's `appsettings.json` defines the non-secret policy defaults. Refresh tokens are capped by the maximum Keycloak session (8 hours, 30 minutes idle): the `accessqr` realm leaves the client-session lifespan at 0, which Keycloak resolves to the SSO session limits.

## Keycloak, test users and seed

The AppHost starts Keycloak 26.6 on `http://localhost:8080` and imports `keycloak/realms/accessqr-realm.json` and `keycloak/realms/microsoft-realm.json` with Keycloak's native `--import-realm`, which skips a realm that already exists. It mounts `keycloak/banned-words.txt` for the banned-password policy, packs `keycloak/providers/accessqr-mappers` (the `mfa_verified` script mapper) into a provider, and, with `Frontend:Path` set, builds and mounts the Keycloakify theme. Every `${...}` placeholder of the realm files is listed in `keycloak/keycloak.env.example`; the AppHost fills them from its parameters, so no step is manual.

The test-user catalog has ten Dollarcity employees (the users of `seed/directory-users.json`, signing in through the "Microsoft" stand-in realm) and two local external accounts, `tenant.admin@example.com` and `ext.host@example.com`, with a password and a one-time code. Read their generated passwords with `dotnet user-secrets list --project src/AccessQr.AppHost`. Their AccessQR users, Backoffice roles and states live in `seed/accessqr-seed.json`, which the API applies idempotently at every Development start and the integration tests apply to every new database.

Keycloak starts from the realm files on every run unless `Keycloak:PersistData` is `true`. Run `scripts/reset-local-keycloak.sh` to drop the persisted data, so the next start imports the realms again; the database is recreated and seeded at every start.

## HikCentral mock

The public `GET /health` includes the cached `hikcentral` result from a signed version request over HTTPS, with no retries. Concurrent probes share one refresh per API instance. An unavailable or misconfigured integration reports `Degraded` with HTTP 200; `GET /alive` does not call HikCentral. Restrict access to `/health` at deployment if needed. For a real instance, set the HTTPS base URL and supply the credentials through your secret store (Key Vault in Azure), leaving development certificate trust off.

Aspire builds and starts the development-only HTTPS mock automatically. It uses the same image as the integration-test fixture. Both start with a fresh SQLite database unless you set `HikCentralMock__PersistData=true` for Aspire to use a named volume.

To run it standalone from the backend root:

```sh
docker build -f HikCentralMock/Dockerfile -t accessqr-hikcentral-mock:local . && docker run --rm --name hikcentral-mock -p 127.0.0.1:8443:8443 -e HikCentral__AppKey=local-hikcentral-key -e HikCentral__AppSecret=local-hikcentral-secret accessqr-hikcentral-mock:local
```

The mock generates a development certificate on startup. To trust just this instance with curl, run `docker cp hikcentral-mock:/tmp/hikcentral-mock.pem ./hikcentral-mock.pem` and use `curl --cacert ./hikcentral-mock.pem https://localhost:8443/health`. The `/artemis/api/` operations require signed POST requests. Unsigned `POST /mock/reset` restores the default seed; send `{"seed":"empty"}` to load an empty catalog instead. Keep `HikCentralMock/Seeds/default.json` in sync with U04.1's backend profile seed. Do not deploy this mock or configure a real HikCentral instance with its local credentials.

## Corporate directory

Modules, jobs and the notification sender read Dollarcity's directory through `ICorporateDirectory` (`src/AccessQr.CorporateDirectory`), never Microsoft Graph or the seed file directly. `Directory:Provider` picks the adapter:

- `Graph` reads Microsoft Entra ID through Microsoft Graph with the application permission `User.Read.All`, using the `MicrosoftGraph` client credentials.
- `Fake` serves the employees in `seed/directory-users.json` (path set by `Directory:SeedPath`). The API refuses to start with `Fake` in Production, or with a seed that has a duplicated mail or a domain outside `Directory:EmployeeDomains` and `Directory:ApproverDomains`. Tests can switch the fake to unavailable or toggle an account through `FakeCorporateDirectory`.

The port applies no domain rules; features check emails against the two domain lists. Searches need at least 2 characters, match the display name anywhere and the mail and user principal name from the start (as Graph `$search` does), and return at most 20 users ordered by display name. A directory that is unreachable, answers HTTP 5xx or does not answer within `Directory:CallTimeout` (10 seconds) is reported as unavailable, with the reason `Unreachable` or `Timeout`.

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

## Email notifications

Add each Spanish template version in a Notifications module migration. Insert a new row for new versions; do not update or delete older ones. Templates support `{{name}}`, dotted property paths, `{{#if condition}}…{{/if}}` and `{{#each items}}…{{/each}}`. Inside a loop, fields resolve against the current item; use `this` for scalar items or `root` to access the input object. HTML placeholders are encoded, ISO UTC timestamps render as `dd/MM/yyyy HH:mm`, and `baseUrl` is supplied by the service for the notification type.

Call `NotificationService.EnqueueAsync` with the business handler's EF context and Wolverine `IMessageContext`. The notification row, audit entry and dispatch message commit with the business change. Pass the request's `UserTimeOffset.Hours` for user-triggered sends; omit the offset for a scheduled job (UTC−6). Pending data is protected at rest and removed on completion or cancellation. Producers can cancel pending work in their transaction; manual visitor QR email uses `SendNowAsync`, which accepts the QR image only in memory.

Delivery is guarded by the notification ID. SMTP and SQL cannot commit atomically: if the worker was interrupted after claiming a send and before recording its result, redelivery records `SMTP_OUTCOME_UNKNOWN` rather than risking a duplicate email. There are no retries, producer templates or administrative endpoints in U26.1.

## Entity keys and business codes

Domain entities inherit from `Entity`, which assigns a UUID v7 before persistence. Keys sort by creation order within a process when compared as .NET GUIDs. SQL Server uses a different sort order for `uniqueidentifier`; sort by an explicit creation timestamp in database queries that need chronological order.

The shared `BusinessCodeDbContext` migration provisions the global SQL Server sequences in the `identifiers` schema. Inject `IBusinessCodeGenerator` to allocate a code once at record creation; for requests, pass the creation timestamp, whose UTC year becomes part of the code without resetting the sequence. SQL Server can leave gaps on failure or rollback. Features that add coded tables should enforce uniqueness with a unique index and allocate any seed codes from the same sequence (or restart it above the highest seeded number).

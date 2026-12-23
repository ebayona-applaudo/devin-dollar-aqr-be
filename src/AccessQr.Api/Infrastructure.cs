using System.Globalization;
using System.Net;
using System.Reflection;
using AccessQr.Api.Authentication;
using AccessQr.Api.Configuration;
using AccessQr.Audit.Commands;
using AccessQr.Audit.Persistence;
using AccessQr.Catalogs.Persistence;
using AccessQr.Catalogs.Commands;
using AccessQr.Catalogs.Queries;
using AccessQr.Credentials.Persistence;
using AccessQr.IdentityAccess.Commands;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.IdentityAccess.Queries;
using AccessQr.IdentityAccess.Roles;
using AccessQr.IdentityAccess.Seed;
using AccessQr.Notifications;
using AccessQr.Notifications.Persistence;
using AccessQr.People.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Csv;
using AccessQr.SharedKernel.Options;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using AccessQr.SharedKernel.Validation;
using AccessQr.Visits.Persistence;
using JasperFx;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Net.Http.Headers;
using OpenTelemetry.Instrumentation.AspNetCore;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.SqlServer;

namespace AccessQr.Api;

public static class Infrastructure
{
    private static readonly Type[] ModuleContexts =
    [
        typeof(AuditDbContext), typeof(IdentityAccessDbContext), typeof(CatalogsDbContext),
        typeof(PeopleDbContext), typeof(VisitsDbContext), typeof(CredentialsDbContext),
        typeof(NotificationsDbContext)
    ];

    public static void AddAccessQrInfrastructure(this WebApplicationBuilder builder,
        Action<WolverineOptions>? configureMessaging = null)
    {
        var connectionString = builder.Configuration.GetConnectionString("accessqr");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("ConnectionStrings:accessqr must be configured.");

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IUtcClock, UtcClock>();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped(provider =>
        {
            var request = provider.GetRequiredService<IHttpContextAccessor>().HttpContext?.Request;
            return new UserTimeOffset(ReadOffsetHours(request), provider.GetRequiredService<IUtcClock>());
        });
        var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
            ?? (builder.Environment.IsDevelopment() ? ["http://localhost:5173", "http://localhost:5174"] : []);
        var keycloakOrigin = builder.Configuration["Cors:KeycloakOrigin"]
            ?? (Uri.TryCreate(builder.Configuration["Auth:Authority"], UriKind.Absolute, out var issuer)
                ? issuer.GetLeftPart(UriPartial.Authority) : null);
        builder.Services.AddCors(options =>
        {
            options.AddDefaultPolicy(policy => policy.WithOrigins(allowedOrigins).AllowAnyMethod().AllowAnyHeader()
                .WithExposedHeaders(HeaderNames.ContentDisposition));
            options.AddPolicy(PasswordLinkEndpoints.RecoveryCors, policy =>
            {
                if (keycloakOrigin is not null)
                    policy.WithOrigins(keycloakOrigin);
                policy.WithMethods(HttpMethods.Post).AllowAnyHeader();
            });
        });
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Services.PostConfigure<AspNetCoreTraceInstrumentationOptions>(options =>
        {
            var previousFilter = options.Filter;
            options.Filter = context => !context.Request.Path.StartsWithSegments(PasswordLinkEndpoints.Prefix)
                && (previousFilter?.Invoke(context) ?? true);
        });
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;
            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();
            var proxies = builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [];
            foreach (var proxy in proxies)
            {
                if (IPAddress.TryParse(proxy, out var address))
                    options.KnownProxies.Add(address);
            }
        });
        builder.Services.AddScoped<IAuditWriter, AuditWriter>();
        builder.Services.AddOptions<ExportOptions>().BindConfiguration(ExportOptions.Section)
            .ValidateDataAnnotations().ValidateOnStart();
        builder.Services.AddScoped<CsvExporter>();
        builder.Services.AddOptions<LoginPlatformOptions>().BindConfiguration("Identity");
        builder.Services.AddSingleton<LoginPlatformResolver>();
        builder.Services.TryAddScoped<IWebAppRoleResolver, EmptyWebAppRoleResolver>();
        builder.Services.AddScoped<ILoginHistoryUserLookup, LoginHistoryUserLookup>();
        builder.Services.AddScoped<ILoginHistoryRoleNames, LoginHistoryRoleNames>();
        builder.Services.AddScoped<ILoginEventUserLookup, LoginEventUserLookup>();
        builder.Services.AddScoped<ILoginRecordWriter, LoginRecordWriter>();
        builder.Services.AddOptions<KeycloakEventsOptions>()
            .Configure(options =>
            {
                options.Authority = builder.Configuration["Auth:Authority"] ?? string.Empty;
                options.BackendClientSecret = builder.Configuration["Keycloak:BackendClientSecret"] ?? string.Empty;
                var interval = builder.Configuration.GetValue<TimeSpan?>("Auth:KeycloakEventsInterval");
                if (interval is { } configured && configured > TimeSpan.Zero)
                    options.Interval = configured;
                var lockoutDuration = builder.Configuration.GetValue<TimeSpan?>("Auth:LockoutDuration");
                if (lockoutDuration is { } duration && duration > TimeSpan.Zero)
                    options.LockoutDuration = duration;
                options.MessagingConnectionString = connectionString;
            });
        builder.Services.AddHttpClient<IKeycloakEventsClient, KeycloakEventsClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        });
        var purgeConnectionString = builder.Configuration.GetConnectionString("accessqr_audit_purge");
        builder.Services.AddOptions<LoginHistoryRetentionOptions>()
            .Configure(options =>
            {
                var retention = builder.Configuration.GetValue<TimeSpan?>("Identity:LoginHistoryRetention");
                if (retention is { } configured && configured > TimeSpan.Zero)
                    options.Retention = configured;
                var purgeTime = builder.Configuration.GetValue<TimeOnly?>("Identity:LoginHistoryPurgeUtc");
                if (purgeTime is { } configuredTime)
                    options.PurgeTimeUtc = configuredTime;
                options.MessagingConnectionString = connectionString;
                options.PurgeConnectionString = string.IsNullOrWhiteSpace(purgeConnectionString)
                    ? (builder.Environment.IsDevelopment() ? connectionString : string.Empty)
                    : purgeConnectionString;
            })
            .Validate(options => !string.IsNullOrWhiteSpace(options.PurgeConnectionString),
                "ConnectionStrings:accessqr_audit_purge must be configured outside Development.")
            .ValidateOnStart();
        builder.Services.AddSingleton<ILoginRecordPurgeStore, SqlLoginRecordPurgeStore>();
        builder.Services.AddDbContextFactory<BusinessCodeDbContext>(options =>
            options.UseSqlServer(connectionString,
                sql => sql.MigrationsHistoryTable(ModuleDbContext.MigrationHistoryTable, BusinessCodeDbContext.Schema)));
        builder.Services.AddSingleton<IBusinessCodeGenerator, BusinessCodeGenerator>();
        builder.Services.AddScoped<StartSession>();
        builder.Services.AddOptions<PermissionCacheOptions>().BindConfiguration(PermissionCacheOptions.Section)
            .Validate(options => options.TtlSeconds > 0, "PermissionCache:TtlSeconds must be positive.")
            .ValidateOnStart();
        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton<PermissionCache>();
        builder.Services.AddScoped<PasswordLinks>();
        builder.Services.AddScoped<IPasswordLinkLoginAudit, PasswordLinkLoginAudit>();
        builder.Services.AddOptions<PasswordLinkOptions>().BindConfiguration("PasswordLinks")
            .Configure(options => options.WebAppBaseUrl = builder.Configuration["WebApp:BaseUrl"]
                ?? builder.Configuration["Email:WebAppBaseUrl"] ?? "")
            .Validate(options => options.MaxResetRequestsPerIp > 0 && options.ResetIpWindow > TimeSpan.Zero
                && options.MaxResetLinksPerEmail > 0 && options.ResetEmailWindow > TimeSpan.Zero,
                "Password reset rate limits and windows must be positive.")
            .ValidateOnStart();
        builder.Services.AddPasswordResetRateLimit();
        builder.Services.AddOptions<KeycloakAccountOptions>().Configure(options =>
        {
            options.Authority = builder.Configuration["Auth:Authority"] ?? "";
            options.BackendClientSecret = builder.Configuration["Keycloak:BackendClientSecret"] ?? "";
        });
        builder.Services.AddSingleton<IKeycloakAccounts, KeycloakAccounts>();
        var accountsClient = builder.Services.AddHttpClient(KeycloakAccounts.ClientName,
                client => client.Timeout = TimeSpan.FromSeconds(8))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            .RemoveAllLoggers();
#pragma warning disable EXTEXP0001
        accountsClient.RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
        builder.Services.AddScoped<PermissionCacheEviction>();
        builder.Services.AddScoped<GetEffectivePermissions>();
        builder.Services.AddModuleDbContext<AuditDbContext>(connectionString, AuditDbContext.Schema);
        builder.Services.AddModuleDbContext<IdentityAccessDbContext>(connectionString, IdentityAccessDbContext.Schema);
        builder.Services.AddModuleDbContext<CatalogsDbContext>(connectionString, CatalogsDbContext.Schema);
        builder.Services.AddHostedService<AreaSeedStartup>();
        builder.Services.AddScoped<ListAreas>();
        builder.Services.AddScoped<GetProfileAreas>();
        builder.Services.AddScoped<IOptionListProvider, AreaOptionListProvider>();
        builder.Services.AddScoped<GetVisitFormConfiguration>();
        builder.Services.AddScoped<ListHikCentralProfiles>();
        builder.Services.AddOptions<HikCentralProfileSyncOptions>()
            .BindConfiguration(HikCentralProfileSyncOptions.Section)
            .Validate(options => options.TimeLimitSeconds > 0 && options.TimeLimitSeconds <= 4_294_967
                && options.MaxResponseBytes > 0 && options.PageSize > 0,
                "HikCentral profile sync settings must be positive and the time limit must be a valid timer duration.")
            .Validate(options => options.AccessLevelType == 2,
                "Only visitor access levels (type 2) can be synchronized.")
            .ValidateOnStart();
        builder.Services.AddOptions<HikCentralProfileSyncScheduleOptions>()
            .BindConfiguration(HikCentralProfileSyncScheduleOptions.Section)
            .Validate(options => !string.IsNullOrWhiteSpace(options.SystemActorEmail)
                && options.SystemActorEmail.Length <= 256 && options.MaxLatenessMinutes >= 0,
                "Scheduled profile sync needs a system actor email of at most 256 characters and a non-negative lateness.")
            .ValidateOnStart();
        builder.Services.AddScoped<IHikCentralProfileSync, HikCentralProfileSync>();
        builder.Services.AddSingleton<IHikCentralProfileSyncScheduler, HikCentralProfileSyncScheduler>();
        builder.Services.AddScoped<GetActiveRejectionReasons>();
        builder.Services.AddScoped<SaveVisitFormConfiguration>();
        builder.Services.AddScoped<ChangeBuildingStatus>();
        builder.Services.AddModuleDbContext<PeopleDbContext>(connectionString, PeopleDbContext.Schema);
        builder.Services.AddModuleDbContext<VisitsDbContext>(connectionString, VisitsDbContext.Schema);
        builder.Services.AddModuleDbContext<CredentialsDbContext>(connectionString, CredentialsDbContext.Schema);
        builder.Services.AddModuleDbContext<NotificationsDbContext>(connectionString, NotificationsDbContext.Schema);
        builder.Services.AddScoped<ActiveSystemAdministrators>();
        builder.Services.AddScoped<ISystemAdministratorRecipients, SystemAdministratorRecipients>();
        builder.Services.AddNotifications(builder.Configuration);
        builder.EnrichSqlServerDbContext<AuditDbContext>(settings => settings.DisableRetry = true);

        builder.Host.UseWolverine(options =>
        {
            ApplyValidation(options, typeof(Infrastructure).Assembly);
            options.PersistMessagesWithSqlServer(connectionString, "messaging");
            options.AutoBuildMessageStorageOnStartup = builder.Environment.IsDevelopment()
                ? AutoCreate.CreateOrUpdate : AutoCreate.None;
            options.UseEntityFrameworkCoreTransactions();
            options.Policies.AutoApplyTransactions();
            options.Policies.UseDurableLocalQueues();
            options.PublishMessage<DeliverNotification>().ToLocalQueue("notification-delivery");
            configureMessaging?.Invoke(options);
        }, ExtensionDiscovery.ManualOnly);
    }

    private static int ReadOffsetHours(HttpRequest? request) =>
        request is not null
        && request.Headers.TryGetValue("x-offset", out var values)
        && values.Count == 1
        && int.TryParse(values[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var hours)
        && hours is >= -12 and <= 14
            ? hours
            : 0;

    public static void ApplyValidation(WolverineOptions options, Assembly applicationAssembly)
    {
        options.ApplicationAssembly = applicationAssembly;
        foreach (var context in ModuleContexts)
            options.Discovery.IncludeAssembly(context.Assembly);

        options.UseRuntimeCompilation();
        options.UseModuleValidation();
    }

    public static void UseModuleSqlServer<TContext>(this DbContextOptionsBuilder options,
        string connectionString, string schema) where TContext : ModuleDbContext =>
        options.UseSqlServer(connectionString, sql => sql.MigrationsAssembly(typeof(TContext).Assembly.GetName().Name)
            .MigrationsHistoryTable(ModuleDbContext.MigrationHistoryTable, schema));

    public static void AddModuleDbContext<TContext>(this IServiceCollection services, string connectionString, string schema)
        where TContext : ModuleDbContext =>
        services.AddDbContextWithWolverineIntegration<TContext>(
            options => options.UseModuleSqlServer<TContext>(connectionString, schema), "messaging");

    public static async Task MigrateAccessQrModulesAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<BusinessCodeDbContext>().Database.MigrateAsync(cancellationToken);
        foreach (var type in ModuleContexts)
            await ((DbContext)scope.ServiceProvider.GetRequiredService(type)).Database.MigrateAsync(cancellationToken);
    }

    public static async Task SeedAccessQrAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        var path = services.GetRequiredService<IConfiguration>()["Seed:Path"];
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("Seed:Path must be configured.");

        var seed = IdentitySeed.Load(Path.GetFullPath(path, AppContext.BaseDirectory));
        await using var scope = services.CreateAsyncScope();
        await seed.ApplyAsync(scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>(),
            scope.ServiceProvider.GetRequiredService<IBusinessCodeGenerator>(),
            scope.ServiceProvider.GetRequiredService<IAuditWriter>(),
            scope.ServiceProvider.GetRequiredService<IUtcClock>(), cancellationToken);
        await BuildingSeed.ApplyAsync(scope.ServiceProvider.GetRequiredService<CatalogsDbContext>(),
            scope.ServiceProvider.GetRequiredService<IAuditWriter>(),
            scope.ServiceProvider.GetRequiredService<IUtcClock>(), cancellationToken);
    }

    internal static async Task SeedDevelopmentCatalogAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        await HikCentralDevelopmentSeed.ApplyAsync(scope.ServiceProvider.GetRequiredService<CatalogsDbContext>(),
            scope.ServiceProvider.GetRequiredService<IAuditWriter>(),
            scope.ServiceProvider.GetRequiredService<IUtcClock>(), cancellationToken);
    }
}

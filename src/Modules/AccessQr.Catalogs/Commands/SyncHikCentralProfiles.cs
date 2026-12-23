using System.Data;
using System.Text.Json;
using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.HikCentral;
using AccessQr.SharedKernel.Time;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;

namespace AccessQr.Catalogs.Commands;

public sealed class HikCentralProfileSyncOptions
{
    public const string Section = "HikCentralProfileSync";
    public const int DefaultMaxResponseBytes = 50 * 1024 * 1024;
    public int TimeLimitSeconds { get; set; } = 60;
    public int MaxResponseBytes { get; set; } = DefaultMaxResponseBytes;
    public int PageSize { get; set; } = 500;
    public int AccessLevelType { get; set; } = 2;
}

public sealed record SyncHikCentralProfiles(HikCentralSyncOrigin Origin, Guid? ActorUserId, string ActorEmail,
    string? OriginIp, int OffsetHours, string CorrelationId);

public sealed record HikCentralProfileReactivated(Guid ProfileId);
public sealed record HikCentralProfileSyncFinished(Guid RunId);

public sealed record ProfileSyncCounters(int New, int Updated, int Unchanged, int Deleted);
public sealed record ProfileSyncNames(string[] New, string[] Updated, string[] Unchanged, string[] Deleted)
{
    internal ProfileSyncCounters Count() => new(New.Length, Updated.Length, Unchanged.Length, Deleted.Length);
}

public sealed record HikCentralProfileSyncResponse(Guid RunId, string Status, DateTimeOffset ExecutedAt,
    ProfileSyncCounters Counters, ProfileSyncNames Profiles);

public sealed record ProfileSyncError(string Code, int Status, string Message)
{
    internal static readonly ProfileSyncError InProgress = new("SYNC_IN_PROGRESS", 409,
        "Una sincronización está en curso. Espere a que termine antes de intentar de nuevo.");
    internal static readonly ProfileSyncError Unreachable = new("HIKCENTRAL_UNREACHABLE", 503,
        "No se puede establecer conexión con HikCentral. Verifique la configuración de integración y vuelva a intentar.");
    internal static readonly ProfileSyncError AuthFailed = new("HIKCENTRAL_AUTH_FAILED", 502,
        "Error de autenticación con HikCentral. Las credenciales pueden estar expiradas. Contacte al administrador de sistemas.");
    internal static readonly ProfileSyncError Interrupted = new("HIKCENTRAL_CONNECTION_INTERRUPTED", 502,
        "La conexión con HikCentral fue interrumpida. La sincronización no se completó. Vuelva a intentar.");
    internal static readonly ProfileSyncError InvalidResponse = new(HikCentralFailureCodes.InvalidResponse, 502,
        "La respuesta de HikCentral es inválida. Verifique la configuración y vuelva a intentar.");
    internal static readonly ProfileSyncError Timeout = new("HIKCENTRAL_SYNC_TIMEOUT", 504,
        "La sincronización tardó demasiado. Vuelva a intentar.");
    internal static readonly ProfileSyncError Unexpected = new("HIKCENTRAL_UNEXPECTED_ERROR", 502,
        "Error durante sincronización. Contacta al administrador.");
}

public sealed record HikCentralProfileSyncOutcome(HikCentralProfileSyncResponse? Response, ProfileSyncError? Error)
{
    public string? ErrorCode => Error?.Code;
}

public static class SyncHikCentralProfilesHandler
{
    private const string VersionPath = "/artemis/api/common/v1/version";
    private const string ListPath = "/artemis/api/acs/v1/privilege/group";
    private const string LockName = "HikCentralProfileSync";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [NonTransactional]
    public static async Task<HikCentralProfileSyncOutcome> Handle(SyncHikCentralProfiles command,
        IServiceScopeFactory scopes, IUtcClock clock, TimeProvider timeProvider,
        IOptions<HikCentralProfileSyncOptions> options, ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var startedAt = clock.UtcNow;
        var settings = options.Value;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        var connection = new SqlConnectionStringBuilder(db.Database.GetConnectionString()) { Pooling = false };
        await using var lockConnection = new SqlConnection(connection.ConnectionString);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(settings.TimeLimitSeconds), timeProvider);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        var token = deadline.Token;
        var path = "database";
        try
        {
            await lockConnection.OpenAsync(token);
            if (!await AcquireAsync(lockConnection, token))
                return new(null, ProfileSyncError.InProgress);

            path = VersionPath;
            var client = scope.ServiceProvider.GetRequiredService<IHikCentralClient>();
            Read(await client.GetVersionAsync(cancellationToken: token));
            path = ListPath;
            var levels = await ReadLevelsAsync(client, settings, token);
            path = "database";
            var result = await SaveAsync(command, startedAt, clock, scopes, levels, null, token);
            return new(result, null);
        }
        catch (Exception error)
        {
            var logger = loggers.CreateLogger("HikCentralIntegration");
            var failure = error as SyncReadFailure;
            var mapped = Classify(failure, path == VersionPath, timeout.IsCancellationRequested);
            Guid? runId = null;
            try
            {
                var result = await SaveAsync(command, startedAt, clock, scopes, null, mapped, CancellationToken.None);
                runId = result.RunId;
            }
            catch (Exception persistenceError)
            {
                loggers.CreateLogger(typeof(SyncHikCentralProfilesHandler)).LogError(
                    "Could not record the failed profile sync ({ErrorType}) for {CorrelationId}.",
                    persistenceError.GetType().Name, command.CorrelationId);
            }
            logger.LogError("Profile sync run {RunId} failed at {Path} ({ErrorCode}, {HikCentralCode}): {Message}",
                runId, path, mapped.Code, failure?.HikCentralCode ?? failure?.Code,
                failure?.Message ?? mapped.Message);
            return new(null, mapped);
        }
    }

    private static ProfileSyncError Classify(SyncReadFailure? failure, bool checkingVersion, bool timedOut)
    {
        if (timedOut)
            return ProfileSyncError.Timeout;
        if (failure is null)
            return ProfileSyncError.Unexpected;
        if (failure.IsAuthenticationFailure)
            return ProfileSyncError.AuthFailed;
        if (failure.Code == HikCentralFailureCodes.InvalidResponse)
            return ProfileSyncError.InvalidResponse;
        return failure.Kind == HikCentralFailureKind.Connection
            ? checkingVersion ? ProfileSyncError.Unreachable : ProfileSyncError.Interrupted
            : ProfileSyncError.Unexpected;
    }

    private static async Task<bool> AcquireAsync(SqlConnection connection, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "sp_getapplock";
        command.CommandType = CommandType.StoredProcedure;
        command.Parameters.AddWithValue("@Resource", LockName);
        command.Parameters.AddWithValue("@LockMode", "Exclusive");
        command.Parameters.AddWithValue("@LockOwner", "Session");
        command.Parameters.AddWithValue("@LockTimeout", 0);
        var result = command.Parameters.Add("@Result", SqlDbType.Int);
        result.Direction = ParameterDirection.ReturnValue;
        await command.ExecuteNonQueryAsync(token);
        return (int)result.Value switch
        {
            >= 0 => true,
            -1 => false,
            _ => throw new InvalidOperationException("The profile sync lock could not be acquired.")
        };
    }

    private static async Task<Dictionary<string, AccessLevel>> ReadLevelsAsync(IHikCentralClient client,
        HikCentralProfileSyncOptions options, CancellationToken token)
    {
        var levels = new Dictionary<string, AccessLevel>(StringComparer.Ordinal);
        var seenPages = new HashSet<string>(StringComparer.Ordinal);
        long rowsRead = 0;
        var expectedTotal = 0;
        for (var pageNo = 1; ; pageNo++)
        {
            var page = Read(await client.ListAccessLevelsAsync(new(pageNo, options.PageSize, options.AccessLevelType),
                cancellationToken: token));
            if (page.Total < 0 || page.List is null)
                throw InvalidResponse();
            expectedTotal = Math.Max(expectedTotal, page.Total);
            if (page.List.Count == 0)
                return rowsRead >= expectedTotal ? levels : throw InvalidResponse();
            foreach (var level in page.List)
            {
                token.ThrowIfCancellationRequested();
                if (level is null || string.IsNullOrWhiteSpace(level.PrivilegeGroupId) || level.PrivilegeGroupId.Length > 64)
                    throw InvalidResponse(JsonSerializer.Serialize(new
                    {
                        page.Total, page.PageNo, page.PageSize,
                        privilegeGroupId = level?.PrivilegeGroupId is null ? null : "[REDACTED]",
                        privilegeGroupIdLength = level?.PrivilegeGroupId?.Length
                    }, Json));
                if (levels.ContainsKey(level.PrivilegeGroupId))
                    continue;
                if (string.IsNullOrWhiteSpace(level.PrivilegeGroupName) || level.PrivilegeGroupName.Length > 32
                    || level.Description?.Length > 128)
                    throw InvalidResponse();
                levels.Add(level.PrivilegeGroupId, level);
            }
            if (!seenPages.Add(JsonSerializer.Serialize(page.List.Select(level => level.PrivilegeGroupId), Json)))
                throw InvalidResponse();
            rowsRead += page.List.Count;
            if (rowsRead >= expectedTotal)
                return levels;
        }
    }

    private static T Read<T>(HikCentralResult<T> result) => result switch
    {
        HikCentralResult<T>.Success success => success.Data,
        HikCentralResult<T>.Failure failure => throw new SyncReadFailure(failure.Kind, failure.Code, failure.Message,
            failure.HikCentralCode, failure.IsAuthenticationFailure),
        _ => throw InvalidResponse()
    };

    private static SyncReadFailure InvalidResponse(string? payload = null) =>
        new(HikCentralFailureKind.Unexpected, HikCentralFailureCodes.InvalidResponse,
            payload is null ? "HikCentral returned an invalid access level list."
                : $"HikCentral returned an invalid access level list: {payload}");

    private static async Task<HikCentralProfileSyncResponse> SaveAsync(SyncHikCentralProfiles command,
        DateTimeOffset startedAt, IUtcClock clock, IServiceScopeFactory scopes, Dictionary<string, AccessLevel>? levels,
        ProfileSyncError? error, CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        var writer = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
        var outbox = scope.ServiceProvider.GetRequiredService<IDbContextOutbox>();
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        outbox.Enroll(db);
        var stored = levels is null ? [] : await db.HikCentralProfiles.ToListAsync(token);
        var endedAt = clock.UtcNow;
        var actor = command.ActorUserId?.ToString() ?? command.ActorEmail;
        var names = levels is null ? new ProfileSyncNames([], [], [], []) : await ReconcileAsync(db, stored, levels, endedAt,
            writer, outbox, command, actor, token);
        var counters = names.Count();
        var successful = levels is not null;
        var run = new HikCentralProfileSyncRun
        {
            StartedAt = startedAt,
            EndedAt = endedAt,
            Origin = command.Origin,
            ActorUserId = command.ActorUserId,
            ActorEmail = command.ActorEmail,
            OriginIp = command.OriginIp,
            OffsetHours = command.OffsetHours,
            Result = successful ? HikCentralSyncResult.Success : HikCentralSyncResult.Error,
            NewCount = counters.New,
            UpdatedCount = counters.Updated,
            UnchangedCount = counters.Unchanged,
            DeletedCount = counters.Deleted,
            ErrorCode = error?.Code,
            ErrorMessage = error?.Message
        };
        db.HikCentralProfileSyncRuns.Add(run);
        var status = successful ? "SUCCESS" : "ERROR";
        var details = JsonSerializer.Serialize(new
        {
            command.ActorUserId, command.ActorEmail, executedAt = endedAt, result = status, counters,
            run.ErrorCode, run.ErrorMessage
        }, Json);
        writer.Append(db, new AuditChange(actor, "PROFILES_SYNCED", nameof(HikCentralProfile), run.Id.ToString(),
            null, details, command.OriginIp, command.CorrelationId));
        await outbox.PublishAsync(new HikCentralProfileSyncFinished(run.Id));
        await outbox.SaveChangesAndFlushMessagesAsync(token);
        return new(run.Id, status, endedAt, counters, names);
    }

    private static async Task<ProfileSyncNames> ReconcileAsync(CatalogsDbContext db, List<HikCentralProfile> stored,
        Dictionary<string, AccessLevel> levels, DateTimeOffset at, IAuditWriter writer, IDbContextOutbox outbox,
        SyncHikCentralProfiles command, string actor, CancellationToken token)
    {
        var added = new List<string>();
        var updated = new List<string>();
        var unchanged = new List<string>();
        var deleted = new List<string>();
        foreach (var profile in stored)
        {
            token.ThrowIfCancellationRequested();
            if (!levels.Remove(profile.HikCentralId, out var level))
            {
                if (profile.SyncState == HikCentralProfileSyncState.Active)
                {
                    profile.SyncState = HikCentralProfileSyncState.DeletedInHikCentral;
                    profile.DeletedAt = at;
                    profile.LastSyncedAt = profile.UpdatedAt = at;
                    deleted.Add(profile.Name);
                }
                continue;
            }

            if (profile.SyncState == HikCentralProfileSyncState.DeletedInHikCentral)
            {
                profile.SyncState = HikCentralProfileSyncState.Active;
                profile.DeletedAt = null;
                profile.ApproversUpdatedAt = null;
                added.Add(level.PrivilegeGroupName);
                writer.Append(db, new AuditChange(actor, "PROFILE_REACTIVATED", nameof(HikCentralProfile),
                    profile.Id.ToString(), null, JsonSerializer.Serialize(new
                    {
                        profile.HikCentralId, name = level.PrivilegeGroupName
                    }, Json), command.OriginIp, command.CorrelationId));
                var reactivated = new HikCentralProfileReactivated(profile.Id);
                await ClearReactivatedProfileApprovers.ApplyAsync(reactivated, db, token);
                await outbox.PublishAsync(reactivated);
            }
            else if (profile.Name != level.PrivilegeGroupName || profile.Description != (level.Description ?? ""))
                updated.Add(level.PrivilegeGroupName);
            else
                unchanged.Add(level.PrivilegeGroupName);
            Refresh(profile, level, at);
        }
        foreach (var level in levels.Values)
        {
            token.ThrowIfCancellationRequested();
            var profile = new HikCentralProfile
            {
                HikCentralId = level.PrivilegeGroupId, Name = level.PrivilegeGroupName, CreatedAt = at,
                UpdatedAt = at, CreatedBySync = true, SyncState = HikCentralProfileSyncState.Active
            };
            Refresh(profile, level, at);
            db.HikCentralProfiles.Add(profile);
            added.Add(profile.Name);
        }

        return new(Sorted(added), Sorted(updated), Sorted(unchanged), Sorted(deleted));
    }

    private static void Refresh(HikCentralProfile profile, AccessLevel level, DateTimeOffset at)
    {
        profile.Name = level.PrivilegeGroupName;
        profile.Description = level.Description ?? "";
        var scheduleName = level.TimeSchedule?.Name;
        profile.SchedulesText = string.IsNullOrWhiteSpace(scheduleName) ? "N/A" : scheduleName.Trim();
        profile.ElementCount = level.ElementList?.Count ?? 0;
        profile.MetadataJson = JsonSerializer.Serialize(new
        {
            level.IsDefault, timeSchedule = new { indexCode = level.TimeSchedule?.IndexCode }, level.ElementList
        }, Json);
        profile.LastSyncedAt = profile.UpdatedAt = at;
    }

    private static string[] Sorted(List<string> names) => names.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    private sealed class SyncReadFailure(HikCentralFailureKind kind, string code, string message, string? hikCentralCode = null,
        bool isAuthenticationFailure = false)
        : Exception(message)
    {
        public HikCentralFailureKind Kind { get; } = kind;
        public string Code { get; } = code;
        public string? HikCentralCode { get; } = hikCentralCode;
        public bool IsAuthenticationFailure { get; } = isAuthenticationFailure;
    }
}

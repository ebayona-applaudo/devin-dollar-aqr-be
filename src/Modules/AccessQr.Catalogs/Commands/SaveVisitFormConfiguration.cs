using System.Text.Json;
using AccessQr.Catalogs.Persistence;
using AccessQr.Catalogs.Queries;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Commands;

public sealed record VisitFormSaveRequest(int? Version, VisitFormFieldUpdate?[]? Fields,
    VisitFormRejectionReasonUpdate?[]? RejectionReasons);
public sealed record VisitFormFieldUpdate(string? Key, bool? Enabled, bool? Required);
public sealed record VisitFormRejectionReasonUpdate(Guid? Id, bool? Active);
public sealed record VisitFormIssue(string Field, string Code);
public sealed record VisitFormSaveResult(VisitFormResult? Value, IReadOnlyList<VisitFormIssue> Issues,
    bool Conflict = false);

public sealed class SaveVisitFormConfiguration(CatalogsDbContext db, IUtcClock clock, IAuditWriter audit)
{
    public const string ConflictCode = "VISIT_FORM_CONFIGURATION_CONFLICT";

    public async Task<VisitFormSaveResult> HandleAsync(VisitFormSaveRequest request, Guid actor,
        string? ipAddress, string correlationId, CancellationToken cancellationToken)
    {
        var configuration = await db.VisitFormConfigurations.Include(row => row.Fields).SingleAsync(cancellationToken);
        var reasons = await db.RejectionReasons.OrderBy(reason => reason.Order)
            .ToDictionaryAsync(reason => reason.Id, cancellationToken);
        var predefined = configuration.Fields.Where(field => field.Predefined)
            .ToDictionary(field => field.Key, StringComparer.Ordinal);
        var updates = new Dictionary<string, VisitFormFieldUpdate>(StringComparer.Ordinal);
        var issues = new List<VisitFormIssue>();
        if (request.Version is null)
            issues.Add(new("version", "INVALID_FIELD"));
        foreach (var update in request.Fields ?? [])
        {
            if (update?.Key is not { } key || !predefined.TryGetValue(key, out var field))
                issues.Add(new("fields", "VISIT_FORM_UNKNOWN_FIELD"));
            else if (!updates.TryAdd(key, update))
                issues.Add(new(key, "VISIT_FORM_DUPLICATE_FIELD"));
            else if (update.Enabled is null || update.Required is null)
                issues.Add(new(key, "INVALID_FIELD"));
            else if (field.Locked && (update.Enabled != true || update.Required != true))
                issues.Add(new(key, "VISIT_FORM_LOCKED_FIELD"));
            else if (update.Enabled == false && update.Required == true)
                issues.Add(new(key, "VISIT_FORM_REQUIRED_DISABLED"));
        }
        foreach (var key in predefined.Keys.Where(key => !updates.ContainsKey(key)))
            issues.Add(new(key, "VISIT_FORM_MISSING_FIELD"));
        var reasonUpdates = new Dictionary<Guid, bool>();
        foreach (var update in request.RejectionReasons ?? [])
        {
            if (update?.Id is not { } id || !reasons.ContainsKey(id) || update.Active is not { } active ||
                !reasonUpdates.TryAdd(id, active))
                issues.Add(new("rejectionReasons", "VISIT_FORM_INVALID_REJECTION_REASONS"));
        }
        if (request.RejectionReasons is null || reasonUpdates.Count != reasons.Count)
            issues.Add(new("rejectionReasons", "VISIT_FORM_INVALID_REJECTION_REASONS"));
        if (reasons.Count > 0 && !issues.Any(issue => issue.Field == "rejectionReasons") &&
            !reasonUpdates.ContainsValue(true))
            issues.Add(new("rejectionReasons", "VISIT_FORM_REJECTION_REASON_REQUIRED"));
        if (issues.Count > 0)
            return new(null, issues.Distinct().ToArray());

        if (request.Version != configuration.Version)
            return new(null, [], Conflict: true);

        var before = new List<object>();
        var after = new List<object>();
        foreach (var (key, update) in updates)
        {
            var field = predefined[key];
            var enabled = update.Enabled!.Value;
            var required = update.Required!.Value;
            if (field.Enabled == enabled && field.Required == required)
                continue;
            before.Add(new FieldFlags(key, field.Enabled, field.Required));
            after.Add(new FieldFlags(key, enabled, required));
            field.SetFlags(enabled, required);
        }
        foreach (var (id, reason) in reasons)
        {
            var active = reasonUpdates[id];
            if (reason.Active == active)
                continue;
            before.Add(new RejectionReasonFlags(id, reason.Name, reason.Active));
            after.Add(new RejectionReasonFlags(id, reason.Name, active));
            reason.SetActive(active);
        }
        if (before.Count > 0)
        {
            configuration.RecordUpdate(clock.UtcNow, actor);
            audit.Append(db, new AuditChange(actor.ToString(), "VISIT_FORM_CONFIGURATION_UPDATED",
                nameof(Domain.VisitFormConfiguration), configuration.Id.ToString(),
                JsonSerializer.Serialize(before, JsonSerializerOptions.Web),
                JsonSerializer.Serialize(after, JsonSerializerOptions.Web), ipAddress, correlationId));
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                return new(null, [], Conflict: true);
            }
        }

        return new(VisitFormResult.From(configuration, reasons.Values), []);
    }

    private sealed record FieldFlags(string Key, bool Enabled, bool Required);
    private sealed record RejectionReasonFlags(Guid Id, string Name, bool Active);
}

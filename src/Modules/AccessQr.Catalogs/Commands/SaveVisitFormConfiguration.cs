using System.Text.Json;
using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.Catalogs.Queries;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Commands;

public sealed record VisitFormSaveRequest(int? Version, VisitFormFieldUpdate?[]? Fields,
    JsonElement? MaxVisitorsPerRequest, VisitFormRejectionReasonUpdate?[]? RejectionReasons,
    VisitFormCustomFieldUpdate?[]? CustomFields = null);
public sealed record VisitFormFieldUpdate(string? Key, bool? Enabled, bool? Required);
public sealed record VisitFormRejectionReasonUpdate(Guid? Id, bool? Active);
public sealed record VisitFormCustomFieldUpdate(Guid? Id, string? Section, string? Name, string? Type,
    bool? Enabled, bool? Required);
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
            .ToDictionary(field => field.Key!, StringComparer.Ordinal);
        var custom = configuration.Fields.Where(field => !field.Predefined && field.DeletedAt is null)
            .ToDictionary(field => field.Id);
        var updates = new Dictionary<string, VisitFormFieldUpdate>(StringComparer.Ordinal);
        var issues = new List<VisitFormIssue>();
        var maxVisitors = ValidateMaxVisitors(request.MaxVisitorsPerRequest, issues);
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
        if (request.CustomFields is not null)
            ValidateCustomFields(request.CustomFields, custom, predefined.Values, issues);
        if (issues.Count > 0)
            return new(null, issues.Distinct().ToArray());

        if (request.Version != configuration.Version)
            return new(null, [], Conflict: true);

        var before = new List<object>();
        var after = new List<object>();
        var now = clock.UtcNow;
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
        if (request.CustomFields is not null)
        {
            var order = configuration.Fields.Max(field => field.Order);
            foreach (var update in request.CustomFields)
            {
                var name = update!.Name!.Trim();
                var enabled = update.Enabled!.Value;
                var required = update.Required!.Value;
                if (update.Id is { } id)
                {
                    var field = custom[id];
                    custom.Remove(id);
                    if (field.Name == name && field.Enabled == enabled && field.Required == required)
                        continue;
                    before.Add(CustomSnapshot(field));
                    field.Rename(name);
                    field.SetFlags(enabled, required);
                    after.Add(CustomSnapshot(field));
                }
                else
                {
                    var field = VisitFormField.CreateCustom(configuration.Id, update.Section!, name, update.Type!,
                        ++order, now);
                    field.SetFlags(enabled, required);
                    configuration.Fields.Add(field);
                    db.Add(field);
                    after.Add(CustomSnapshot(field));
                }
            }
            foreach (var field in custom.Values)
            {
                before.Add(CustomSnapshot(field));
                field.Delete(now);
            }
        }

        if (maxVisitors != configuration.MaxVisitorsPerRequest)
        {
            before.Add(new { configuration.MaxVisitorsPerRequest });
            after.Add(new { MaxVisitorsPerRequest = maxVisitors });
        }

        if (before.Count > 0 || after.Count > 0)
        {
            configuration.RecordUpdate(now, actor, maxVisitors);
            audit.Append(db, new AuditChange(actor.ToString(), "VISIT_FORM_CONFIGURATION_UPDATED",
                nameof(VisitFormConfiguration), configuration.Id.ToString(),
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

    private static void ValidateCustomFields(VisitFormCustomFieldUpdate?[] updates,
        Dictionary<Guid, VisitFormField> stored, IEnumerable<VisitFormField> predefined, List<VisitFormIssue> issues)
    {
        var names = predefined.Select(field => field.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<Guid>();
        for (var index = 0; index < updates.Length; index++)
        {
            var update = updates[index];
            var path = $"customFields[{index}]";
            if (update is null)
            {
                issues.Add(new(path, "INVALID_FIELD"));
                continue;
            }

            var name = update.Name?.Trim();
            if (string.IsNullOrEmpty(name))
                issues.Add(new($"{path}.name", "VISIT_FORM_NAME_REQUIRED"));
            else if (update.Name!.Length > 100)
                issues.Add(new($"{path}.name", "VISIT_FORM_NAME_TOO_LONG"));
            else if (!names.Add(name))
                issues.Add(new($"{path}.name", "VISIT_FORM_DUPLICATE_NAME"));

            var typeError = string.IsNullOrWhiteSpace(update.Type) ? "VISIT_FORM_TYPE_REQUIRED"
                : update.Type is not ("TEXT" or "DATE" or "NUMBER") ? "INVALID_FIELD" : null;
            if (typeError is not null)
                issues.Add(new($"{path}.type", typeError));
            if (update.Enabled is null)
                issues.Add(new($"{path}.enabled", "INVALID_FIELD"));
            if (update.Required is null)
                issues.Add(new($"{path}.required", "INVALID_FIELD"));
            else if (update.Enabled == false && update.Required == true)
                issues.Add(new($"{path}.required", "VISIT_FORM_REQUIRED_DISABLED"));

            if (update.Id is { } id)
            {
                if (!stored.TryGetValue(id, out var field))
                    issues.Add(new($"{path}.id", "VISIT_FORM_UNKNOWN_FIELD"));
                else if (!ids.Add(id))
                    issues.Add(new($"{path}.id", "VISIT_FORM_DUPLICATE_FIELD"));
                else if (typeError is null && (field.Section != update.Section || field.Type != update.Type))
                    issues.Add(new(field.Section != update.Section ? $"{path}.section" : $"{path}.type",
                        "VISIT_FORM_CUSTOM_IMMUTABLE"));
            }
            else if (update.Section is not ("BASIC" or "VISIT_DETAILS"))
                issues.Add(new($"{path}.section", "INVALID_FIELD"));
        }
    }

    private static object CustomSnapshot(VisitFormField field) =>
        new { field.Id, field.Section, field.Name, field.Type, field.Enabled, field.Required };

    private static int ValidateMaxVisitors(JsonElement? value, List<VisitFormIssue> issues)
    {
        const string field = "maxVisitorsPerRequest";
        if (value is null)
            issues.Add(new(field, "VISIT_FORM_MAX_VISITORS_REQUIRED"));
        else if (value.Value.ValueKind != JsonValueKind.Number || !value.Value.TryGetInt32(out var count))
            issues.Add(new(field, "VISIT_FORM_MAX_VISITORS_INTEGER"));
        else if (count <= 0)
            issues.Add(new(field, "VISIT_FORM_MAX_VISITORS_POSITIVE"));
        else
            return count;
        return 0;
    }

    private sealed record FieldFlags(string Key, bool Enabled, bool Required);
    private sealed record RejectionReasonFlags(Guid Id, string Name, bool Active);
}

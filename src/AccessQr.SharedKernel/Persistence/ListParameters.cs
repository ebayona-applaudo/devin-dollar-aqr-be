using System.Globalization;
using AccessQr.SharedKernel.Options;
using FluentValidation;
using FluentValidation.Results;

namespace AccessQr.SharedKernel.Persistence;

public sealed record ListPage(int Page = 1, int PageSize = 10, string? SortBy = null, bool Descending = false);

public sealed class ListPageValidator : AbstractValidator<ListPage>
{
    public ListPageValidator(IEnumerable<string> sortKeys)
    {
        var keys = sortKeys.ToArray();
        RuleFor(value => value.Page).GreaterThanOrEqualTo(1)
            .WithMessage("page must be 1 or more.").OverridePropertyName("page");
        RuleFor(value => value.PageSize).Must(size => size is 10 or 25 or 50)
            .WithMessage("pageSize must be one of: 10, 25, 50.").OverridePropertyName("pageSize");
        RuleFor(value => value.SortBy).Must(key => key is null || keys.Contains(key, StringComparer.OrdinalIgnoreCase))
            .WithMessage($"sortBy must be one of: {string.Join(", ", keys)}.").OverridePropertyName("sortBy");
    }
}

public sealed class ListValidationException(IEnumerable<ValidationFailure> errors) : ValidationException(errors);

public sealed class ListParameters(IEnumerable<KeyValuePair<string, string[]>> values)
{
    private readonly Dictionary<string, string[]> _values = new(values, StringComparer.OrdinalIgnoreCase);

    public ListPage ReadPage(IEnumerable<string> sortKeys)
    {
        var page = new ListPage(
            Integer("page", "page must be 1 or more.") ?? 1,
            Integer("pageSize", "pageSize must be one of: 10, 25, 50.") ?? 10,
            Text("sortBy"),
            FixedValue("sortOrder", "asc", "desc") == "desc");
        var validation = new ListPageValidator(sortKeys).Validate(page);
        if (!validation.IsValid)
            throw new ListValidationException(validation.Errors);
        return page;
    }

    public ListPage ReadSort(IEnumerable<string> sortKeys)
    {
        var sort = new ListPage(SortBy: Text("sortBy"), Descending: FixedValue("sortOrder", "asc", "desc") == "desc");
        var validation = new ListPageValidator(sortKeys).Validate(sort);
        if (!validation.IsValid)
            throw new ListValidationException(validation.Errors);
        return sort;
    }

    public string? Text(string field)
    {
        if (!_values.TryGetValue(field, out var values))
            return null;
        if (values.Length != 1)
            throw Invalid(field, $"{field} must have a single value.");
        return values[0];
    }

    public string[] FixedValues(string field, params string[] allowed)
    {
        if (!_values.TryGetValue(field, out var supplied))
            return [];
        return supplied.Select(value => allowed.FirstOrDefault(option =>
                   option.Equals(value, StringComparison.OrdinalIgnoreCase))
               ?? throw Invalid(field, $"{field} must be one of: {string.Join(", ", allowed)}."))
            .Distinct(StringComparer.Ordinal).ToArray();
    }

    public async Task<string[]> FixedValuesAsync(string field, IOptionListRegistry registry, string optionListKey,
        CancellationToken cancellationToken = default)
    {
        if (!_values.ContainsKey(field))
            return [];
        var options = await registry.GetAsync(optionListKey, cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException($"Option list '{optionListKey}' is not registered.");
        return FixedValues(field, options.Select(option => option.Value).ToArray());
    }

    public string? FixedValue(string field, params string[] allowed)
    {
        _ = Text(field);
        return FixedValues(field, allowed).SingleOrDefault();
    }

    public (int? Minimum, int? Maximum) NumericRange(string minField, string maxField)
    {
        var min = NonNegative(minField);
        var max = NonNegative(maxField);
        if (min > max)
            throw Invalid(minField, $"{minField} must be less than or equal to {maxField}.");
        return (min, max);
    }

    public (DateOnly? From, DateOnly? To) DateRange(string fromField, string toField)
    {
        var from = Date(fromField);
        var to = Date(toField);
        if (from > to)
            throw Invalid(fromField, $"{fromField} must be on or before {toField}.");
        return (from, to);
    }

    private int? NonNegative(string field)
    {
        var message = $"{field} must be 0 or more.";
        var value = Integer(field, message);
        return value < 0 ? throw Invalid(field, message) : value;
    }

    private int? Integer(string field, string message) =>
        Text(field) is not { } value ? null
        : int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed) ? parsed
        : throw Invalid(field, message);

    private DateOnly? Date(string field) =>
        Text(field) is not { } value ? null
        : DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : throw Invalid(field, $"{field} must be a date in yyyy-MM-dd format.");

    public static ListValidationException Invalid(string field, string message) =>
        new([new ValidationFailure(field, message)]);
}

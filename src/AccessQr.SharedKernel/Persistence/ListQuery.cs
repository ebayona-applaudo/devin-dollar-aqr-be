using System.Linq.Expressions;
using AccessQr.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.SharedKernel.Persistence;

public sealed record Pagination(int CurrentPage, int PageSize, int TotalRecords, int TotalPages);

public static class ListQuery
{
    public const string TextCollation = "Latin1_General_100_CI_AS";

    public static string LiteralContainsPattern(string value) =>
        "%" + value.Replace("~", "~~", StringComparison.Ordinal)
            .Replace("%", "~%", StringComparison.Ordinal)
            .Replace("_", "~_", StringComparison.Ordinal)
            .Replace("[", "~[", StringComparison.Ordinal)
            .Replace("]", "~]", StringComparison.Ordinal) + "%";

    public static IQueryable<T> WhereTextContains<T>(this IQueryable<T> source,
        Expression<Func<T, string>> selector, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return source;
        var pattern = LiteralContainsPattern(value);
        return source.Where(Compose(selector,
            text => EF.Functions.Like(EF.Functions.Collate(text, TextCollation), pattern, "~")));
    }

    public static IQueryable<T> WhereFixedValues<T, TValue>(this IQueryable<T> source,
        Expression<Func<T, TValue>> selector, TValue[] values) =>
        values.Length == 0 ? source : source.Where(Compose(selector, value => values.Contains(value)));

    public static IQueryable<T> WhereRange<T, TValue>(this IQueryable<T> source,
        Expression<Func<T, TValue>> selector, TValue? minimum, TValue? maximum) where TValue : struct
    {
        if (minimum is { } min)
            source = source.Where(Expression.Lambda<Func<T, bool>>(
                Expression.GreaterThanOrEqual(selector.Body, Expression.Constant(min)), selector.Parameters));
        if (maximum is { } max)
            source = source.Where(Expression.Lambda<Func<T, bool>>(
                Expression.LessThanOrEqual(selector.Body, Expression.Constant(max)), selector.Parameters));
        return source;
    }

    public static (DateTimeOffset? From, DateTimeOffset? To) ToUtcRange(UserTimeOffset offset,
        (DateOnly? From, DateOnly? To) range, string fromField, string toField)
    {
        DateTimeOffset? from = null;
        DateTimeOffset? to = null;
        if (range.From is { } start)
        {
            try { from = offset.ToUtcDateRange(start, start).StartUtc; }
            catch (ArgumentOutOfRangeException) { throw InvalidDate(fromField); }
        }
        if (range.To is { } end)
        {
            try { to = offset.ToUtcDateRange(end, end).EndUtc.AddTicks(TimeSpan.TicksPerMillisecond - 1); }
            catch (ArgumentOutOfRangeException) { throw InvalidDate(toField); }
        }
        return (from, to);
    }

    private static ListValidationException InvalidDate(string field) =>
        ListParameters.Invalid(field, $"{field} is outside the supported UTC date range.");

    public static Func<IQueryable<T>, bool, IOrderedQueryable<T>> Sort<T, TValue>(
        Expression<Func<T, TValue>> selector) => (query, descending) =>
        descending ? query.OrderByDescending(selector) : query.OrderBy(selector);

    public static Func<IQueryable<T>, bool, IOrderedQueryable<T>> TextSort<T>(
        Expression<Func<T, string>> selector) =>
        Sort(Compose(selector, text => EF.Functions.Collate(text, TextCollation)));

    public static Func<IQueryable<T>, bool, IOrderedQueryable<T>> LowestTextSort<T>(
        Expression<Func<T, IEnumerable<string>>> selector) =>
        Sort(Compose(selector, values => values.Select(value => value.ToUpper()).Min()));

    public static async Task<(Pagination Pagination, T[] Items)> ReadAsync<T>(IQueryable<T> source,
        ListPage page, IReadOnlyDictionary<string, Func<IQueryable<T>, bool, IOrderedQueryable<T>>> sorts,
        string defaultSort, bool defaultDescending, Expression<Func<T, Guid>> id, CancellationToken cancellationToken)
    {
        var total = await source.CountAsync(cancellationToken);
        var offset = (long)(page.Page - 1) * page.PageSize;
        var pagination = new Pagination(page.Page, page.PageSize, total,
            (int)Math.Ceiling(total / (double)page.PageSize));
        if (offset >= total)
            return (pagination, []);

        var items = await Order(source, page, sorts, defaultSort, defaultDescending, id)
            .Skip((int)offset).Take(page.PageSize).ToArrayAsync(cancellationToken);
        return (pagination, items);
    }

    public static IOrderedQueryable<T> Order<T>(IQueryable<T> source, ListPage page,
        IReadOnlyDictionary<string, Func<IQueryable<T>, bool, IOrderedQueryable<T>>> sorts,
        string defaultSort, bool defaultDescending, Expression<Func<T, Guid>> id) =>
        sorts[page.SortBy ?? defaultSort](source, page.SortBy is null ? defaultDescending : page.Descending)
            .ThenBy(id);

    private static Expression<Func<T, TResult>> Compose<T, TValue, TResult>(
        Expression<Func<T, TValue>> selector, Expression<Func<TValue, TResult>> expression) =>
        Expression.Lambda<Func<T, TResult>>(
            new ReplaceParameter(expression.Parameters[0], selector.Body).Visit(expression.Body), selector.Parameters);

    private sealed class ReplaceParameter(ParameterExpression parameter, Expression value) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) =>
            node == parameter ? value : base.VisitParameter(node);
    }
}

using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AccessQr.Notifications;

public sealed partial class EmailTemplate
{
    private readonly List<Part> _parts = [];

    private EmailTemplate() { }

    public static EmailTemplate Parse(string text)
    {
        var template = new EmailTemplate();
        var parts = template._parts;
        var blocks = new Stack<(string Kind, List<Part> Parent)>();
        var position = 0;
        foreach (Match token in Tokens().Matches(text))
        {
            var literal = text[position..token.Index];
            if (literal.Length > 0)
                parts.Add(new Literal(literal));

            var tag = token.Groups[1].Value.Trim();
            if (tag.StartsWith('/'))
            {
                if (!blocks.TryPop(out var open) || tag[1..] != open.Kind)
                    throw new FormatException("Mismatched email template block.");
                parts = open.Parent;
            }
            else if (tag.StartsWith("#each ", StringComparison.Ordinal) ||
                     tag.StartsWith("#if ", StringComparison.Ordinal))
            {
                var separator = tag.IndexOf(' ');
                var kind = tag[1..separator];
                var path = ParsePath(tag[(separator + 1)..].Trim());
                var children = new List<Part>();
                if (blocks.Count == 32)
                    throw new FormatException("Email template blocks are nested too deeply.");
                parts.Add(new Block(kind, path, children));
                blocks.Push((kind, parts));
                parts = children;
            }
            else
                parts.Add(new Placeholder(ParsePath(tag)));

            position = token.Index + token.Length;
        }

        var tail = text[position..];
        if (blocks.Count != 0 || tail.Contains("{{", StringComparison.Ordinal))
            throw new FormatException("Unclosed email template expression.");
        if (tail.Length > 0)
            parts.Add(new Literal(tail));
        return template;
    }

    public string Render(JsonElement data, int offsetHours, bool html)
    {
        var result = new StringBuilder();
        RenderParts(_parts, data, data, TimeSpan.FromHours(offsetHours), html, result);
        return result.ToString();
    }

    private static void RenderParts(List<Part> parts, JsonElement scope, JsonElement root, TimeSpan offset,
        bool html, StringBuilder output)
    {
        foreach (var part in parts)
        {
            switch (part)
            {
                case Literal literal:
                    output.Append(literal.Text);
                    break;
                case Placeholder placeholder:
                    var text = Format(Resolve(placeholder.Path, scope, root), offset);
                    output.Append(html ? HtmlEncoder.Default.Encode(text) : text);
                    break;
                case Block { Kind: "if" } condition:
                    if (IsTrue(Resolve(condition.Path, scope, root)))
                        RenderParts(condition.Children, scope, root, offset, html, output);
                    break;
                case Block loop:
                    var items = Resolve(loop.Path, scope, root);
                    if (items.ValueKind == JsonValueKind.Array)
                        foreach (var item in items.EnumerateArray())
                            RenderParts(loop.Children, item, root, offset, html, output);
                    break;
            }
        }
    }

    private static string Format(JsonElement value, TimeSpan offset) => value.ValueKind switch
    {
        JsonValueKind.String when value.TryGetDateTimeOffset(out var date)
                                  && IsUtcTimestamp(value.GetString()!) =>
            date.ToOffset(offset).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture),
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "Sí",
        JsonValueKind.False => "No",
        _ => ""
    };

    private static bool IsUtcTimestamp(string value) =>
        value.EndsWith('Z') || value.EndsWith("+00:00", StringComparison.Ordinal);

    private static bool IsTrue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False => false,
        JsonValueKind.Array => value.GetArrayLength() > 0,
        JsonValueKind.String => value.GetString()!.Length > 0,
        JsonValueKind.Number => value.GetDouble() != 0,
        _ => true
    };

    private static JsonElement Resolve(string[] path, JsonElement scope, JsonElement root)
    {
        var value = path[0] == "root" ? root : scope;
        var start = path[0] is "root" or "this" ? 1 : 0;
        for (var i = start; i < path.Length; i++)
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(path[i], out value))
                return default;
        return value;
    }

    private static string[] ParsePath(string tag) => PropertyPath().IsMatch(tag)
        ? tag.Split('.')
        : throw new FormatException("Unsupported email template expression.");

    [GeneratedRegex(@"\{\{([\s\S]*?)\}\}")]
    private static partial Regex Tokens();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*\z")]
    private static partial Regex PropertyPath();

    private abstract record Part;
    private sealed record Literal(string Text) : Part;
    private sealed record Placeholder(string[] Path) : Part;
    private sealed record Block(string Kind, string[] Path, List<Part> Children) : Part;
}

using System.Text.Json;
using AccessQr.Notifications;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class EmailTemplateTests
{
    [Fact]
    public void Renders_placeholders_loops_and_conditions_in_Spanish_with_html_encoding()
    {
        var template = EmailTemplate.Parse("""
            {{#if confirmed}}{{date}} {{confirmed}}:{{#each guests}} <b>{{name}}</b>{{/each}}{{/if}}{{#if hidden}}NO{{/if}}
            """);
        var data = JsonSerializer.SerializeToElement(new
        {
            confirmed = true,
            hidden = false,
            date = new DateTimeOffset(2026, 12, 10, 3, 30, 0, TimeSpan.Zero),
            guests = new[] { new { name = "<Ana>" }, new { name = "Paz & Sol" } }
        });

        Assert.Equal("09/12/2026 21:30 S&#xED;: <b>&lt;Ana&gt;</b> <b>Paz &amp; Sol</b>", template.Render(data, -6, html: true));
    }

    [Theory]
    [InlineData("{{ include 'something' }}")]
    [InlineData("{{ user.ToString() }}")]
    [InlineData("{{#if user == 'ana'}}texto{{/if}}")]
    [InlineData("{{#each guests}}{{/if}}")]
    [InlineData("{{#if user}}")]
    [InlineData("{{{raw}}}")]
    [InlineData("{{ value ")]
    public void Refuses_unsupported_or_malformed_template_expressions(string text) =>
        Assert.Throws<FormatException>(() => EmailTemplate.Parse(text));
}

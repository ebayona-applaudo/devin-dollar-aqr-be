using System.Net;
using System.Text.Json;
using AccessQr.Notifications;
using AccessQr.Notifications.Persistence.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class InvitationEmailTemplateTests
{
    private const string WebAppLink = "https://web.example.test/invitacion/building";
    private const string ActivationLink = "https://web.example.test/activate?token=example";

    [Fact]
    public void Building_invitation_lists_buildings_and_explains_corporate_sign_in()
    {
        var html = Render("BUILDING_ADMIN_INVITATION", new
        {
            firstName = "Beatriz", lastName = "Hernández", recipientEmail = "building.admin@dollarcity.com",
            link = WebAppLink, hasBuildings = true, noBuildings = false,
            buildings = new[] { new InvitationBuilding("ED-001", "Centro", "Principal"),
                new InvitationBuilding("ED-002", "Norte", "Secundario") }
        });

        Assert.Contains("ED-001 – Centro (Principal)", html);
        Assert.Contains("ED-002 – Norte (Secundario)", html);
        Assert.DoesNotContain("Aún no tienes edificios asignados.", html);
        Assert.Contains($"href=\"{WebAppLink}\"", html);
        Assert.Contains($">{WebAppLink}</p>", html);
        Assert.Contains("Tu usuario: building.admin@dollarcity.com", html);
        Assert.Contains("No necesitas crear una contraseña.", html);
        Assert.DoesNotContain("contraseña", html.Replace("No necesitas crear una contraseña.", ""));
    }

    [Fact]
    public void Building_invitation_handles_no_assignments()
    {
        var html = Render("BUILDING_ADMIN_INVITATION", new
        {
            hasBuildings = false, noBuildings = true, buildings = Array.Empty<InvitationBuilding>()
        });
        Assert.Contains("Aún no tienes edificios asignados.", html);
        Assert.DoesNotContain("Edificios asignados:", html);
        Assert.DoesNotContain("<li>", html);
    }

    [Fact]
    public void Tenant_invitation_shows_company_tenant_and_expiry_in_request_time_zone()
    {
        var html = Render("TENANT_ADMIN_INVITATION", new
        {
            companyName = "Paz y Sol", tenantCode = "TNT-001", buildingName = "Centro",
            expiresAt = "2026-12-17T03:30:00.0000000+00:00"
        });
        Assert.Contains("Paz y Sol (TNT-001), edificio Centro", html);
        Assert.Contains("vence el 16/12/2026 21:30", html);
    }

    [Fact]
    public void External_host_invitation_greets_the_recipient_and_includes_the_activation_link()
    {
        var (subject, _) = Template("EXTERNAL_HOST_INVITATION");
        Assert.Equal("Activa tu cuenta en AccessQR", subject);
        var html = Render("EXTERNAL_HOST_INVITATION", new
        {
            firstName = "Ana", lastName = "Pérez", companyName = "Paz y Sol", link = ActivationLink
        });
        Assert.Contains("Hola Ana Pérez:", WebUtility.HtmlDecode(html));
        Assert.Contains($"href=\"{ActivationLink}\"", html);
    }

    [Fact]
    public void User_values_are_html_encoded()
    {
        var html = Render("EXTERNAL_HOST_INVITATION", new
        {
            firstName = "<img>", companyName = "Paz & Sol", link = "https://web.example.test/activate?code=\"example\"&id=1"
        });
        Assert.Contains("&lt;img&gt;", html);
        Assert.DoesNotContain("<img>", html);
        Assert.Contains("Paz &amp; Sol", html);
        Assert.Contains("href=\"https://web.example.test/activate?code=&quot;example&quot;&amp;id=1\"", html);
    }

    [Theory]
    [InlineData("BUILDING_ADMIN_INVITATION")]
    [InlineData("TENANT_ADMIN_INVITATION")]
    [InlineData("EXTERNAL_HOST_INVITATION")]
    public void Seeded_template_parses_and_never_mentions_a_temporary_password(string type)
    {
        var (subject, html) = Template(type);
        Assert.DoesNotContain("contraseña temporal", subject, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("contraseña temporal", html, StringComparison.OrdinalIgnoreCase);
        _ = EmailTemplate.Parse(subject);
        _ = EmailTemplate.Parse(html);
    }

    private static string Render(string type, object model) =>
        EmailTemplate.Parse(Template(type).Html).Render(JsonSerializer.SerializeToElement(model), -6, html: true);

    private static (string Subject, string Html) Template(string type)
    {
        var seed = Assert.Single(new AddInvitationEmails().UpOperations.OfType<InsertDataOperation>());
        Assert.Equal(3, seed.Values.GetLength(0));
        var typeColumn = Array.IndexOf(seed.Columns, "Type");
        var row = Assert.Single(Enumerable.Range(0, 3), row => Equals(type, seed.Values[row, typeColumn]));
        Assert.Equal(7, Assert.IsType<Guid>(seed.Values[row, Array.IndexOf(seed.Columns, "Id")]).Version);
        Assert.Equal(1, seed.Values[row, Array.IndexOf(seed.Columns, "Version")]);
        Assert.Equal("Equipo AccessQR", seed.Values[row, Array.IndexOf(seed.Columns, "Author")]);
        return ((string)seed.Values[row, Array.IndexOf(seed.Columns, "Subject")]!,
            (string)seed.Values[row, Array.IndexOf(seed.Columns, "HtmlBody")]!);
    }
}

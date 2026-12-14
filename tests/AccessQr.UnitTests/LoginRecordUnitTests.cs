using AccessQr.Audit.Commands;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Queries;
using AccessQr.SharedKernel.Audit;
using Microsoft.Extensions.Options;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class LoginRecordUnitTests
{
    private static LoginPlatformResolver CreateResolver(Dictionary<string, string>? map = null) =>
        new(Options.Create(map is null ? new LoginPlatformOptions() : new LoginPlatformOptions { ClientPlatforms = map }));

    [Fact]
    public void Platform_falls_back_to_audience_when_azp_is_unknown_and_to_BackOffice_when_neither_is_known()
    {
        var resolver = CreateResolver();

        Assert.Equal(LoginPlatforms.WebApp,
            resolver.ResolvePlatform("unknown-client", ["accessqr-api", "accessqr-webapp"]));
        Assert.Equal(LoginPlatforms.BackOffice,
            resolver.ResolvePlatform("unknown-client", ["accessqr-api", "other-audience"]));
        Assert.Equal(LoginPlatforms.WebApp,
            resolver.ResolvePlatform(null, ["accessqr-webapp"]));
        Assert.Equal(LoginPlatforms.BackOffice,
            resolver.ResolvePlatform("accessqr-backoffice", ["accessqr-webapp"]));
        Assert.Equal(LoginPlatforms.WebApp,
            resolver.ResolvePlatform("accessqr-webapp", ["accessqr-backoffice"]));
    }

    [Fact]
    public void Platform_uses_configured_client_mapping()
    {
        var resolver = CreateResolver(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["custom-bo"] = LoginPlatforms.BackOffice,
            ["custom-web"] = LoginPlatforms.WebApp
        });

        Assert.Equal(LoginPlatforms.WebApp, resolver.ResolvePlatform("custom-web", []));
        Assert.Equal(LoginPlatforms.BackOffice, resolver.ResolvePlatform("custom-bo", []));
    }

    [Fact]
    public void Authentication_method_is_SSO_AD_with_identity_provider_and_EXTERNAL_CREDENTIALS_without()
    {
        Assert.Equal(AuthenticationMethods.SsoAd, LoginPlatformResolver.ResolveAuthenticationMethod("microsoft"));
        Assert.Equal(AuthenticationMethods.ExternalCredentials, LoginPlatformResolver.ResolveAuthenticationMethod(null));
        Assert.Equal(AuthenticationMethods.ExternalCredentials, LoginPlatformResolver.ResolveAuthenticationMethod("   "));
    }

    [Fact]
    public void User_code_lookup_picks_backoffice_code_for_BackOffice_and_webapp_code_for_WebApp()
    {
        Assert.Equal("DC-001",
            LoginUserCodeSelector.SelectCode(LoginPlatforms.WebApp, "1001", ["DC-001"], "dual@dollarcity.com"));
        Assert.Equal("1001",
            LoginUserCodeSelector.SelectCode(LoginPlatforms.BackOffice, "1001", ["DC-001"], "dual@dollarcity.com"));
    }

    [Fact]
    public void User_code_lookup_picks_lowest_ADM_code_and_follows_ADM_then_DC_then_ANF_priority()
    {
        Assert.Equal("ADM-001",
            LoginUserCodeSelector.SelectCode(LoginPlatforms.WebApp, "1001", ["ADM-003", "ADM-001"], "admin@dollarcity.com"));
        Assert.Equal("ADM-002",
            LoginUserCodeSelector.SelectCode(LoginPlatforms.WebApp, null, ["ADM-010", "ADM-002"], "admin@dollarcity.com"));
        Assert.Equal("ADM-005",
            LoginUserCodeSelector.SelectCode(LoginPlatforms.WebApp, "1001", ["ANF-001", "DC-001", "ADM-005"], "u@dollarcity.com"));
        Assert.Equal("DC-002",
            LoginUserCodeSelector.SelectCode(LoginPlatforms.WebApp, "1001", ["ANF-001", "DC-002"], "u@dollarcity.com"));
        Assert.Equal("ANF-007",
            LoginUserCodeSelector.SelectCode(LoginPlatforms.WebApp, null, ["ANF-007"], "ext@example.com"));
        Assert.Equal("no.code@example.com",
            LoginUserCodeSelector.SelectCode(LoginPlatforms.WebApp, "1001", [], "no.code@example.com"));
        Assert.Equal("no.code@dollarcity.com",
            LoginUserCodeSelector.SelectCode(LoginPlatforms.BackOffice, null, ["DC-001"], "no.code@dollarcity.com"));
    }

    [Fact]
    public void Purge_schedule_picks_next_daily_utc_slot()
    {
        var purgeTime = new TimeOnly(3, 0);
        var before = new DateTimeOffset(2026, 12, 14, 2, 30, 0, TimeSpan.Zero);
        var after = new DateTimeOffset(2026, 12, 14, 3, 0, 0, TimeSpan.Zero);

        var nextSameDay = LoginRecordPurgeSchedule.NextRunUtc(before, purgeTime);
        var nextTomorrow = LoginRecordPurgeSchedule.NextRunUtc(after, purgeTime);

        Assert.Equal(new DateTimeOffset(2026, 12, 14, 3, 0, 0, TimeSpan.Zero), nextSameDay);
        Assert.Equal(TimeSpan.Zero, nextSameDay.Offset);
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 3, 0, 0, TimeSpan.Zero), nextTomorrow);
        Assert.Equal(TimeSpan.Zero, nextTomorrow.Offset);
    }
}

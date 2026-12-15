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

    [Fact]
    public void User_agent_normalization_uses_fallback_and_truncates_to_512_chars()
    {
        Assert.Equal("unknown", LoginUserAgents.Normalize(null));
        Assert.Equal("unknown", LoginUserAgents.Normalize("   "));
        Assert.Equal("Desconocido", LoginUserAgents.Normalize("", LoginUserAgents.KeycloakEvent));
        Assert.Equal("Test-Agent/1.0", LoginUserAgents.Normalize("  Test-Agent/1.0  "));
        var longAgent = new string('a', 600);
        Assert.Equal(512, LoginUserAgents.Normalize(longAgent).Length);
    }

    [Fact]
    public void Keycloak_event_mapper_maps_known_login_errors_and_ignores_others()
    {
        var time = DateTimeOffset.Parse("2026-12-14T20:00:00Z").ToUnixTimeMilliseconds();

        var emptyUser = KeycloakLoginEventMapper.Map(new KeycloakAdminEvent(
            "ev-1", time, "LOGIN_ERROR", "accessqr-webapp", null, "198.51.100.1", "user_not_found",
            new Dictionary<string, string> { ["username"] = "   " }));
        Assert.NotNull(emptyUser);
        Assert.Equal(LoginResults.FailedEmptyField, emptyUser.Result);
        Assert.Equal(string.Empty, emptyUser.Email);
        Assert.Equal(LoginUserAgents.KeycloakEvent, emptyUser.UserAgent);
        Assert.Equal(AuthenticationMethods.ExternalCredentials, emptyUser.AuthenticationMethod);

        var wrongPassword = KeycloakLoginEventMapper.Map(new KeycloakAdminEvent(
            "ev-2", time, "LOGIN_ERROR", "accessqr-webapp", "kc-1", "198.51.100.2", "invalid_user_credentials",
            new Dictionary<string, string> { ["username"] = "tenant.admin@example.com" }));
        Assert.NotNull(wrongPassword);
        Assert.Equal(LoginResults.InvalidCredentials, wrongPassword.Result);
        Assert.Equal("tenant.admin@example.com", wrongPassword.Email);

        var unknownEmail = KeycloakLoginEventMapper.Map(new KeycloakAdminEvent(
            "ev-3", time, "LOGIN_ERROR", "accessqr-webapp", null, "198.51.100.3", "user_not_found",
            new Dictionary<string, string> { ["username"] = "nadie@example.com" }));
        Assert.NotNull(unknownEmail);
        Assert.Equal(LoginResults.InvalidCredentials, unknownEmail.Result);

        var disabled = KeycloakLoginEventMapper.Map(new KeycloakAdminEvent(
            "ev-4", time, "LOGIN_ERROR", "accessqr-webapp", "kc-2", "198.51.100.4", "user_disabled",
            new Dictionary<string, string> { ["username"] = "ext.host@example.com" }));
        Assert.NotNull(disabled);
        Assert.Equal(LoginResults.AccountDisabled, disabled.Result);

        var temporarilyDisabled = KeycloakLoginEventMapper.Map(new KeycloakAdminEvent(
            "ev-5", time, "LOGIN_ERROR", "accessqr-webapp", "kc-2", "198.51.100.4", "user_temporarily_disabled",
            new Dictionary<string, string> { ["username"] = "ext.host@example.com" }));
        Assert.NotNull(temporarilyDisabled);
        Assert.Equal(LoginResults.AccountDisabled, temporarilyDisabled.Result);

        var loginSuccess = KeycloakLoginEventMapper.Map(new KeycloakAdminEvent(
            "ev-6", time, "LOGIN", "accessqr-webapp", "kc-1", "198.51.100.5", null, null));
        Assert.Null(loginSuccess);

        var expiredSession = KeycloakLoginEventMapper.Map(new KeycloakAdminEvent(
            "ev-expired", time, "LOGIN_ERROR", "accessqr-webapp", null, "198.51.100.4", "expired_code", null));
        Assert.Null(expiredSession);

        var oversized = KeycloakLoginEventMapper.Map(new KeycloakAdminEvent(
            null, time, "LOGIN_ERROR", "accessqr-webapp", null, new string('9', 90), "user_not_found",
            new Dictionary<string, string> { ["username"] = new string('x', 400) + "@example.com" }));
        Assert.NotNull(oversized);
        Assert.Equal(KeycloakLoginEventMapper.MaxEmailLength, oversized.Email.Length);
        Assert.Equal(KeycloakLoginEventMapper.MaxIpAddressLength, oversized.IpAddress.Length);
        Assert.True(oversized.EventId.Length <= KeycloakLoginEventMapper.MaxEventIdLength);
    }
}

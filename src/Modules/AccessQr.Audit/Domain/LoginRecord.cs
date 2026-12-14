using System.Text.Json;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Domain;
using Ardalis.GuardClauses;

namespace AccessQr.Audit.Domain;

public sealed class LoginRecord : Entity, IAppendOnlyRecord
{
    private LoginRecord() { }

    public LoginRecord(LoginRecordEntry entry)
    {
        Guard.Against.Null(entry);
        Guard.Against.Default(entry.UserId);
        Guard.Against.NullOrWhiteSpace(entry.Email);
        Guard.Against.NullOrWhiteSpace(entry.Platform);
        Guard.Against.NullOrWhiteSpace(entry.AuthenticationMethod);
        Guard.Against.NullOrWhiteSpace(entry.IpAddress);
        Guard.Against.NullOrWhiteSpace(entry.Result);

        SessionId = string.IsNullOrWhiteSpace(entry.SessionId) ? null : entry.SessionId.Trim();
        ClientId = entry.ClientId.Trim();
        UserId = entry.UserId;
        Email = entry.Email.Trim();
        RolesJson = JsonSerializer.Serialize(entry.Roles);
        Platform = entry.Platform;
        AuthenticationMethod = entry.AuthenticationMethod;
        Company = entry.Company;
        OccurredAtUtc = entry.OccurredAtUtc.ToUniversalTime();
        IpAddress = entry.IpAddress;
        Result = entry.Result;
    }

    public string? SessionId { get; private set; }
    public string ClientId { get; private set; } = string.Empty;
    public Guid UserId { get; private set; }
    public string Email { get; private set; } = string.Empty;
    public string RolesJson { get; private set; } = "[]";
    public string Platform { get; private set; } = string.Empty;
    public string AuthenticationMethod { get; private set; } = string.Empty;
    public string Company { get; private set; } = string.Empty;
    public DateTimeOffset OccurredAtUtc { get; private set; }
    public string IpAddress { get; private set; } = string.Empty;
    public string Result { get; private set; } = string.Empty;

    public IReadOnlyList<string> GetRoles() =>
        JsonSerializer.Deserialize<string[]>(RolesJson) ?? [];
}

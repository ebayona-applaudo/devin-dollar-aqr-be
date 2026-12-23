using AccessQr.SharedKernel.Domain;

namespace AccessQr.Catalogs.Domain;

public enum ApproverRole { Main, Backup }

public sealed class ProfileApprover : Entity
{
    public required Guid ProfileId { get; init; }
    public required Guid UserId { get; set; }
    public required ApproverRole Role { get; init; }
    public required DateTimeOffset AssignedAt { get; set; }
}

internal sealed class ApproverAccount
{
    public Guid Id { get; init; }
    public string Email { get; init; } = "";
    public string GivenName { get; init; } = "";
    public string Surname { get; init; } = "";
}

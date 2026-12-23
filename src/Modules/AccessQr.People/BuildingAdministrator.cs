using AccessQr.SharedKernel.Domain;

namespace AccessQr.People;

public enum BuildingAdministratorType { PRINCIPAL, SECONDARY }
public enum BuildingAssignmentState { ASSIGNED, PENDING_ASSIGNMENT }
public enum BuildingInvitationStatus { PENDING, CONFIRMED, EXPIRED }

public sealed class BuildingAdministrator : Entity
{
    private BuildingAdministrator() { }

    public BuildingAdministrator(string code, Guid userId, BuildingAdministrator? previous = null)
    {
        Code = code;
        UserId = userId;
        if (previous is null)
            return;
        if (previous.UserId != userId)
            throw new ArgumentException("Invitation belongs to a different user.", nameof(previous));
        InvitationStatus = previous.InvitationStatus;
        InvitationSentAt = previous.InvitationSentAt;
        InvitationExpiresAt = previous.InvitationExpiresAt;
        InvitationLinkHash = previous.InvitationLinkHash;
    }

    public string Code { get; private set; } = "";
    public Guid UserId { get; private set; }
    public Guid? BuildingId { get; private set; }
    public BuildingAdministratorType? Type { get; private set; }
    public BuildingAssignmentState AssignmentState { get; private set; } = BuildingAssignmentState.PENDING_ASSIGNMENT;
    public BuildingInvitationStatus InvitationStatus { get; private set; } = BuildingInvitationStatus.PENDING;
    public DateTimeOffset? InvitationSentAt { get; private set; }
    public DateTimeOffset? InvitationExpiresAt { get; private set; }
    public string? InvitationLinkHash { get; private set; }

    public void Assign(Guid buildingId, BuildingAdministratorType type)
    {
        BuildingId = buildingId;
        Type = type;
        AssignmentState = BuildingAssignmentState.ASSIGNED;
    }

    public void RecordInvitation(DateTimeOffset sentAt, DateTimeOffset expiresAt, string linkHash)
    {
        InvitationStatus = BuildingInvitationStatus.PENDING;
        InvitationSentAt = sentAt.ToUniversalTime();
        InvitationExpiresAt = expiresAt.ToUniversalTime();
        InvitationLinkHash = linkHash;
    }

    public void ConfirmInvitation() => InvitationStatus = BuildingInvitationStatus.CONFIRMED;
}

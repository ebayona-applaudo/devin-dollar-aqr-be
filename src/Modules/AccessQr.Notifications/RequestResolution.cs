namespace AccessQr.Notifications;

public enum RequestResolutionStatus
{
    Pending,
    Approved,
    PartiallyApproved,
    Rejected,
    NoApprovalRequired,
    NoDecisionTaken,
    Cancelled
}

public sealed record RequestResolution(Guid RequestId, string RequestNumber, RequestResolutionStatus Status,
    RequestResolutionRequester Requester, IReadOnlyList<string> VisitorNames,
    DateTimeOffset StartsAt, DateTimeOffset EndsAt, IReadOnlyList<ApprovedAccessLevel> ApprovedLevels,
    IReadOnlyList<RejectedAccessLevel> RejectedLevels, int OffsetHours);

public sealed record RequestResolutionRequester(Guid UserId, string Email, string FirstName, string LastName);

public sealed record ApprovedAccessLevel(string ProfileName, IReadOnlyList<string> AreaNames);

public sealed record RejectedAccessLevel(string ProfileName, IReadOnlyList<string> ReasonNames, string? Comment);

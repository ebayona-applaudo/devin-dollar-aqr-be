namespace AccessQr.SharedKernel.HikCentral;

public interface IHikCentralClient
{
    Task<HikCentralResult<ReservationAdded>> AddReservationAsync(ReservationAddRequest request,
        bool retryConnectionFailures = false, CancellationToken cancellationToken = default);

    Task<HikCentralResult<string>> DeleteReservationAsync(ReservationDeleteRequest request,
        bool retryConnectionFailures = false, CancellationToken cancellationToken = default);

    Task<HikCentralResult<HikCentralPage<Reservation>>> ListReservationsAsync(ReservationListRequest request,
        bool retryConnectionFailures = false, CancellationToken cancellationToken = default);

    Task<HikCentralResult<VisitorStatus>> GetVisitorStatusAsync(VisitorStatusRequest request,
        bool retryConnectionFailures = false, CancellationToken cancellationToken = default);

    Task<HikCentralResult<VisitorQr>> GetVisitorQrAsync(VisitorQrRequest request,
        bool retryConnectionFailures = false, CancellationToken cancellationToken = default);

    Task<HikCentralResult<HikCentralPage<AccessLevel>>> ListAccessLevelsAsync(AccessLevelListRequest request,
        bool retryConnectionFailures = false, CancellationToken cancellationToken = default);

    Task<HikCentralResult<HikCentralVersion>> GetVersionAsync(
        bool retryConnectionFailures = false, CancellationToken cancellationToken = default);
}

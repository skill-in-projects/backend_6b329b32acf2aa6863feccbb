using Backend.Models;

namespace Backend.Services;

/// <summary>
/// What the sync job needs from a vendor: its outage switch, one page, and a token refresh.
/// The mock vendor and the Failure Lab's scripted vendor both implement it.
/// </summary>
public interface IVendorApi
{
    bool Outage { get; }

    // The last page the vendor has. Only the Failure Lab's vendor knows it; null for the mock vendor
    int? LastPage { get; }

    // waitedMs: the time this page has waited so far in the run, including the wait before this try
    Task<PageAnswer> GetPageAsync(int page, int tryNo, string? accessToken, int waitedMs);

    Task<TokenAnswer> RefreshAsync();
}

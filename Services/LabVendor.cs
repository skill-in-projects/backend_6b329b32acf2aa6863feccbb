using Backend.Models;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// The Failure Lab's vendor: serves the practice documents with one scenario's faults switched on.
/// It never waits. A 429 window is counted in the wait the sync job has asked for, so every scenario run repeats exactly.
/// </summary>
public sealed class LabVendor : IVendorApi
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly LabScript _script;
    private string? _token = "access-practice-start";
    private bool _expiredOnce;

    public LabVendor(NpgsqlDataSource dataSource, LabScript script)
    {
        _dataSource = dataSource;
        _script = script;
    }

    public string? CurrentToken => _token;

    public bool Outage { get; private set; }

    public int? LastPage => FailureLabService.LastPage;

    public async Task<PageAnswer> GetPageAsync(int page, int tryNo, string? accessToken, int waitedMs)
    {
        // The access token expires the first time the scripted page is asked for
        if (page == _script.ExpireTokenAtPage && !_expiredOnce)
        {
            _expiredOnce = true;
            _token = null;
        }

        if (accessToken == null || accessToken != _token)
            return new PageAnswer(401, new List<VendorDocument>(), "token_expired");

        if (page == _script.DeniedPage)
            return new PageAnswer(401, new List<VendorDocument>(), "insufficient_scope");

        // The 429 window lasts Retry-After from the first refusal: refused while the waits so far are shorter than it
        if (page == _script.RateLimitPage && waitedMs < _script.RetryAfterMs)
            return new PageAnswer(429, new List<VendorDocument>());

        // A stalled cursor: from the stalled page on, the vendor answers with the page before, so one page comes twice
        var servedPage = _script.StallAtPage is int stall && page >= stall ? page - 1 : page;
        var items = await ReadPageAsync(servedPage);

        if (servedPage == _script.OutageAfterPage) Outage = true;

        return new PageAnswer(200, items);
    }

    public Task<TokenAnswer> RefreshAsync()
    {
        _token = "access-practice-" + Guid.NewGuid();
        return Task.FromResult(new TokenAnswer(200, null, _token, DateTime.UtcNow.AddSeconds(20)));
    }

    // Read-only: the practice rows are never changed by a scenario
    private async Task<List<VendorDocument>> ReadPageAsync(int page)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
SELECT id, kind, title, supplier, amount, updated_at
FROM public.lab_vendor_documents
ORDER BY id
LIMIT @size OFFSET @offset", conn);
        cmd.Parameters.AddWithValue("size", MockVendorApi.PageSize);
        cmd.Parameters.AddWithValue("offset", (page - 1) * MockVendorApi.PageSize);

        var items = new List<VendorDocument>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            items.Add(new VendorDocument(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetDecimal(4), reader.GetDateTime(5)));
        return items;
    }
}

// The faults one scenario switches on. Pages are numbered from 1; null means the fault is off.
public sealed record LabScript(
    int? RateLimitPage = null,
    int RetryAfterMs = 0,
    int? ExpireTokenAtPage = null,
    int? OutageAfterPage = null,
    int? DeniedPage = null,
    int? StallAtPage = null);

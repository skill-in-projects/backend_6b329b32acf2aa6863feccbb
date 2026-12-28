using Backend.Models;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// A stand-in for the document vendor's API. It serves the vendor's documents a page at a time, can be switched
/// into an outage, answers 429 (too many requests) for one page a set number of times, and answers 401 when the
/// access token has expired or the login may not see a page. Access tokens are short-lived; a refresh token gets new ones.
/// Each page takes a moment, like a real API, so a run can be stopped halfway.
/// </summary>
public class MockVendorApi : IVendorApi
{
    public const int PageSize = 4;
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PageDelay = TimeSpan.FromSeconds(2);

    private readonly AppDatabase _db;
    private volatile bool _outage;
    private volatile RateLimit _rateLimit = new(null, 0);
    private volatile DeniedPage _denied = new(null);

    public MockVendorApi(AppDatabase db) => _db = db;

    public bool Outage => _outage;

    public int? LastPage => null;

    public void SetOutage(bool outage) => _outage = outage;

    public void SetRateLimit(int? page, int tries) => _rateLimit = new RateLimit(page, tries);

    public void SetLoginAccess(int? deniedPage) => _denied = new DeniedPage(deniedPage);

    // Token endpoint: a new login with a new refresh token and access token (used by Reconnect)
    public async Task<TokenAnswer> ConnectAsync()
    {
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using (var cmd = new NpgsqlCommand(
            "UPDATE public.vendor_connection SET refresh_token = 'refresh-' || gen_random_uuid()::text, refresh_revoked = false WHERE id = 1", conn))
            await cmd.ExecuteNonQueryAsync();
        return await IssueAccessTokenAsync(conn);
    }

    // Refresh endpoint: trades the refresh token for a new access token, unless the vendor has revoked it
    public async Task<TokenAnswer> RefreshAsync()
    {
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        bool revoked;
        await using (var cmd = new NpgsqlCommand("SELECT refresh_revoked FROM public.vendor_connection WHERE id = 1", conn))
            revoked = (bool)(await cmd.ExecuteScalarAsync())!;

        if (revoked) return new TokenAnswer(401, "refresh_revoked", null, null);
        return await IssueAccessTokenAsync(conn);
    }

    public async Task SetRefreshRevokedAsync(bool revoked)
    {
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("UPDATE public.vendor_connection SET refresh_revoked = @revoked WHERE id = 1", conn);
        cmd.Parameters.AddWithValue("revoked", revoked);
        await cmd.ExecuteNonQueryAsync();
    }

    // Pages start at 1. tryNo counts the tries at this page in the current run, starting at 1. waitedMs is only used by the Failure Lab's vendor.
    public async Task<PageAnswer> GetPageAsync(int page, int tryNo, string? accessToken, int waitedMs)
    {
        await Task.Delay(PageDelay);

        await using var conn = await _db.DataSource.OpenConnectionAsync();

        string? storedToken;
        DateTime? expiresAt;
        await using (var cmd = new NpgsqlCommand("SELECT access_token, access_expires_at FROM public.vendor_connection WHERE id = 1", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            await reader.ReadAsync();
            storedToken = reader.IsDBNull(0) ? null : reader.GetString(0);
            expiresAt = reader.IsDBNull(1) ? null : reader.GetDateTime(1);
        }

        var tokenValid = accessToken != null && accessToken == storedToken && expiresAt > DateTime.UtcNow;
        if (!tokenValid) return new PageAnswer(401, new List<VendorDocument>(), "token_expired");
        if (page == _denied.Page) return new PageAnswer(401, new List<VendorDocument>(), "not_allowed");

        var rateLimit = _rateLimit;
        if (rateLimit.Page == page && tryNo <= rateLimit.Tries)
            return new PageAnswer(429, new List<VendorDocument>());

        await using var pageCmd = new NpgsqlCommand(@"
SELECT id, kind, title, supplier, amount, updated_at
FROM public.vendor_documents
ORDER BY id
LIMIT @size OFFSET @offset", conn);
        pageCmd.Parameters.AddWithValue("size", PageSize);
        pageCmd.Parameters.AddWithValue("offset", (page - 1) * PageSize);

        var items = new List<VendorDocument>();
        await using var pageReader = await pageCmd.ExecuteReaderAsync();
        while (await pageReader.ReadAsync())
            items.Add(new VendorDocument(
                pageReader.GetInt64(0), pageReader.GetString(1), pageReader.GetString(2),
                pageReader.GetString(3), pageReader.GetDecimal(4), pageReader.GetDateTime(5)));

        return new PageAnswer(200, items);
    }

    private static async Task<TokenAnswer> IssueAccessTokenAsync(NpgsqlConnection conn)
    {
        var token = "access-" + Guid.NewGuid();
        var expiresAt = DateTime.UtcNow.Add(TokenLifetime);
        await using var cmd = new NpgsqlCommand(
            "UPDATE public.vendor_connection SET access_token = @token, access_expires_at = @expiresAt WHERE id = 1", conn);
        cmd.Parameters.AddWithValue("token", token);
        cmd.Parameters.AddWithValue("expiresAt", expiresAt);
        await cmd.ExecuteNonQueryAsync();

        return new TokenAnswer(200, null, token, expiresAt);
    }

    private sealed record RateLimit(int? Page, int Tries);

    private sealed record DeniedPage(int? Page);
}

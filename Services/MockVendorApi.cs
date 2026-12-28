using Backend.Models;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// A stand-in for the document vendor's API. It serves the vendor's documents a page at a time, can be switched
/// into an outage, and can answer "429 too many requests" for one page a set number of times.
/// Each page takes a moment, like a real API, so a run can be stopped halfway.
/// </summary>
public class MockVendorApi
{
    public const int PageSize = 4;
    private static readonly TimeSpan PageDelay = TimeSpan.FromSeconds(2);

    private readonly AppDatabase _db;
    private volatile bool _outage;
    private volatile RateLimit _rateLimit = new(null, 0);

    public MockVendorApi(AppDatabase db) => _db = db;

    public bool Outage => _outage;

    public void SetOutage(bool outage) => _outage = outage;

    public void SetRateLimit(int? page, int tries) => _rateLimit = new RateLimit(page, tries);

    // Pages start at 1. tryNo counts the tries at this page in the current run, starting at 1.
    public async Task<PageAnswer> GetPageAsync(int page, int tryNo)
    {
        var rateLimit = _rateLimit;
        if (rateLimit.Page == page && tryNo <= rateLimit.Tries)
            return new PageAnswer(429, new List<VendorDocument>());

        await Task.Delay(PageDelay);

        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
SELECT id, kind, title, supplier, amount, updated_at
FROM public.vendor_documents
ORDER BY id
LIMIT @size OFFSET @offset", conn);
        cmd.Parameters.AddWithValue("size", PageSize);
        cmd.Parameters.AddWithValue("offset", (page - 1) * PageSize);

        var items = new List<VendorDocument>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            items.Add(new VendorDocument(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetDecimal(4), reader.GetDateTime(5)));

        return new PageAnswer(200, items);
    }

    private sealed record RateLimit(int? Page, int Tries);
}

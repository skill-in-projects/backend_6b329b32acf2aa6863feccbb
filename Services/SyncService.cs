using Backend.Models;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// One sync run: reads the vendor's documents page by page and copies them into the team's copy.
/// Every run starts again from page 1. A page the vendor answers with 429 (too many requests) is tried again after
/// 1 second, up to 3 retries. A page answered with 401 because the access token expired gets a refresh and one more
/// try. If the refresh is refused, the run needs a reconnect. A 401 right after a fresh token stops the run.
/// Every try and refresh is recorded. Copying is an upsert, so reading a page twice changes nothing.
/// </summary>
public class SyncService
{
    public const int DailyCallQuota = 50;
    public const int MaxRetries = 3;
    private static readonly TimeSpan RetryWait = TimeSpan.FromSeconds(1);

    private readonly AppDatabase _db;
    private readonly MockVendorApi _vendor;
    private readonly SemaphoreSlim _runLock = new(1, 1);

    public SyncService(AppDatabase db, MockVendorApi vendor)
    {
        _db = db;
        _vendor = vendor;
    }

    // Returns null when a run is already going
    public async Task<SyncRun?> RunAsync()
    {
        if (!await _runLock.WaitAsync(0)) return null;
        try
        {
            return await RunOnceAsync();
        }
        finally
        {
            _runLock.Release();
        }
    }

    private async Task<SyncRun> RunOnceAsync()
    {
        await _db.EnsureSchemaAsync();
        await using var conn = await _db.DataSource.OpenConnectionAsync();

        // A run cut off by a restart is closed first, so the runs list never shows it as still going
        await ExecuteAsync(conn,
            "UPDATE public.sync_runs SET status = 'failed', finished_at = now(), message = 'The run was cut off before it finished.' WHERE status = 'running'");

        var startedAt = DateTime.UtcNow;
        long runId;
        await using (var cmd = new NpgsqlCommand("INSERT INTO public.sync_runs (status) VALUES ('running') RETURNING id", conn))
            runId = (long)(await cmd.ExecuteScalarAsync())!;

        // The vendor settings and the login are read once when the run starts; the vendor panel keeps them up to date after that
        string? accessToken = null;
        await using (var cmd = new NpgsqlCommand(@"
SELECT s.outage, s.rate_limit_page, s.rate_limit_tries, s.denied_page, c.access_token, c.access_expires_at
FROM public.vendor_settings s, public.vendor_connection c
WHERE s.id = 1 AND c.id = 1", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            if (await reader.ReadAsync())
            {
                _vendor.SetOutage(reader.GetBoolean(0));
                _vendor.SetRateLimit(reader.IsDBNull(1) ? null : reader.GetInt32(1), reader.GetInt32(2));
                _vendor.SetLoginAccess(reader.IsDBNull(3) ? null : reader.GetInt32(3));

                // An access token that has not expired yet is used as it is
                if (!reader.IsDBNull(5) && reader.GetDateTime(5) > DateTime.UtcNow)
                    accessToken = reader.GetString(4);
            }
        }

        var pages = 0;
        var nextPage = 1;
        var skippedPages = new List<int>();
        var calls = 0;
        var refreshes = 0;
        var status = "succeeded";
        var message = "All documents copied.";
        try
        {
            while (true)
            {
                if (_vendor.Outage)
                {
                    status = "stopped";
                    message = nextPage == 1
                        ? "The vendor outage was on when the run started."
                        : $"The vendor outage was switched on. The run stopped after page {nextPage - 1}.";
                    break;
                }

                var page = nextPage;
                var tryNo = 0;
                var retries = 0;
                var refreshedForPage = false;
                var needsReconnect = false;
                var lastCode = 0;
                PageAnswer answer;
                while (true)
                {
                    tryNo++;
                    var waitMs = lastCode == 429 ? (int)RetryWait.TotalMilliseconds : 0;
                    if (waitMs > 0) await Task.Delay(RetryWait);

                    calls++;
                    answer = await _vendor.GetPageAsync(page, tryNo, accessToken);
                    await RecordTryAsync(conn, runId, page, tryNo, answer.ResponseCode, answer.ErrorCode, null, waitMs);
                    lastCode = answer.ResponseCode;

                    if (answer.ResponseCode == 429)
                    {
                        retries++;
                        if (retries > MaxRetries) break;
                        continue;
                    }

                    if (answer.ResponseCode == 401 && answer.ErrorCode == "token_expired" && !refreshedForPage)
                    {
                        refreshedForPage = true;
                        calls++;
                        refreshes++;
                        var refreshed = await _vendor.RefreshAsync();
                        if (refreshed.ResponseCode != 200)
                        {
                            await RecordTryAsync(conn, runId, page, tryNo, null, null, "refused", 0);
                            needsReconnect = true;
                            break;
                        }

                        await RecordTryAsync(conn, runId, page, tryNo, null, null, "refreshed", 0);
                        accessToken = refreshed.AccessToken;
                        continue;
                    }

                    break;
                }

                if (needsReconnect)
                {
                    status = "failed";
                    message = "The vendor no longer accepts the login. Reconnect, then sync again.";
                    break;
                }

                if (answer.ResponseCode == 429)
                {
                    status = "failed";
                    message = $"The vendor kept answering 429 (too many requests) on page {page}. The run failed after {MaxRetries} retries.";
                    break;
                }

                if (answer.ResponseCode == 401)
                {
                    // Still refused after a fresh token (or not allowed to see it): skip this page and carry on
                    skippedPages.Add(page);
                    nextPage++;
                    continue;
                }

                if (answer.Items.Count == 0) break;

                foreach (var item in answer.Items)
                    await CopyDocumentAsync(conn, item);

                pages++;
                nextPage++;
                await ExecuteAsync(conn,
                    "UPDATE public.sync_runs SET pages_read = @pages, calls_used = @calls, refreshes = @refreshes WHERE id = @id",
                    ("pages", pages), ("calls", calls), ("refreshes", refreshes), ("id", runId));

                if (answer.Items.Count < MockVendorApi.PageSize) break;
            }
        }
        catch (Exception ex) when (ex is not NpgsqlException)
        {
            status = "failed";
            message = "The vendor did not answer. The run stopped.";
        }

        if (status == "succeeded" && skippedPages.Count > 0)
        {
            status = "partial";
            message = $"Copied {pages} pages. Skipped {(skippedPages.Count == 1 ? "page" : "pages")} {string.Join(", ", skippedPages)}, which the vendor refused.";
        }

        var finishedAt = DateTime.UtcNow;
        await ExecuteAsync(conn,
            "UPDATE public.sync_runs SET status = @status, finished_at = now(), pages_read = @pages, calls_used = @calls, refreshes = @refreshes, message = @message WHERE id = @id",
            ("status", status), ("pages", pages), ("calls", calls), ("refreshes", refreshes), ("message", message), ("id", runId));

        return new SyncRun(runId, startedAt, finishedAt, status, pages, calls, message);
    }

    // Saves one try (or one refresh, with no response code), with the number of calls made today including this one
    private static async Task RecordTryAsync(
        NpgsqlConnection conn, long runId, int page, int tryNo, int? responseCode, string? errorCode, string? refreshResult, int waitMs)
    {
        await using var cmd = new NpgsqlCommand(@"
INSERT INTO public.sync_tries (run_id, page, try_no, response_code, error_code, refresh_result, wait_ms, calls_today)
VALUES (@runId, @page, @tryNo, @responseCode, @errorCode, @refreshResult, @waitMs,
        (SELECT COUNT(*) FROM public.sync_tries WHERE created_at >= date_trunc('day', now())) + 1)", conn);
        cmd.Parameters.AddWithValue("runId", runId);
        cmd.Parameters.AddWithValue("page", page);
        cmd.Parameters.AddWithValue("tryNo", tryNo);
        cmd.Parameters.AddWithValue("responseCode", (object?)responseCode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("errorCode", (object?)errorCode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("refreshResult", (object?)refreshResult ?? DBNull.Value);
        cmd.Parameters.AddWithValue("waitMs", waitMs);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task CopyDocumentAsync(NpgsqlConnection conn, VendorDocument item)
    {
        await using var cmd = new NpgsqlCommand(@"
INSERT INTO public.documents (vendor_document_id, kind, title, supplier, amount, synced_at)
VALUES (@vendorId, @kind, @title, @supplier, @amount, now())
ON CONFLICT (vendor_document_id) DO UPDATE
SET kind = EXCLUDED.kind, title = EXCLUDED.title, supplier = EXCLUDED.supplier, amount = EXCLUDED.amount, synced_at = now()", conn);
        cmd.Parameters.AddWithValue("vendorId", item.Id);
        cmd.Parameters.AddWithValue("kind", item.Kind);
        cmd.Parameters.AddWithValue("title", item.Title);
        cmd.Parameters.AddWithValue("supplier", item.Supplier);
        cmd.Parameters.AddWithValue("amount", item.Amount);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }
}

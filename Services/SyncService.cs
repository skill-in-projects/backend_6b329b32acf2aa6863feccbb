using Backend.Models;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// One sync run: reads the vendor's documents page by page and copies them into the team's copy.
/// Every run starts again from page 1. Copying is an upsert, so reading a page twice changes nothing.
/// </summary>
public class SyncService
{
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

        // The outage switch is read once when the run starts; the switch keeps this value up to date after that
        await using (var cmd = new NpgsqlCommand("SELECT outage FROM public.vendor_settings WHERE id = 1", conn))
            _vendor.SetOutage((bool)(await cmd.ExecuteScalarAsync() ?? false));

        var pages = 0;
        var calls = 0;
        var status = "succeeded";
        var message = "All documents copied.";
        try
        {
            while (true)
            {
                if (_vendor.Outage)
                {
                    status = "stopped";
                    message = pages == 0
                        ? "The vendor outage was on when the run started."
                        : $"The vendor outage was switched on. The run stopped after page {pages}.";
                    break;
                }

                calls++;
                var items = await _vendor.GetPageAsync(pages + 1);
                if (items.Count == 0) break;

                foreach (var item in items)
                    await CopyDocumentAsync(conn, item);

                pages++;
                await ExecuteAsync(conn,
                    "UPDATE public.sync_runs SET pages_read = @pages, calls_used = @calls WHERE id = @id",
                    ("pages", pages), ("calls", calls), ("id", runId));

                if (items.Count < MockVendorApi.PageSize) break;
            }
        }
        catch (Exception ex) when (ex is not NpgsqlException)
        {
            status = "failed";
            message = "The vendor did not answer. The run stopped.";
        }

        var finishedAt = DateTime.UtcNow;
        await ExecuteAsync(conn,
            "UPDATE public.sync_runs SET status = @status, finished_at = now(), pages_read = @pages, calls_used = @calls, message = @message WHERE id = @id",
            ("status", status), ("pages", pages), ("calls", calls), ("message", message), ("id", runId));

        return new SyncRun(runId, startedAt, finishedAt, status, pages, calls, message);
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

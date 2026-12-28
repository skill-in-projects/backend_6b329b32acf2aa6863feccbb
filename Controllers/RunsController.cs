using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Backend.Controllers;

[ApiController]
[Route("api/[controller]")]
public class RunsController : ControllerBase
{
    private readonly AppDatabase _db;
    private readonly SyncService _sync;

    public RunsController(AppDatabase db, SyncService sync)
    {
        _db = db;
        _sync = sync;
    }

    // The latest 20 sync runs, newest first, with the calls made today against the daily quota
    [HttpGet]
    public async Task<ActionResult<RunsPage>> List()
    {
        await _db.EnsureSchemaAsync();

        await using var conn = await _db.DataSource.OpenConnectionAsync();

        var runs = new List<SyncRun>();
        await using (var cmd = new NpgsqlCommand(@"
SELECT id, started_at, finished_at, status, pages_read, calls_used, message
FROM public.sync_runs
ORDER BY started_at DESC
LIMIT 20", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                runs.Add(new SyncRun(
                    reader.GetInt64(0),
                    reader.GetDateTime(1),
                    reader.IsDBNull(2) ? null : reader.GetDateTime(2),
                    reader.GetString(3),
                    reader.GetInt32(4),
                    reader.GetInt32(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6)));

        long callsToday;
        await using (var cmd = new NpgsqlCommand(
            "SELECT COUNT(*) FROM public.sync_tries WHERE created_at >= date_trunc('day', now())", conn))
            callsToday = (long)(await cmd.ExecuteScalarAsync() ?? 0L);

        return new RunsPage(SyncService.DailyCallQuota, (int)callsToday, runs);
    }

    // Every try of one run, in the order they happened
    [HttpGet("{id:long}/tries")]
    public async Task<ActionResult<List<SyncTry>>> Tries(long id)
    {
        await _db.EnsureSchemaAsync();

        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
SELECT id, page, try_no, response_code, error_code, refresh_result, wait_ms, calls_today, created_at
FROM public.sync_tries
WHERE run_id = @id
ORDER BY id", conn);
        cmd.Parameters.AddWithValue("id", id);

        var tries = new List<SyncTry>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            tries.Add(new SyncTry(
                reader.GetInt64(0),
                reader.GetInt32(1),
                reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetInt32(6),
                reader.GetInt32(7),
                reader.GetDateTime(8)));

        return tries;
    }

    // Starts a sync run now. The answer comes when the run has finished or stopped.
    [HttpPost("sync")]
    public async Task<IActionResult> Sync()
    {
        var run = await _sync.RunAsync();
        if (run == null)
            return Conflict(new { error = "A sync is already running. Wait for it to finish." });

        return Ok(run);
    }
}

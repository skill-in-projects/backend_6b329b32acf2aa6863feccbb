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

    // Starts a sync run now. The answer comes when the run has finished or stopped.
    [HttpPost("sync")]
    public async Task<IActionResult> Sync()
    {
        var run = await _sync.RunAsync();
        if (run == null)
            return Conflict(new { error = "A sync is already running. Wait for it to finish." });

        return Ok(run);
    }

    // The latest 20 sync runs, newest first
    [HttpGet]
    public async Task<ActionResult<List<SyncRun>>> List()
    {
        await _db.EnsureSchemaAsync();

        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
SELECT id, started_at, finished_at, status, pages_read, calls_used, message
FROM public.sync_runs
ORDER BY started_at DESC
LIMIT 20", conn);

        var runs = new List<SyncRun>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            runs.Add(new SyncRun(
                reader.GetInt64(0),
                reader.GetDateTime(1),
                reader.IsDBNull(2) ? null : reader.GetDateTime(2),
                reader.GetString(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetString(6)));

        return runs;
    }
}

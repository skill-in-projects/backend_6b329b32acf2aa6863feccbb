using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Backend.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ConnectionController : ControllerBase
{
    private readonly AppDatabase _db;
    private readonly MockVendorApi _vendor;

    public ConnectionController(AppDatabase db, MockVendorApi vendor)
    {
        _db = db;
        _vendor = vendor;
    }

    // When the access token expires, whether the login was revoked, and the refreshes used in the latest run
    [HttpGet]
    public async Task<ActionResult<ConnectionState>> Get() => await ReadStateAsync();

    // Asks the vendor for a new login, after the vendor revoked the old one
    [HttpPost("reconnect")]
    public async Task<ActionResult<ConnectionState>> Reconnect()
    {
        await _db.EnsureSchemaAsync();
        await _vendor.ConnectAsync();
        return await ReadStateAsync();
    }

    private async Task<ConnectionState> ReadStateAsync()
    {
        await _db.EnsureSchemaAsync();

        await using var conn = await _db.DataSource.OpenConnectionAsync();

        DateTime? expiresAt;
        bool revoked;
        await using (var cmd = new NpgsqlCommand("SELECT access_expires_at, refresh_revoked FROM public.vendor_connection WHERE id = 1", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            await reader.ReadAsync();
            expiresAt = reader.IsDBNull(0) ? null : reader.GetDateTime(0);
            revoked = reader.GetBoolean(1);
        }

        int refreshesLastRun;
        await using (var cmd = new NpgsqlCommand(
            "SELECT COALESCE((SELECT refreshes FROM public.sync_runs ORDER BY started_at DESC LIMIT 1), 0)", conn))
            refreshesLastRun = (int)(await cmd.ExecuteScalarAsync() ?? 0);

        return new ConnectionState(expiresAt, revoked, refreshesLastRun);
    }
}

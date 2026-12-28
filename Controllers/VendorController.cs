using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Backend.Controllers;

[ApiController]
[Route("api/[controller]")]
public class VendorController : ControllerBase
{
    private readonly AppDatabase _db;

    private readonly MockVendorApi _vendor;

    public VendorController(AppDatabase db, MockVendorApi vendor)
    {
        _db = db;
        _vendor = vendor;
    }

    // The outage switch and the vendor's documents
    [HttpGet]
    public async Task<ActionResult<VendorState>> Get()
    {
        await _db.EnsureSchemaAsync();

        await using var conn = await _db.DataSource.OpenConnectionAsync();

        bool outage;
        int? rateLimitPage;
        int rateLimitTries;
        int? deniedPage;
        bool refreshRevoked;
        await using (var cmd = new NpgsqlCommand(@"
SELECT s.outage, s.rate_limit_page, s.rate_limit_tries, s.denied_page, c.refresh_revoked
FROM public.vendor_settings s, public.vendor_connection c
WHERE s.id = 1 AND c.id = 1", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            await reader.ReadAsync();
            outage = reader.GetBoolean(0);
            rateLimitPage = reader.IsDBNull(1) ? null : reader.GetInt32(1);
            rateLimitTries = reader.GetInt32(2);
            deniedPage = reader.IsDBNull(3) ? null : reader.GetInt32(3);
            refreshRevoked = reader.GetBoolean(4);
        }

        var documents = new List<VendorDocument>();
        await using (var cmd = new NpgsqlCommand(
            "SELECT id, kind, title, supplier, amount, updated_at FROM public.vendor_documents ORDER BY title", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                documents.Add(ReadDocument(reader));

        return new VendorState(outage, rateLimitPage, rateLimitTries, deniedPage, refreshRevoked, documents);
    }

    // Whether the vendor has revoked the refresh token, and which page this login may not see (empty page = none)
    [HttpPut("login")]
    public async Task<IActionResult> SetLogin([FromBody] LoginInput input)
    {
        if (input.DeniedPage is < 1)
            return BadRequest(new { error = "The page must be 1 or more." });

        await _db.EnsureSchemaAsync();

        await using (var conn = await _db.DataSource.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand("UPDATE public.vendor_settings SET denied_page = @deniedPage WHERE id = 1", conn))
        {
            cmd.Parameters.AddWithValue("deniedPage", (object?)input.DeniedPage ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        await _vendor.SetRefreshRevokedAsync(input.RefreshRevoked);
        _vendor.SetLoginAccess(input.DeniedPage);
        return Ok(new { refreshRevoked = input.RefreshRevoked, deniedPage = input.DeniedPage });
    }

    // Which page the vendor answers with 429, and how many answers in a row it gives (empty page = none)
    [HttpPut("rate-limit")]
    public async Task<IActionResult> SetRateLimit([FromBody] RateLimitInput input)
    {
        if (input.Page is < 1)
            return BadRequest(new { error = "The page must be 1 or more." });
        if (input.Tries is < 0 or > 5)
            return BadRequest(new { error = "Choose between 0 and 5 answers." });

        await _db.EnsureSchemaAsync();

        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "UPDATE public.vendor_settings SET rate_limit_page = @page, rate_limit_tries = @tries WHERE id = 1", conn);
        cmd.Parameters.AddWithValue("page", (object?)input.Page ?? DBNull.Value);
        cmd.Parameters.AddWithValue("tries", input.Tries);
        await cmd.ExecuteNonQueryAsync();

        _vendor.SetRateLimit(input.Page, input.Tries);
        return Ok(new { page = input.Page, tries = input.Tries });
    }

    [HttpPut("outage")]
    public async Task<IActionResult> SetOutage([FromBody] OutageInput input)
    {
        await _db.EnsureSchemaAsync();

        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("UPDATE public.vendor_settings SET outage = @outage WHERE id = 1", conn);
        cmd.Parameters.AddWithValue("outage", input.Outage);
        await cmd.ExecuteNonQueryAsync();

        // A run that is going now sees the switch straight away
        _vendor.SetOutage(input.Outage);
        return Ok(new { outage = input.Outage });
    }

    [HttpPut("documents/{id:long}")]
    public async Task<IActionResult> UpdateDocument(long id, [FromBody] VendorDocumentInput input)
    {
        if (!CaptureKinds.IsValid(input.Kind))
            return BadRequest(new { error = "Choose a document type." });
        if (string.IsNullOrWhiteSpace(input.Title) || string.IsNullOrWhiteSpace(input.Supplier))
            return BadRequest(new { error = "Title and supplier are required." });
        if (input.Amount < 0)
            return BadRequest(new { error = "Amount cannot be negative." });

        await _db.EnsureSchemaAsync();

        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
UPDATE public.vendor_documents
SET kind = @kind, title = @title, supplier = @supplier, amount = @amount, updated_at = now()
WHERE id = @id
RETURNING id, kind, title, supplier, amount, updated_at", conn);
        cmd.Parameters.AddWithValue("kind", input.Kind);
        cmd.Parameters.AddWithValue("title", input.Title.Trim());
        cmd.Parameters.AddWithValue("supplier", input.Supplier.Trim());
        cmd.Parameters.AddWithValue("amount", input.Amount);
        cmd.Parameters.AddWithValue("id", id);

        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return NotFound(new { error = "Document not found." });

        return Ok(ReadDocument(reader));
    }

    private static VendorDocument ReadDocument(NpgsqlDataReader reader) => new(
        reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
        reader.GetString(3), reader.GetDecimal(4), reader.GetDateTime(5));
}

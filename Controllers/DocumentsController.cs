using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Backend.Controllers;

[ApiController]
[Route("api/[controller]")]
public class DocumentsController : ControllerBase
{
    private readonly AppDatabase _db;

    public DocumentsController(AppDatabase db) => _db = db;

    // Search the team's copy by title or supplier, optionally filtered by document type
    [HttpGet]
    public async Task<ActionResult<List<DocumentItem>>> List([FromQuery] string? q, [FromQuery] string? kind)
    {
        if (!string.IsNullOrEmpty(kind) && !CaptureKinds.IsValid(kind))
            return BadRequest(new { error = "Unknown document type." });

        await _db.EnsureSchemaAsync();

        // Escape the wildcard characters so the search text is matched as typed
        var pattern = "%" + (q ?? "").Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
SELECT id, kind, title, supplier, amount, synced_at
FROM public.documents
WHERE (@kind = '' OR kind = @kind)
  AND (title ILIKE @pattern OR supplier ILIKE @pattern)
ORDER BY title
LIMIT 200", conn);
        cmd.Parameters.AddWithValue("kind", kind ?? "");
        cmd.Parameters.AddWithValue("pattern", pattern);

        var items = new List<DocumentItem>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            items.Add(new DocumentItem(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetDecimal(4), reader.GetDateTime(5)));

        return items;
    }
}

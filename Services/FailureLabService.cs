using System.Text.RegularExpressions;
using Backend.Models;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// The Failure Lab: six fault scenarios, each run against the sync job through a scripted vendor.
/// A scenario passes only when the copied documents match the vendor's list: each one there, none missing, no extra copies.
/// Calls used are shown against the budget for information; they are not part of the pass rule.
/// Scenario runs copy into lab_documents only and are saved to test_runs. The practice rows are read, never changed.
/// </summary>
public class FailureLabService
{
    public const int CallBudget = 8;

    // The practice vendor: 24 documents (D-201 to D-224) at 4 a page, so the last page is 6
    public const int LastPage = 6;

    public static readonly IReadOnlyList<LabScenario> Scenarios = new[]
    {
        new LabScenario(1, "429 mid-run", "A 429 on page 3, Retry-After 0.6 seconds.",
            new[] { new LabScript(RateLimitPage: 3, RetryAfterMs: 600) }),
        new LabScenario(2, "429 on the last page", "A 429 on page 6, the last page, Retry-After 3 seconds.",
            new[] { new LabScript(RateLimitPage: LastPage, RetryAfterMs: 3000) }),
        new LabScenario(3, "Expired token", "The access token expires at page 5, then one refresh.",
            new[] { new LabScript(ExpireTokenAtPage: 5) }),
        new LabScenario(4, "Outage, then a second run", "An outage after page 2 stops the run, then a second run starts again from page 1.",
            new[] { new LabScript(OutageAfterPage: 2), new LabScript() }),
        new LabScenario(5, "insufficient_scope 401", "The vendor answers 401 insufficient_scope on page 4.",
            new[] { new LabScript(DeniedPage: 4) }),
        new LabScenario(6, "Repeated page", "The vendor serves page 2 a second time, so the pages after it shift by one.",
            new[] { new LabScript(StallAtPage: 3) }),
    };

    private readonly NpgsqlDataSource _dataSource;
    private readonly SyncService _sync;
    private readonly SemaphoreSlim _labLock = new(1, 1);
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private bool _schemaReady;

    public FailureLabService(NpgsqlDataSource dataSource, SyncService sync)
    {
        _dataSource = dataSource;
        _sync = sync;
    }

    public async Task<LabState> GetStateAsync()
    {
        var switches = await ReadSwitchesAsync();
        var recent = await ReadRecentAsync();
        return new LabState(
            switches,
            Scenarios.Select(s => new LabScenarioInfo(s.Number, s.Name, s.Description)).ToList(),
            recent);
    }

    public async Task SetSwitchesAsync(BuildSwitches switches)
    {
        await EnsureSchemaAsync();
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "UPDATE public.lab_switches SET broken_a = @a, broken_b = @b, broken_c = @c WHERE id = 1", conn);
        cmd.Parameters.AddWithValue("a", switches.BrokenA);
        cmd.Parameters.AddWithValue("b", switches.BrokenB);
        cmd.Parameters.AddWithValue("c", switches.BrokenC);
        await cmd.ExecuteNonQueryAsync();
    }

    // Runs one scenario with the switches as they are set on the Failure Lab, and saves the result
    public Task<LabResult> RunScenarioAsync(int number) => RunLockedAsync(async () =>
    {
        var switches = await ReadSwitchesAsync();
        return await SaveAsync(await RunCoreAsync(number, switches));
    });

    // The same scenario for the automated tests: given switches, not saved
    public Task<LabResult> RunForTestAsync(int number, BuildSwitches switches) =>
        RunLockedAsync(() => RunCoreAsync(number, switches));

    private async Task<T> RunLockedAsync<T>(Func<Task<T>> work)
    {
        await _labLock.WaitAsync();
        try
        {
            return await work();
        }
        finally
        {
            _labLock.Release();
        }
    }

    private async Task<LabResult> RunCoreAsync(int number, BuildSwitches switches)
    {
        var scenario = Scenarios.Single(s => s.Number == number);
        await EnsureSchemaAsync();

        // Each scenario starts from an empty copy. The runs inside one scenario share it, so the second run of scenario 4 builds on the first
        await using (var conn = await _dataSource.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand("DELETE FROM public.lab_documents", conn))
            await cmd.ExecuteNonQueryAsync();

        var lines = new List<string>();
        var calls = 0;
        JobResult? last = null;
        var startPage = 1;
        for (var i = 0; i < scenario.Runs.Length; i++)
        {
            var vendor = new LabVendor(_dataSource, scenario.Runs[i]);
            last = await _sync.RunLabPassAsync(vendor, switches, vendor.CurrentToken, startPage);
            // A run that stopped continues from its last saved page in the next run
            startPage = last.Status is "stopped" or "failed" ? last.LastPage + 1 : 1;
            calls += last.Calls;
            lines.Add($"Run {i + 1}: {last.Status}. {last.Message}");
        }

        var check = await CheckDocumentsAsync();
        var passed = check.Missing == 0 && check.Duplicates == 0 && check.Extra == 0;
        lines.Add($"Documents: {check.Present} of {check.Expected} present, {check.Missing} missing, {check.Duplicates} extra copies, {check.Extra} not on the vendor's list.");

        return new LabResult(
            null, number, scenario.Name, switches.Label, passed,
            check.Expected, check.Present, check.Missing, check.Duplicates, check.Extra,
            calls, CallBudget, last!.Status, string.Join(" ", lines), null);
    }

    // Compares the scratch copy with the vendor's list: every document there once, nothing extra
    private async Task<DocumentCheck> CheckDocumentsAsync()
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
WITH expected AS (SELECT id FROM public.lab_vendor_documents),
copies AS (SELECT vendor_document_id AS id, COUNT(*) AS n FROM public.lab_documents GROUP BY vendor_document_id)
SELECT
    (SELECT COUNT(*) FROM expected)::int,
    (SELECT COUNT(*) FROM expected e WHERE EXISTS (SELECT 1 FROM copies c WHERE c.id = e.id))::int,
    (SELECT COALESCE(SUM(c.n - 1), 0) FROM copies c WHERE c.n > 1 AND c.id IN (SELECT id FROM expected))::int,
    (SELECT COALESCE(SUM(c.n), 0) FROM copies c WHERE c.id NOT IN (SELECT id FROM expected))::int", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();

        var expected = reader.GetInt32(0);
        var present = reader.GetInt32(1);
        return new DocumentCheck(expected, present, expected - present, reader.GetInt32(2), reader.GetInt32(3));
    }

    private async Task<LabResult> SaveAsync(LabResult result)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
INSERT INTO public.test_runs (scenario, scenario_no, scenario_name, switches, passed, docs_expected, docs_present, missing, duplicates, extra, calls_used, status, details)
VALUES (@slug, @scenario, @name, @switches, @passed, @expected, @present, @missing, @duplicates, @extra, @calls, @status, @details)
RETURNING id, created_at", conn);
        cmd.Parameters.AddWithValue("slug", Slug(result.Name));
        cmd.Parameters.AddWithValue("scenario", result.Scenario);
        cmd.Parameters.AddWithValue("name", result.Name);
        cmd.Parameters.AddWithValue("switches", result.Switches);
        cmd.Parameters.AddWithValue("passed", result.Passed);
        cmd.Parameters.AddWithValue("expected", result.DocsExpected);
        cmd.Parameters.AddWithValue("present", result.DocsPresent);
        cmd.Parameters.AddWithValue("missing", result.Missing);
        cmd.Parameters.AddWithValue("duplicates", result.Duplicates);
        cmd.Parameters.AddWithValue("extra", result.Extra);
        cmd.Parameters.AddWithValue("calls", result.CallsUsed);
        cmd.Parameters.AddWithValue("status", result.Status);
        cmd.Parameters.AddWithValue("details", result.Details);

        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        return result with { Id = reader.GetInt64(0), CreatedAt = reader.GetDateTime(1) };
    }

    private async Task<BuildSwitches> ReadSwitchesAsync()
    {
        await EnsureSchemaAsync();
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT broken_a, broken_b, broken_c FROM public.lab_switches WHERE id = 1", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new BuildSwitches(reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2));
    }

    private async Task<List<LabResult>> ReadRecentAsync()
    {
        await EnsureSchemaAsync();
        var results = new List<LabResult>();
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
SELECT id, scenario_no, scenario_name, switches, passed, docs_expected, docs_present, missing, duplicates, extra, calls_used, status, details, created_at
FROM public.test_runs
WHERE scenario_no IS NOT NULL
ORDER BY id DESC
LIMIT 30", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            results.Add(new LabResult(
                reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetBoolean(4),
                reader.GetInt32(5), reader.GetInt32(6), reader.GetInt32(7), reader.GetInt32(8), reader.GetInt32(9),
                reader.GetInt32(10), CallBudget, reader.GetString(11), reader.GetString(12), reader.GetDateTime(13)));
        }
        return results;
    }

    private async Task EnsureSchemaAsync()
    {
        if (_schemaReady) return;

        await _schemaLock.WaitAsync();
        try
        {
            if (_schemaReady) return;

            await using var conn = await _dataSource.OpenConnectionAsync();
            await using (var cmd = new NpgsqlCommand(SchemaSql, conn))
                await cmd.ExecuteNonQueryAsync();

            long practiceCount;
            await using (var cmd = new NpgsqlCommand("SELECT COUNT(*) FROM public.lab_vendor_documents", conn))
                practiceCount = (long)(await cmd.ExecuteScalarAsync() ?? 0L);

            if (practiceCount == 0)
                await using (var cmd = new NpgsqlCommand(PracticeSeedSql, conn))
                    await cmd.ExecuteNonQueryAsync();

            _schemaReady = true;
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    private const string SchemaSql = @"
CREATE TABLE IF NOT EXISTS public.lab_vendor_documents (
    id bigint PRIMARY KEY,
    kind text NOT NULL,
    title text NOT NULL,
    supplier text NOT NULL,
    amount numeric(12,2) NOT NULL DEFAULT 0,
    updated_at timestamptz NOT NULL DEFAULT now()
);
CREATE TABLE IF NOT EXISTS public.lab_documents (
    id bigserial PRIMARY KEY,
    vendor_document_id bigint NOT NULL,
    kind text NOT NULL,
    title text NOT NULL,
    supplier text NOT NULL,
    amount numeric(12,2) NOT NULL DEFAULT 0,
    synced_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS lab_documents_vendor_document_id_idx ON public.lab_documents (vendor_document_id);
CREATE TABLE IF NOT EXISTS public.lab_switches (
    id int PRIMARY KEY CHECK (id = 1),
    broken_a boolean NOT NULL DEFAULT false,
    broken_b boolean NOT NULL DEFAULT false,
    broken_c boolean NOT NULL DEFAULT false
);
INSERT INTO public.lab_switches (id) VALUES (1) ON CONFLICT (id) DO NOTHING;
CREATE TABLE IF NOT EXISTS public.test_runs (
    id bigserial PRIMARY KEY,
    scenario text NOT NULL,
    passed boolean NOT NULL,
    details text NOT NULL,
    sync_run_id bigint NULL,
    created_at timestamptz NOT NULL DEFAULT now()
);
ALTER TABLE public.test_runs ADD COLUMN IF NOT EXISTS scenario_no int NULL;
ALTER TABLE public.test_runs ADD COLUMN IF NOT EXISTS scenario_name text NULL;
ALTER TABLE public.test_runs ADD COLUMN IF NOT EXISTS switches text NULL;
ALTER TABLE public.test_runs ADD COLUMN IF NOT EXISTS docs_expected int NULL;
ALTER TABLE public.test_runs ADD COLUMN IF NOT EXISTS docs_present int NULL;
ALTER TABLE public.test_runs ADD COLUMN IF NOT EXISTS missing int NULL;
ALTER TABLE public.test_runs ADD COLUMN IF NOT EXISTS duplicates int NULL;
ALTER TABLE public.test_runs ADD COLUMN IF NOT EXISTS extra int NULL;
ALTER TABLE public.test_runs ADD COLUMN IF NOT EXISTS calls_used int NULL;
ALTER TABLE public.test_runs ADD COLUMN IF NOT EXISTS status text NULL;
";

    // The practice data: 24 vendor documents, D-201 to D-224
    private const string PracticeSeedSql = @"
INSERT INTO public.lab_vendor_documents (id, kind, title, supplier, amount)
SELECT n,
       CASE n % 3 WHEN 0 THEN 'invoice' WHEN 1 THEN 'purchase_order' ELSE 'contract' END,
       'Document D-' || n,
       'Practice supplier',
       n * 10.00
FROM generate_series(201, 224) AS n;
";

    private sealed record DocumentCheck(int Expected, int Present, int Missing, int Duplicates, int Extra);

    // The scenario's name as a short label, e.g. "429 mid-run" -> "429-mid-run"
    private static string Slug(string name) => Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
}

// One scenario: its number, name, what it does, and the sync runs it makes (a second run starts from the first run's copy)
public sealed record LabScenario(int Number, string Name, string Description, LabScript[] Runs);

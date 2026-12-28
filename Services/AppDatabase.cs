using Npgsql;

namespace Backend.Services;

/// <summary>
/// Creates the app's tables the first time a request needs them, and fills them with sample data once.
/// Runs on request only: no timer or background loop asks the database anything.
/// </summary>
public class AppDatabase
{
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private bool _schemaReady;

    public AppDatabase(NpgsqlDataSource dataSource) => DataSource = dataSource;

    public NpgsqlDataSource DataSource { get; }

    public async Task EnsureSchemaAsync()
    {
        if (_schemaReady) return;

        await _schemaLock.WaitAsync();
        try
        {
            if (_schemaReady) return;

            await using var conn = await DataSource.OpenConnectionAsync();
            await using (var cmd = new NpgsqlCommand(SchemaSql, conn))
                await cmd.ExecuteNonQueryAsync();

            long vendorCount;
            await using (var cmd = new NpgsqlCommand("SELECT COUNT(*) FROM public.vendor_documents", conn))
                vendorCount = (long)(await cmd.ExecuteScalarAsync() ?? 0L);

            if (vendorCount == 0)
                await SeedAsync(conn);

            _schemaReady = true;
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    private static async Task SeedAsync(NpgsqlConnection conn)
    {
        var samples = new (string Kind, string Title, string Supplier, decimal Amount)[]
        {
            ("invoice", "INV-1042 Office paper, March", "Northwind Paper Co", 1280.50m),
            ("invoice", "INV-1051 Courier runs, March", "Bluebird Logistics", 845.00m),
            ("invoice", "INV-1063 Print run, spring catalogue", "Cedar Print Works", 4210.75m),
            ("invoice", "INV-1070 Laptop support plan", "Kestrel IT Services", 960.00m),
            ("purchase_order", "PO-2207 Toner and drums", "Alder Office Supplies", 612.40m),
            ("purchase_order", "PO-2214 Warehouse shelving", "Granite Storage Ltd", 7350.00m),
            ("purchase_order", "PO-2219 Cleaning top-up", "Brightside Cleaning", 380.00m),
            ("purchase_order", "PO-2231 Printer leases", "Kestrel IT Services", 1140.00m),
            ("contract", "CT-0091 Paper supply agreement", "Northwind Paper Co", 24000.00m),
            ("contract", "CT-0104 Courier service terms", "Bluebird Logistics", 18000.00m),
            ("contract", "CT-0117 Cleaning services", "Brightside Cleaning", 12500.00m),
            ("contract", "CT-0122 IT support, three years", "Kestrel IT Services", 54000.00m),
        };

        foreach (var s in samples)
        {
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO public.vendor_documents (kind, title, supplier, amount) VALUES (@kind, @title, @supplier, @amount)", conn);
            cmd.Parameters.AddWithValue("kind", s.Kind);
            cmd.Parameters.AddWithValue("title", s.Title);
            cmd.Parameters.AddWithValue("supplier", s.Supplier);
            cmd.Parameters.AddWithValue("amount", s.Amount);
            await cmd.ExecuteNonQueryAsync();
        }

        // The team's copy starts as a copy of the vendor's documents
        await using (var cmd = new NpgsqlCommand(
            "INSERT INTO public.documents (vendor_document_id, kind, title, supplier, amount, synced_at) " +
            "SELECT id, kind, title, supplier, amount, now() FROM public.vendor_documents", conn))
            await cmd.ExecuteNonQueryAsync();

        await using (var cmd = new NpgsqlCommand(SampleRunsSql, conn))
            await cmd.ExecuteNonQueryAsync();
    }

    private const string SchemaSql = @"
CREATE TABLE IF NOT EXISTS public.vendor_documents (
    id bigserial PRIMARY KEY,
    kind text NOT NULL,
    title text NOT NULL,
    supplier text NOT NULL,
    amount numeric(12,2) NOT NULL DEFAULT 0,
    updated_at timestamptz NOT NULL DEFAULT now()
);
CREATE TABLE IF NOT EXISTS public.documents (
    id bigserial PRIMARY KEY,
    vendor_document_id bigint NOT NULL,
    kind text NOT NULL,
    title text NOT NULL,
    supplier text NOT NULL,
    amount numeric(12,2) NOT NULL DEFAULT 0,
    synced_at timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS documents_vendor_document_id_key ON public.documents (vendor_document_id);
CREATE TABLE IF NOT EXISTS public.sync_runs (
    id bigserial PRIMARY KEY,
    started_at timestamptz NOT NULL DEFAULT now(),
    finished_at timestamptz NULL,
    status text NOT NULL,
    pages_read int NOT NULL DEFAULT 0,
    calls_used int NOT NULL DEFAULT 0,
    message text NULL
);
CREATE TABLE IF NOT EXISTS public.vendor_settings (
    id int PRIMARY KEY CHECK (id = 1),
    outage boolean NOT NULL DEFAULT false
);
ALTER TABLE public.vendor_settings ADD COLUMN IF NOT EXISTS rate_limit_page int NULL;
ALTER TABLE public.vendor_settings ADD COLUMN IF NOT EXISTS rate_limit_tries int NOT NULL DEFAULT 0;
INSERT INTO public.vendor_settings (id, outage) VALUES (1, false) ON CONFLICT (id) DO NOTHING;
CREATE TABLE IF NOT EXISTS public.sync_tries (
    id bigserial PRIMARY KEY,
    run_id bigint NOT NULL REFERENCES public.sync_runs (id),
    page int NOT NULL,
    try_no int NOT NULL,
    response_code int NOT NULL,
    wait_ms int NOT NULL DEFAULT 0,
    calls_today int NOT NULL DEFAULT 0,
    created_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS sync_tries_run_id_idx ON public.sync_tries (run_id);
CREATE INDEX IF NOT EXISTS sync_tries_created_at_idx ON public.sync_tries (created_at);
ALTER TABLE public.sync_tries ALTER COLUMN response_code DROP NOT NULL;
ALTER TABLE public.sync_tries ADD COLUMN IF NOT EXISTS error_code text NULL;
ALTER TABLE public.sync_tries ADD COLUMN IF NOT EXISTS refresh_result text NULL;
ALTER TABLE public.sync_runs ADD COLUMN IF NOT EXISTS refreshes int NOT NULL DEFAULT 0;
ALTER TABLE public.sync_runs ADD COLUMN IF NOT EXISTS last_page int NOT NULL DEFAULT 0;
ALTER TABLE public.vendor_settings ADD COLUMN IF NOT EXISTS denied_page int NULL;
CREATE TABLE IF NOT EXISTS public.vendor_connection (
    id int PRIMARY KEY CHECK (id = 1),
    access_token text NULL,
    access_expires_at timestamptz NULL,
    refresh_token text NOT NULL,
    refresh_revoked boolean NOT NULL DEFAULT false
);
INSERT INTO public.vendor_connection (id, refresh_token) VALUES (1, 'refresh-' || gen_random_uuid()::text) ON CONFLICT (id) DO NOTHING;
";

    private const string SampleRunsSql = @"
INSERT INTO public.sync_runs (started_at, finished_at, status, pages_read, calls_used, message) VALUES
    (now() - interval '4 days', now() - interval '4 days' + interval '7 minutes', 'succeeded', 14, 16, 'All documents copied.'),
    (now() - interval '3 days', now() - interval '3 days' + interval '6 minutes', 'succeeded', 13, 15, 'All documents copied.'),
    (now() - interval '2 days', now() - interval '2 days' + interval '3 minutes', 'failed', 5, 11, 'The vendor returned an error on page 6. The run stopped.'),
    (now() - interval '1 day', now() - interval '1 day' + interval '8 minutes', 'succeeded', 14, 17, 'All documents copied.');
";
}

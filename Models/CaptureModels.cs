namespace Backend.Models;

public static class CaptureKinds
{
    public static readonly string[] All = { "invoice", "purchase_order", "contract" };

    public static bool IsValid(string? kind) => kind != null && All.Contains(kind);
}

// A document in the team's own copy
public record DocumentItem(long Id, string Kind, string Title, string Supplier, decimal Amount, DateTime SyncedAt);

// A document as the vendor holds it; edited on the vendor panel
public record VendorDocument(long Id, string Kind, string Title, string Supplier, decimal Amount, DateTime UpdatedAt);

public record VendorDocumentInput(string Kind, string Title, string Supplier, decimal Amount);

public record VendorState(bool Outage, int? RateLimitPage, int RateLimitTries, List<VendorDocument> Documents);

public record OutageInput(bool Outage);

// The page the vendor answers with 429 (too many requests), and how many answers in a row it gives for it in a run
public record RateLimitInput(int? Page, int Tries);

// What the vendor answered for one page: 200 with the documents, or 429 with none
public record PageAnswer(int ResponseCode, List<VendorDocument> Items);

// One try at one page inside a run
public record SyncTry(
    long Id,
    int Page,
    int TryNo,
    int ResponseCode,
    int WaitMs,
    int CallsToday,
    DateTime CreatedAt);

public record RunsPage(int DailyQuota, int CallsToday, List<SyncRun> Runs);

public record SyncRun(
    long Id,
    DateTime StartedAt,
    DateTime? FinishedAt,
    string Status,
    int PagesRead,
    int CallsUsed,
    string? Message);

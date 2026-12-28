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

public record VendorState(bool Outage, List<VendorDocument> Documents);

public record OutageInput(bool Outage);

public record SyncRun(
    long Id,
    DateTime StartedAt,
    DateTime? FinishedAt,
    string Status,
    int PagesRead,
    int CallsUsed,
    string? Message);

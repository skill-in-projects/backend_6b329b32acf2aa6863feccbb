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

public record VendorState(
    bool Outage,
    int? RateLimitPage,
    int RateLimitTries,
    int? DeniedPage,
    bool RefreshRevoked,
    List<VendorDocument> Documents);

public record OutageInput(bool Outage);

// The page the vendor answers with 429 (too many requests), and how many answers in a row it gives for it in a run
public record RateLimitInput(int? Page, int Tries);

// The login: whether the vendor has revoked the refresh token, and the page this login is not allowed to see
public record LoginInput(bool RefreshRevoked, int? DeniedPage);

// What the vendor answered for one page: 200 with the documents, or 429 / 401 with no documents and an error code
public record PageAnswer(int ResponseCode, List<VendorDocument> Items, string? ErrorCode = null);

// What the vendor's token endpoint or refresh endpoint answered
public record TokenAnswer(int ResponseCode, string? ErrorCode, string? AccessToken, DateTime? ExpiresAt);

// The login card on the Runs page
public record ConnectionState(DateTime? AccessExpiresAt, bool RefreshRevoked, int RefreshesLastRun);

// One try at one page inside a run, or one refresh of the token (then ResponseCode is null and RefreshResult is set)
public record SyncTry(
    long Id,
    int Page,
    int TryNo,
    int? ResponseCode,
    string? ErrorCode,
    string? RefreshResult,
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

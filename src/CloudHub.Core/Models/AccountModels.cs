using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudHub.Core.Models;

public static class Roles
{
    public const string Viewer = "viewer", Editor = "editor", Admin = "admin";
    public static readonly IReadOnlyList<string> All = [Viewer, Editor, Admin];
}

public sealed record User
{
    public int Id { get; init; }
    public string Username { get; init; } = "";
    public string Role { get; init; } = Roles.Viewer;
    [JsonIgnore] public bool CanWrite => Role is Roles.Editor or Roles.Admin;
    [JsonIgnore] public bool IsAdmin => Role == Roles.Admin;
}

/// <summary>What the second step of signing in needs. Nothing is texted until the client asks, unless CodeSent says so.</summary>
public sealed record SecondStep
{
    public string? PhoneEnding { get; init; }
    public int CodeLength { get; init; } = 6;
    public bool SmsAvailable { get; init; } = true;
    public bool CodeSent { get; init; }
    public int ResendIn { get; init; }
    public int? ExpiresIn { get; init; }
}

public sealed record AuthStatus
{
    public bool Authenticated { get; init; }
    public User? User { get; init; }
    public string CsrfToken { get; init; } = "";
    public SecondStep? TwoFactor { get; init; }
}

public sealed record LoginResult
{
    public bool Success { get; init; }
    public User? User { get; init; }
    public string CsrfToken { get; init; } = "";
    public SecondStep? TwoFactor { get; init; }
    public int? RecoveryCodesLeft { get; init; }
}

public sealed record CodeSent
{
    public bool Sent { get; init; }
    public string? PhoneEnding { get; init; }
    public int? ExpiresIn { get; init; }
    public int ResendIn { get; init; }
    public int CodeLength { get; init; } = 6;
}

public sealed record TwoFactorOverview
{
    public bool Available { get; init; }
    public bool SmsAvailable { get; init; }
    public bool Enabled { get; init; }
    public string? PhoneEnding { get; init; }
    public DateTimeOffset? EnabledAt { get; init; }
    public int RecoveryCodesLeft { get; init; }
    public int CodeLength { get; init; } = 6;
}

/// <summary>One step of a change to two-step verification, or its result once Done.</summary>
public sealed record TwoFactorStage
{
    public bool Done { get; init; }
    public string Action { get; init; } = "";
    /// <summary>"current" proves the phone in use, "new" the number being moved to.</summary>
    public string Stage { get; init; } = "";
    public string? PhoneEnding { get; init; }
    public int CodeLength { get; init; } = 6;
    public bool RecoveryAllowed { get; init; }
    public bool Sent { get; init; }
    public int ResendIn { get; init; }
    public StageProblem? Error { get; init; }
    public bool? Enabled { get; init; }
    /// <summary>Shown once, never again.</summary>
    public IReadOnlyList<string>? RecoveryCodes { get; init; }
}

public sealed record StageProblem
{
    public string Code { get; init; } = "";
    public string Message { get; init; } = "";
    public int RetryAfter { get; init; }
}

public sealed record Account
{
    public int Id { get; init; }
    public string Username { get; init; } = "";
    public string Role { get; init; } = Roles.Viewer;
    public bool IsActive { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? LastLoginAt { get; init; }
    public bool TwoFactorEnabled { get; init; }
}

public sealed record SecurityEvent
{
    public long Id { get; init; }
    public string? Username { get; init; }
    [JsonPropertyName("event_type")] public string EventType { get; init; } = "";
    public string Outcome { get; init; } = "";
    [JsonPropertyName("ip_address")] public string IpAddress { get; init; } = "";
    [JsonPropertyName("user_agent")] public string UserAgent { get; init; } = "";
    /// <summary>UTC, sent without a zone.</summary>
    [JsonPropertyName("created_at"), JsonConverter(typeof(Helpers.UtcDateTimeConverter))] public DateTimeOffset CreatedAt { get; init; }
    public JsonElement? Context { get; init; }

    [JsonIgnore]
    public string Details => Context is { ValueKind: JsonValueKind.Object } c
        ? string.Join(", ", c.EnumerateObject().Select(p => $"{p.Name}: {p.Value}"))
        : "";
}

public sealed record StorageBucket
{
    public long Bytes { get; init; }
    public int Files { get; init; }
    public int Entries { get; init; }
}

public sealed record MyStorage
{
    public long UsedBytes { get; init; }
    public long QuotaBytes { get; init; }
    public long StoreUsedBytes { get; init; }
    public long StorageLimitBytes { get; init; }
    public long DiskFreeBytes { get; init; }
    public long DiskTotalBytes { get; init; }
    public int Files { get; init; }
    public int Folders { get; init; }
    public StorageBucket Trash { get; init; } = new();
    public StorageBucket Versions { get; init; } = new();
    public DateTimeOffset? MeasuredAt { get; init; }
}

public sealed record StorageItem
{
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public long Bytes { get; init; }
    public int Files { get; init; }
}

public sealed record AccountUsage
{
    public int? UserId { get; init; }
    public string? Username { get; init; }
    public long Bytes { get; init; }
    public int Files { get; init; }
}

public sealed record StorageUsage
{
    public long Bytes { get; init; }
    public int Files { get; init; }
    public IReadOnlyList<StorageItem> Folders { get; init; } = [];
    public IReadOnlyList<StorageItem> Largest { get; init; } = [];
    /// <summary>Bytes per kind of file. PHP sends [] rather than {} when there are none.</summary>
    [JsonConverter(typeof(Helpers.PhpMapConverter))] public IReadOnlyDictionary<string, long> ByType { get; init; } = new Dictionary<string, long>();
    public StorageBucket Trash { get; init; } = new();
    public StorageBucket Versions { get; init; } = new();
    public long DiskTotal { get; init; }
    public long DiskFree { get; init; }
    public DateTimeOffset? MeasuredAt { get; init; }
    public IReadOnlyList<AccountUsage> ByUser { get; init; } = [];
}

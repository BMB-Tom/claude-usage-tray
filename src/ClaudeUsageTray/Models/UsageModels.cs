namespace ClaudeUsageTray.Models;

public enum BucketKind { Session, Weekly, WeeklyModel, Other }

/// <summary>One rolling limit window as reported by claude.ai (utilization is 0..100).</summary>
public sealed record LimitBucket(
    string Key,
    string Title,
    string Caption,
    double Utilization,
    DateTimeOffset? ResetsAt,
    BucketKind Kind,
    bool IsFable)
{
    /// <summary>Length of the rolling window, used for the "time elapsed" pace tick (null = unknown).</summary>
    public TimeSpan? Window { get; init; }

    /// <summary>For a scoped weekly limit (e.g. Fable): % of the all-models weekly allowance used by this scope.</summary>
    public double? UsedOfWeekly { get; init; }

    /// <summary>For a scoped weekly limit: the most of the all-models weekly allowance this scope may use, in %.</summary>
    public double? AllowanceOfWeekly { get; init; }
}

public sealed record ExtraUsage(bool Enabled, double? MonthlyLimit, double? UsedCredits, double? Utilization, string? Currency);

/// <summary>One product's share of this week's usage (Claude Code, Chats, Cowork, ...).</summary>
public sealed record UsageShare(string Key, string Name, double Percent, double? PercentOfLimit);

public sealed class UsageSnapshot
{
    public required IReadOnlyList<LimitBucket> Buckets { get; init; }
    public ExtraUsage? Extra { get; init; }
    public IReadOnlyList<UsageShare> WeeklyBreakdown { get; init; } = [];
    public DateTimeOffset FetchedAt { get; init; } = DateTimeOffset.Now;

    public LimitBucket? Session => Buckets.FirstOrDefault(b => b.Kind == BucketKind.Session);
    public LimitBucket? Weekly => Buckets.FirstOrDefault(b => b.Kind == BucketKind.Weekly);
    public LimitBucket? Fable => Buckets.FirstOrDefault(b => b.IsFable);
}

public sealed record AccountInfo(string? Name, string? Email, string OrganizationId, string? OrganizationName, string Plan);

public sealed record ChatModelCount(string Model, int Conversations);

public static class ModelNames
{
    private static readonly string[] Families = ["fable", "mythos", "opus", "sonnet", "haiku"];

    /// <summary>"claude-fable-5-2" → "Fable 5.2"; "claude-3-5-sonnet-20241022" → "Sonnet 3.5".</summary>
    public static string Display(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "Default model";
        var parts = id.ToLowerInvariant().Replace("claude-", "").Split('-', StringSplitOptions.RemoveEmptyEntries);
        string? family = null;
        var version = new List<string>();
        foreach (var p in parts)
        {
            if (family is null && Families.Contains(p)) { family = p; continue; }
            if (p.Length >= 8 && p.All(char.IsDigit)) continue; // date stamp
            if (p.Length <= 2 && p.All(char.IsDigit)) version.Add(p);
        }
        if (family is null) return id;
        var name = char.ToUpperInvariant(family[0]) + family[1..];
        return version.Count > 0 ? $"{name} {string.Join('.', version)}" : name;
    }

    public static string Family(string? id)
    {
        if (string.IsNullOrEmpty(id)) return "";
        var lower = id.ToLowerInvariant();
        foreach (var f in Families) if (lower.Contains(f)) return f;
        return lower;
    }

    public static bool IsFable(string? id) => id?.Contains("fable", StringComparison.OrdinalIgnoreCase) == true;

    public static string Effort(string? effort) => effort switch
    {
        null or "" => "Default",
        "xhigh" => "X-High",
        _ => char.ToUpperInvariant(effort[0]) + effort[1..],
    };

    /// <summary>Sort order for effort levels from lowest to highest.</summary>
    public static int EffortRank(string? effort) => effort switch
    {
        "low" => 1,
        "medium" => 2,
        "high" => 3,
        "xhigh" => 4,
        "max" => 5,
        _ => 0,
    };
}

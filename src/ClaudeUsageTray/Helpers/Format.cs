using System.Globalization;
using Windows.UI;

namespace ClaudeUsageTray;

internal static class Format
{
    public static string Countdown(DateTimeOffset target)
    {
        var d = target - DateTimeOffset.Now;
        if (d <= TimeSpan.Zero) return "now";
        if (d.TotalMinutes < 1) return "<1m";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes}m";
        if (d.TotalDays < 1) return $"{(int)d.TotalHours}h {d.Minutes}m";
        return $"{(int)d.TotalDays}d {d.Hours}h";
    }

    public static string ResetPhrase(DateTimeOffset target)
    {
        var c = Countdown(target);
        return c == "now" ? "any moment" : $"in {c}";
    }

    public static string ResetClock(DateTimeOffset target)
    {
        var local = target.ToLocalTime();
        var t = local.ToString("t", CultureInfo.CurrentCulture);
        if (local.Date == DateTime.Today) return t;
        if (local.Date == DateTime.Today.AddDays(1)) return $"tomorrow {t}";
        return $"{local.ToString("ddd", CultureInfo.CurrentCulture)} {t}";
    }

    public static string Bytes(long n) => n switch
    {
        >= 1 << 20 => $"{n / 1048576.0:0.0} MB",
        >= 1 << 10 => $"{n / 1024.0:0} KB",
        _ => $"{n} B",
    };

    public static string Tokens(long n) => n switch
    {
        >= 1_000_000_000 => $"{n / 1e9:0.##}B",
        >= 1_000_000 => $"{n / 1e6:0.#}M",
        >= 10_000 => $"{n / 1e3:0}K",
        >= 1_000 => $"{n / 1e3:0.#}K",
        _ => n.ToString(CultureInfo.CurrentCulture),
    };

    public static string Ago(DateTimeOffset t)
    {
        var d = DateTimeOffset.Now - t;
        if (d.TotalSeconds < 45) return "just now";
        if (d.TotalMinutes < 60) return $"{(int)Math.Max(1, d.TotalMinutes)}m ago";
        if (d.TotalHours < 24) return $"{(int)d.TotalHours}h ago";
        return $"{(int)d.TotalDays}d ago";
    }

    public static string Percent(double v) => $"{Math.Round(v):0}%";
}

/// <summary>Colour system. Gauges shift calm → warm → hot as a limit fills up.</summary>
internal static class Palette
{
    public static Color Hex(uint argb) => Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    public static readonly Color Coral = Hex(0xFFFF8A65);
    public static readonly Color Violet = Hex(0xFFC084FC);
    public static readonly Color FableA = Hex(0xFFA78BFA);
    public static readonly Color FableB = Hex(0xFFF472B6);

    public static (Color From, Color To) ForLevel(double utilization) => utilization switch
    {
        >= 90 => (Hex(0xFFFF5F6D), Hex(0xFFFF2E93)),
        >= 70 => (Hex(0xFFFFC371), Hex(0xFFFF7A45)),
        _ => (Hex(0xFF5EEAD4), Hex(0xFF60A5FA)),
    };

    public static (Color From, Color To) ForBucket(Models.LimitBucket b) =>
        b.IsFable && b.Utilization < 90 ? (FableA, FableB) : ForLevel(b.Utilization);

    private static readonly Color[] Series =
    [
        Hex(0xFFFF8A65), Hex(0xFF60A5FA), Hex(0xFF5EEAD4), Hex(0xFFFBBF24), Hex(0xFFF472B6), Hex(0xFF94A3B8),
    ];

    public static Color ForModel(string modelId, int index)
    {
        var f = Models.ModelNames.Family(modelId);
        return f switch
        {
            "fable" => FableA,
            "opus" => Hex(0xFFFF8A65),
            "sonnet" => Hex(0xFF60A5FA),
            "haiku" => Hex(0xFF5EEAD4),
            _ => Series[index % Series.Length],
        };
    }

    public static Color ForEffort(string effort) => effort switch
    {
        "low" => Hex(0xFF5EEAD4),
        "medium" => Hex(0xFF60A5FA),
        "high" => Hex(0xFFA78BFA),
        "xhigh" => Hex(0xFFF472B6),
        "max" => Hex(0xFFFF5F6D),
        _ => Hex(0xFF94A3B8),
    };

    public static Interop.IconRenderer.Rgb Rgb(Color c) => new(c.R, c.G, c.B);
}

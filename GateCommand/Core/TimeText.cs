using System.Globalization;

namespace GateCommand.Core;

public static class TimeText
{
    public static string Ago(DateTime utc)
    {
        var span = DateTime.UtcNow - utc;
        if (span < TimeSpan.FromSeconds(50)) return "just now";
        if (span < TimeSpan.FromMinutes(60)) return $"{Math.Max(1, (int)span.TotalMinutes)} min ago";
        if (span < TimeSpan.FromHours(24)) return $"{(int)span.TotalHours} h ago";
        if (span < TimeSpan.FromDays(7)) return $"{(int)span.TotalDays} d ago";
        return utc.ToLocalTime().ToString("MMM d, yyyy", CultureInfo.CurrentCulture);
    }

    public static string Greeting()
    {
        int hour = DateTime.Now.Hour;
        return hour < 12 ? "Good morning" : hour < 17 ? "Good afternoon" : "Good evening";
    }

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.0} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.00} GB"
    };
}

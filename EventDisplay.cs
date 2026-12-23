namespace SeasonalEvent;

public enum BarDisplay { Hidden = 0, Icon = 1, Count = 2, Countdown = 3 }

internal static class EventDisplay
{
    public static string Remaining(DateTimeOffset end, DateTimeOffset now)
    {
        var left = end - now;
        if (left <= TimeSpan.Zero) return "已结束";
        if (left.TotalDays >= 1) return $"剩余 {Math.Ceiling(left.TotalDays)} 天";
        if (left.TotalHours >= 1) return $"剩余 {left.Hours} 小时 {left.Minutes} 分";
        return left.TotalMinutes >= 1 ? $"剩余 {left.Minutes} 分钟" : "不足 1 分钟";
    }

    public static IEnumerable<WebEventData> ActiveWebEvents(EventsDocument document, DateTimeOffset now) =>
        (document.WebEvents ?? []).Where(item => item.StartAt <= now && item.EndAt > now)
            .OrderBy(item => item.EndAt);

    public static bool ShowBar(PluginConfiguration config, bool loggedIn, bool unavailable, int active, int pending) =>
        loggedIn && config.BarMode != BarDisplay.Hidden &&
        (!config.HideBarWhenEmpty || unavailable || active > 0 || pending > 0);

    public static string BarText(BarDisplay mode, int count, DateTimeOffset? nearest, DateTimeOffset now) =>
        mode switch
        {
            BarDisplay.Count => $" {count}",
            BarDisplay.Countdown when nearest.HasValue => $" {count} · {Remaining(nearest.Value, now)}",
            BarDisplay.Countdown => " 0",
            _ => string.Empty,
        };
}

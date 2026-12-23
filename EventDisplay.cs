namespace SeasonalEvent;

public enum BarDisplay { Hidden = 0, Icon = 1, Count = 2, Countdown = 3 }

internal enum TaskState { Information, Outstanding, Completed }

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

    // Quest.JournalGenre 238–249 are the seasonal journals, including joint
    // festivals. Visitor quests (252) may only unlock repeatable activities.
    public static TaskState ClassifyTask(EventDetailsData item, uint festivalId, uint journalGenreId,
        bool repeatable, bool questCompleted, bool achievementCompleted)
    {
        if (item is not SeasonalEventData || festivalId == 0 || journalGenreId is < 238 or > 249 ||
            repeatable || item.QuestId is not > 0 || item.AchievementId is not > 0 || item.Rewards.Count == 0)
            return TaskState.Information;

        return questCompleted || achievementCompleted ? TaskState.Completed : TaskState.Outstanding;
    }

    // The source determines the section. A missing deadline only affects row order.
    public static (EventDetailsData[] Game, WebEventData[] Web) GroupRows(
        IEnumerable<EventDetailsData> visibleGame, EventsDocument document, bool showWeb, DateTimeOffset now)
    {
        var game = visibleGame.OrderBy(item => (item as SeasonalEventData)?.EndAt ?? DateTimeOffset.MaxValue).ToArray();
        if (!showWeb) return (game, []);
        var pending = (document.WebEvents ?? []).Where(item => item.EndAt == null && item.StartAt <= now);
        return (game, [.. ActiveWebEvents(document, now), .. pending]);
    }

    public static bool ShowBar(PluginConfiguration config, bool loggedIn, bool unavailable, int taskCount) =>
        loggedIn && config.BarMode != BarDisplay.Hidden &&
        (!config.HideBarWhenEmpty || unavailable || taskCount > 0);

    public static string BarText(BarDisplay mode, IReadOnlyList<SeasonalEventData> tasks, DateTimeOffset now)
    {
        if (tasks.Count == 0 || mode is BarDisplay.Hidden or BarDisplay.Icon) return "";
        return mode == BarDisplay.Countdown
            ? $" {tasks.Count} · {Remaining(tasks[0].EndAt, now)}"
            : $" {tasks.Count}";
    }

    public static string BarTooltip(IReadOnlyList<SeasonalEventData> tasks) =>
        tasks.Count == 0 ? "点击查看当前活动" :
        $"未完成的季节任务  {tasks.Count}\n" + string.Join("\n", tasks.Select(item => item.Title));
}

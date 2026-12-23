using System.Globalization;
using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using Lumina.Excel.Sheets;

namespace SeasonalEvent;

public sealed partial class Plugin : IDalamudPlugin
{
    private static readonly string[] Commands = ["/seasonalevent", "/season"];
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan[] RefreshRetryDelays =
    {
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(1),
    };
    private static readonly TimeZoneInfo ChinaTimeZone = TimeZoneInfo.FindSystemTimeZoneById(
        OperatingSystem.IsWindows() ? "China Standard Time" : "Asia/Shanghai");

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IClientState clientState;
    private readonly IFramework framework;
    private readonly IGameGui gameGui;
    private readonly IDataManager dataManager;
    private readonly IPlayerState playerState;
    private readonly IUnlockState unlockState;
    private readonly ICommandManager commandManager;
    private readonly CommandInfo openWindowCommand;
    private readonly IPluginLog log;
    private readonly PluginConfiguration config;
    private readonly EventDataService dataService;
    private readonly ICallGateSubscriber<uint, byte, bool> teleport;
    private readonly string cachePath;
    private readonly List<SeasonalEventData> activeEvents = new();
    private readonly List<SeasonalEventData> ignoredActiveEvents = new();
    private readonly List<PendingEventData> pendingEvents = new();
    private readonly List<PendingEventData> ignoredPendingEvents = new();
    private readonly HashSet<string> completionUnknownEventIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> completionIssues = new(StringComparer.Ordinal);
    private CancellationTokenSource? refreshCts;
    private IDtrBarEntry? activityBar;
    private readonly List<WebEventData> webEvents = new();
    private readonly List<WebEventData> pendingWebEvents = new();
    private bool windowVisible;
    private bool showSettings;
    private string? expandedId;
    private volatile bool refreshComplete;
    private volatile bool refreshInProgress;
    private volatile bool disposed;
    private bool waitingForAchievements;
    private bool wasLoggedIn;
    private DateTimeOffset nextEvaluationAt = DateTimeOffset.MinValue;
    private long nextRefreshAtUnixSeconds;
    private int consecutiveRefreshFailures;
    private string eventsUrlInput;
    private string? statusMessage;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        IClientState clientState,
        IFramework framework,
        IGameGui gameGui,
        IDataManager dataManager,
        IPlayerState playerState,
        IUnlockState unlockState,
        ICommandManager commandManager,
        IDtrBar dtrBar,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.clientState = clientState;
        this.framework = framework;
        this.gameGui = gameGui;
        this.dataManager = dataManager;
        this.playerState = playerState;
        this.unlockState = unlockState;
        this.commandManager = commandManager;
        this.log = log;
        config = pluginInterface.GetPluginConfig() as PluginConfiguration ?? new PluginConfiguration();
        if (config.Initialize(pluginInterface)) config.Save();
        eventsUrlInput = config.EventsUrl;
        cachePath = Path.Combine(pluginInterface.GetPluginConfigDirectory(), "events-cache.json");
        dataService = new EventDataService(log, cachePath);
        dataService.LoadCache(config.EventsUrl);
        teleport = pluginInterface.GetIpcSubscriber<uint, byte, bool>("Teleport");

        openWindowCommand = new CommandInfo(OnCommand) { HelpMessage = "查看当前活动" };
        try
        {
            foreach (var command in Commands)
            {
                if (!commandManager.AddHandler(command, openWindowCommand))
                    log.Warning("无法注册命令 {Command}，该命令可能已被占用。", command);
            }

            try
            {
                activityBar = dtrBar.Get("Seasonal Event");
                activityBar.Shown = false;
                activityBar.OnClick = _ =>
                {
                    windowVisible = !windowVisible || showSettings;
                    showSettings = false;
                };
            }
            catch (ArgumentException ex)
            {
                log.Warning(ex, "Seasonal Event 信息栏名称已被占用，仍可使用 /season。");
            }
            pluginInterface.UiBuilder.Draw += DrawUI;
            pluginInterface.UiBuilder.OpenConfigUi += OpenConfigUI;
            clientState.Login += OnLogin;
            clientState.Logout += OnLogout;
            framework.Update += OnFrameworkUpdate;

            // Login may already have fired when Dalamud hot-loads the plugin.
            if (clientState.IsLoggedIn) OnLogin();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string Name => "Seasonal Event";

    private void OnLogin()
    {
        if (wasLoggedIn) return;
        wasLoggedIn = true;
        UpdateBar(DateTimeOffset.UtcNow, loading: true);
        StartRefresh();
    }

    private void OnLogout(int type, int code)
    {
        wasLoggedIn = false;
        if (activityBar != null) activityBar.Shown = false;
        expandedId = null;
        showSettings = false;
        ClearActivities();
        windowVisible = false;
        refreshComplete = false;
        waitingForAchievements = false;
        nextEvaluationAt = DateTimeOffset.MinValue;
        Interlocked.Exchange(ref nextRefreshAtUnixSeconds, 0);
        Interlocked.Exchange(ref consecutiveRefreshFailures, 0);
        Interlocked.Exchange(ref refreshCts, null)?.Cancel();
        refreshInProgress = false;
    }

    private void OnCommand(string command, string args)
    {
        showSettings = false;
        windowVisible = true;
    }

    private void StartRefresh()
    {
        if (disposed) return;
        statusMessage = null;
        var request = new CancellationTokenSource();
        Interlocked.Exchange(ref refreshCts, request)?.Cancel();
        refreshInProgress = true;
        _ = RefreshAndEvaluateAsync(request);
    }

    private async Task RefreshAndEvaluateAsync(CancellationTokenSource request)
    {
        try
        {
            var succeeded = await dataService.RefreshAsync(config.EventsUrl, request.Token).ConfigureAwait(false);
            if (disposed || request.IsCancellationRequested) return;

            var completedAt = DateTimeOffset.UtcNow;
            if (succeeded)
            {
                Interlocked.Exchange(ref consecutiveRefreshFailures, 0);
                ScheduleRefresh(completedAt.Add(RefreshInterval));
            }
            else
            {
                var failureCount = Interlocked.Increment(ref consecutiveRefreshFailures);
                var retryIndex = Math.Min(failureCount - 1, RefreshRetryDelays.Length - 1);
                ScheduleRefresh(completedAt.Add(RefreshRetryDelays[retryIndex]));
            }

            refreshComplete = true;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref refreshCts, null, request), request))
                refreshInProgress = false;
            request.Dispose();
        }
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (!clientState.IsLoggedIn || !playerState.IsLoaded || playerState.ContentId == 0) return;
        var now = DateTimeOffset.UtcNow;
        if (!refreshInProgress && IsRefreshDue(now)) StartRefresh();
        if (refreshComplete ||
            (waitingForAchievements && unlockState.IsAchievementListLoaded) ||
            (dataService.Cached != null && now >= nextEvaluationAt))
        {
            refreshComplete = false;
            waitingForAchievements = false;
            EvaluateActiveEvents(now);
        }
    }

    private void ClearActivities()
    {
        activeEvents.Clear();
        ignoredActiveEvents.Clear();
        pendingEvents.Clear();
        ignoredPendingEvents.Clear();
        completionUnknownEventIds.Clear();
        completionIssues.Clear();
        webEvents.Clear();
        pendingWebEvents.Clear();
    }

    private void EvaluateActiveEvents(DateTimeOffset now)
    {
        ClearActivities();
        nextEvaluationAt = now.AddMinutes(1);
        var document = dataService.Cached;
        if (document == null)
        {
            UpdateBar(now);
            // The user must be able to distinguish an unavailable source from no open events.
            windowVisible = true;
            return;
        }

        var characterId = GetCharacterId();
        if (characterId == null) return;
        var character = config.ForCharacter(characterId);
        var today = TimeZoneInfo.ConvertTime(now, ChinaTimeZone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var shouldNotify = false;
        var stateChanged = false;

        foreach (var item in document.Events)
        {
            ScheduleBoundary(item.StartAt);
            ScheduleBoundary(item.EndAt);
            if (now < item.StartAt || now >= item.EndAt) continue;
            EvaluateItem(item, canNotify: true);
        }
        foreach (var item in document.PendingEvents ?? [])
        {
            ScheduleBoundary(item.StartAt);
            EvaluateItem(item, PendingEventPolicy.CanAutoRemind(item, now));
        }

        activeEvents.Sort((a, b) => a.EndAt.CompareTo(b.EndAt));
        if (config.ShowWebEvents)
        {
            webEvents.AddRange(EventDisplay.ActiveWebEvents(document, now));
            foreach (var item in document.WebEvents ?? [])
            {
                ScheduleBoundary(item.StartAt);
                if (item.EndAt.HasValue) ScheduleBoundary(item.EndAt.Value);
                else if (item.StartAt <= now) pendingWebEvents.Add(item);
            }
        }
        UpdateBar(now);
        if (shouldNotify)
        {
            if (!windowVisible) showSettings = false;
            windowVisible = true;
        }
        if (stateChanged) config.Save();

        void ScheduleBoundary(DateTimeOffset at)
        {
            if (at > now && at < nextEvaluationAt) nextEvaluationAt = at;
        }

        void EvaluateItem(EventDetailsData item, bool canNotify)
        {
            var state = character.Events.TryGetValue(item.Id, out var saved) && saved != null
                ? saved
                : new EventState();
            var issues = new List<string>();
            var questCompletionKnown = false;
            if (item.QuestId.HasValue)
            {
                var quest = dataManager.GetExcelSheet<Quest>().GetRowOrDefault(item.QuestId.Value);
                if (quest is { } questRow)
                {
                    questCompletionKnown = true;
                    if (unlockState.IsQuestCompleted(questRow)) return;
                }
                else
                {
                    issues.Add($"活动数据中的任务 ID {item.QuestId.Value} 无法在当前游戏数据中找到，任务完成状态可能不准确。");
                }
            }
            if (item.AchievementId.HasValue)
            {
                var achievement = dataManager.GetExcelSheet<Achievement>()
                    .GetRowOrDefault(item.AchievementId.Value);
                if (achievement is not { } achievementRow)
                {
                    issues.Add($"活动数据中的成就 ID {item.AchievementId.Value} 无法在当前游戏数据中找到，成就完成状态可能不准确。");
                }
                else if (unlockState.IsAchievementListLoaded)
                {
                    if (unlockState.IsAchievementComplete(achievementRow)) return;
                }
                else if (!questCompletionKnown)
                {
                    // The game only sends the full achievement list after the player requests it.
                    // Keep the activity visible so a missing list cannot suppress the reminder forever.
                    waitingForAchievements = true;
                    completionUnknownEventIds.Add(item.Id);
                }
            }

            if (state.Ignored)
            {
                if (item is PendingEventData ignoredPending) ignoredPendingEvents.Add(ignoredPending);
                else ignoredActiveEvents.Add((SeasonalEventData)item);
                return;
            }
            if (issues.Count > 0) completionIssues[item.Id] = issues;

            if (item is PendingEventData pending) pendingEvents.Add(pending);
            else activeEvents.Add((SeasonalEventData)item);
            if (!canNotify || state.LastNotifiedDate == today) return;
            shouldNotify = true;
            stateChanged = true;
            state.LastNotifiedDate = today;
            character.Events[item.Id] = state;
        }
    }

    private void UpdateBar(DateTimeOffset now, bool loading = false)
    {
        if (activityBar == null) return;
        var count = activeEvents.Count + webEvents.Count;
        var unavailable = loading || dataService.Cached == null;
        activityBar.Shown = EventDisplay.ShowBar(config, wasLoggedIn, unavailable, count,
            pendingEvents.Count + pendingWebEvents.Count);
        if (!activityBar.Shown) return;
        var nearest = activeEvents.Select(item => (DateTimeOffset?)item.EndAt)
            .Concat(webEvents.Select(item => item.EndAt)).Min();
        var suffix = unavailable ? (config.BarMode == BarDisplay.Icon ? "" : loading ? " …" : " ?")
            : EventDisplay.BarText(config.BarMode, count, nearest, now);
        var label = new SeStringBuilder().AddIcon(BitmapFontIcon.GoldStar);
        if (suffix.Length > 0) label.AddText(suffix);
        activityBar.Text = label.Build();
        var summary = unavailable ? loading ? "正在读取活动" : "活动数据不可用"
            : $"游戏内 {activeEvents.Count}  ·  官网 {webEvents.Count}  ·  日期待定 {pendingEvents.Count + pendingWebEvents.Count}";
        if (!unavailable && nearest.HasValue)
            summary += $"\n最近结束  {EventDisplay.Remaining(nearest.Value, now)}";
        activityBar.Tooltip = summary + "\n点击查看当前活动";
    }

    private string? GetCharacterId()
    {
        if (!playerState.IsLoaded || playerState.ContentId == 0) return null;
        return playerState.ContentId.ToString(CultureInfo.InvariantCulture);
    }

    private void Ignore(EventDetailsData item)
    {
        var characterId = GetCharacterId();
        if (characterId == null) return;
        var character = config.ForCharacter(characterId);
        var state = character.Events.TryGetValue(item.Id, out var saved) && saved != null
            ? saved
            : new EventState();
        state.Ignored = true;
        character.Events[item.Id] = state;
        config.Save();
        EvaluateActiveEvents(DateTimeOffset.UtcNow);
    }

    private void Restore(EventDetailsData item)
    {
        var characterId = GetCharacterId();
        if (characterId == null) return;
        var character = config.ForCharacter(characterId);
        if (!character.Events.TryGetValue(item.Id, out var state) || state == null) return;
        state.Ignored = false;
        config.Save();
        EvaluateActiveEvents(DateTimeOffset.UtcNow);
    }

    private void OpenConfigUI()
    {
        showSettings = true;
        windowVisible = true;
    }

    private void OpenOfficialPage(string url)
    {
        if (!EventDataValidation.TryNormalizeSourceUrl(url, out var normalizedUrl))
        {
            statusMessage = "活动官网地址无效。";
            return;
        }
        try
        {
            Util.OpenLink(normalizedUrl);
            statusMessage = null;
        }
        catch (Exception ex)
        {
            statusMessage = "无法打开活动官网，请稍后重试。";
            log.Warning(ex, "Failed to open official seasonal event page");
        }
    }

    private static void TextWrappedUnformatted(string text)
    {
        ImGui.PushTextWrapPos();
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
    }

    private static void DrawWarning(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1, 0.7f, 0.2f, 1));
        TextWrappedUnformatted(text);
        ImGui.PopStyleColor();
    }

    private void ScheduleRefresh(DateTimeOffset at) =>
        Interlocked.Exchange(ref nextRefreshAtUnixSeconds, at.ToUnixTimeSeconds());

    private bool IsRefreshDue(DateTimeOffset now)
    {
        var next = Interlocked.Read(ref nextRefreshAtUnixSeconds);
        return next <= 0 || now.ToUnixTimeSeconds() >= next;
    }

    private DateTimeOffset? GetNextRefreshAt()
    {
        var value = Interlocked.Read(ref nextRefreshAtUnixSeconds);
        return value > 0 ? DateTimeOffset.FromUnixTimeSeconds(value) : null;
    }

    private string BuildDiagnosticText()
    {
        var document = dataService.Cached;
        var builder = new StringBuilder();
        builder.AppendLine($"Seasonal Event {typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "未知"}");
        builder.AppendLine($"数据源：{GetSafeSourceUrl()}");
        builder.AppendLine($"缓存：{(document == null ? "不可用" : dataService.CacheLoadedFromDisk ? "可用（启动时从磁盘加载）" : "可用（本次运行已联网更新）")}");
        builder.AppendLine($"缓存写入：{FormatChinaTime(dataService.LastCacheWriteAt)}");
        builder.AppendLine($"最近尝试：{FormatChinaTime(dataService.LastAttemptAt)}");
        builder.AppendLine($"最近成功：{FormatChinaTime(dataService.LastSuccessAt)}");
        builder.AppendLine($"最近失败：{FormatChinaTime(dataService.LastFailureAt)}");
        builder.AppendLine($"下次刷新：{(refreshInProgress ? "正在刷新" : FormatChinaTime(GetNextRefreshAt()))}");
        builder.AppendLine($"连续失败：{Interlocked.CompareExchange(ref consecutiveRefreshFailures, 0, 0)}");
        builder.AppendLine($"数据版本：{document?.DataVersion.ToString(CultureInfo.InvariantCulture) ?? "不可用"}");
        builder.AppendLine($"数据格式：{document?.SchemaVersion.ToString(CultureInfo.InvariantCulture) ?? "不可用"}");
        if (document?.CollectionStatus is { } collectionStatus)
            builder.AppendLine($"采集状态：{collectionStatus.Status}（{collectionStatus.Code}）");
        builder.AppendLine($"数据发布时间：{FormatChinaTime(document?.PublishedAt)}");
        builder.AppendLine($"活动条目：{document?.Events.Count.ToString(CultureInfo.InvariantCulture) ?? "不可用"}");
        builder.AppendLine($"官网条目：{document?.WebEvents?.Count ?? 0}");
        builder.AppendLine($"结束日期未公布：{(document == null ? "不可用" : (document.PendingEvents?.Count ?? 0).ToString(CultureInfo.InvariantCulture))}");
        builder.Append($"最近错误：{GetSafeFailureMessage()}");
        return builder.ToString();
    }

    private string GetSafeSourceUrl()
    {
        if (!Uri.TryCreate(config.EventsUrl, UriKind.Absolute, out var uri)) return "无效地址";
        var builder = new UriBuilder(uri.Scheme, uri.Host, uri.IsDefaultPort ? -1 : uri.Port, uri.AbsolutePath);
        return builder.Uri.AbsoluteUri;
    }

    private string GetSafeFailureMessage()
    {
        var message = dataService.LastFailureMessage;
        if (string.IsNullOrWhiteSpace(message)) return "无";
        if (!string.IsNullOrWhiteSpace(config.EventsUrl))
            message = message.Replace(config.EventsUrl, GetSafeSourceUrl(), StringComparison.Ordinal);
        var cacheDirectory = Path.GetDirectoryName(cachePath);
        if (!string.IsNullOrWhiteSpace(cacheDirectory))
            message = message.Replace(cacheDirectory, "<插件配置目录>", StringComparison.OrdinalIgnoreCase);
        message = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return message.Length <= 500 ? message : $"{message[..500]}…";
    }

    private static string FormatChinaTime(DateTimeOffset? value) =>
        value.HasValue
            ? TimeZoneInfo.ConvertTime(value.Value, ChinaTimeZone).ToString("yyyy-MM-dd HH:mm:ss 'UTC+8'", CultureInfo.InvariantCulture)
            : "无";

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Interlocked.Exchange(ref refreshCts, null)?.Cancel();
        if (activityBar != null)
        {
            activityBar.OnClick = null;
            activityBar.Remove();
            activityBar = null;
        }
        pluginInterface.UiBuilder.Draw -= DrawUI;
        pluginInterface.UiBuilder.OpenConfigUi -= OpenConfigUI;
        clientState.Login -= OnLogin;
        clientState.Logout -= OnLogout;
        framework.Update -= OnFrameworkUpdate;
        foreach (var command in Commands)
        {
            if (commandManager.Commands.TryGetValue(command, out var current) && ReferenceEquals(current, openWindowCommand))
                commandManager.RemoveHandler(command);
        }
        dataService.Dispose();
    }
}

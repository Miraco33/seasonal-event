using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;

namespace SeasonalEvent;

public sealed partial class Plugin
{
    private static readonly Vector4 Gold = new(.95f, .82f, .55f, 1);
    private static readonly Vector4 Muted = new(.69f, .74f, .78f, 1);
    private static readonly Vector4 Soon = new(1, .62f, .41f, 1);
    private static readonly Vector4 Jade = new(.53f, .86f, .78f, 1);
    private static readonly string[] BarOptions = ["隐藏", "仅日历", "日历和待办数", "待办数和季节任务倒计时"];

    private void DrawUI()
    {
        DrawBarCalendar();
        if (!windowVisible) return;
        var scale = ImGuiHelpers.GlobalScale;
        var unit = ImGui.GetFontSize();
        ImGui.SetNextWindowSize(new Vector2(570, 455) * scale, ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSizeConstraints(new Vector2(26, 14) * unit, new Vector2(float.MaxValue));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 10 * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 5 * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(17, 14) * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(9, 5) * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(8, 6) * scale);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(.092f, .105f, .128f, .97f));
        ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(.68f, .58f, .39f, .8f));
        ImGui.PushStyleColor(ImGuiCol.Separator, new Vector4(.69f, .58f, .40f, .45f));
        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(.95f, .94f, .90f, 1));
        ImGui.PushStyleColor(ImGuiCol.TextDisabled, Muted);
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(.21f, .24f, .28f, 1));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(.33f, .32f, .27f, 1));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(.42f, .38f, .28f, 1));
        ImGui.PushStyleColor(ImGuiCol.Header, new Vector4(.24f, .24f, .23f, 1));
        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, new Vector4(.28f, .30f, .32f, 1));
        ImGui.PushStyleColor(ImGuiCol.HeaderActive, new Vector4(.34f, .32f, .27f, 1));
        ImGui.PushStyleColor(ImGuiCol.CheckMark, Gold);
        var draw = ImGui.Begin("当前活动###Seasonal Event", ref windowVisible,
            ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        try
        {
            if (!draw) return;
            var side = ImGui.GetFrameHeight();
            var right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
            ImGui.AlignTextToFramePadding();
            ImGui.PushFont(UiBuilder.IconFont);
            ImGui.TextColored(Gold, FontAwesomeIcon.CalendarAlt.ToIconString());
            ImGui.PopFont();
            ImGui.SameLine();
            ImGui.TextColored(Gold, showSettings ? "活动设置" : "当前活动");
            ImGui.SameLine(right - 3 * side - 2 * ImGui.GetStyle().ItemSpacing.X);
            ImGui.BeginDisabled(refreshInProgress);
            if (IconButton(FontAwesomeIcon.SyncAlt, "立即刷新", side)) StartRefresh();
            ImGui.EndDisabled();
            ImGui.SameLine();
            if (IconButton(showSettings ? FontAwesomeIcon.ArrowLeft : FontAwesomeIcon.Cog,
                showSettings ? "返回活动" : "设置", side)) showSettings = !showSettings;
            ImGui.SameLine();
            if (IconButton(FontAwesomeIcon.Times, "关闭", side)) windowVisible = false;
            ImGui.Separator();

            var body = ImGui.BeginChild(showSettings ? "settings" : "activities",
                new Vector2(0, -ImGui.GetTextLineHeightWithSpacing() - ImGui.GetStyle().ItemSpacing.Y * 2));
            try
            {
                if (body)
                {
                    if (showSettings) DrawSettings();
                    else DrawActivities(DateTimeOffset.UtcNow);
                    if (!string.IsNullOrWhiteSpace(statusMessage)) DrawWarning(statusMessage);
                    if (dataService.LastError is { } error) DrawWarning(error);
                }
            }
            finally { ImGui.EndChild(); }
            ImGui.Separator();
            var refreshed = dataService.LastSuccessAt;
            ImGui.TextDisabled(refreshInProgress ? "正在刷新…" :
                dataService.LastError != null ? (dataService.Cached != null ? "刷新失败 · 使用缓存" : "数据不可用") :
                refreshed.HasValue ? $"更新于 {TimeZoneInfo.ConvertTime(refreshed.Value, ChinaTimeZone):MM/dd HH:mm}  ·  北京时间" :
                dataService.Cached != null ? "本地缓存" : "等待活动数据");
        }
        finally
        {
            ImGui.End();
            ImGui.PopStyleColor(12);
            ImGui.PopStyleVar(5);
        }
    }

    private void DrawBarCalendar()
    {
        if (activityBar is not { Shown: true, UserHidden: false } || gameGui.GameUiHidden) return;
        var dtr = gameGui.GetAddonByName("_DTR");
        if (dtr.Address == 0 || !dtr.IsReady || !dtr.IsVisible) return;
        var (min, max) = activityBar.ScreenBounds;
        if (max.X <= min.X || max.Y <= min.Y || min.X < 0 || min.Y < 0) return;

        // ScreenBounds gives the on-screen origin and unscaled node dimensions.
        var scale = dtr.Scale;
        var center = ImGui.GetMainViewport().Pos + min + new Vector2(10, (max.Y - min.Y) / 2) * scale;
        var size = 16 * scale;
        var glyph = FontAwesomeIcon.CalendarAlt.ToIconString();
        ImGui.PushFont(UiBuilder.IconFont);
        try
        {
            var origin = Vector2.Round(center - ImGui.CalcTextSize(glyph) * (size / ImGui.GetFontSize() / 2));
            var canvas = ImGui.GetBackgroundDrawList();
            canvas.AddText(ImGui.GetFont(), size, origin + Vector2.One, 0xC0000000, glyph);
            canvas.AddText(ImGui.GetFont(), size, origin, ImGui.GetColorU32(Gold), glyph);
        }
        finally { ImGui.PopFont(); }
    }

    private static bool IconButton(FontAwesomeIcon icon, string hint, float side)
    {
        // Text buttons inherit horizontal padding sized for labels, which pushes
        // wide icons off-centre. Measure the icon in its own font instead.
        var clicked = ImGui.Button($"##{icon}", new Vector2(side));
        var center = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) / 2;
        ImGui.PushFont(UiBuilder.IconFont);
        try
        {
            var glyph = icon.ToIconString();
            var origin = Vector2.Round(center - ImGui.CalcTextSize(glyph) / 2);
            ImGui.GetWindowDrawList().AddText(origin, ImGui.GetColorU32(ImGuiCol.Text), glyph);
        }
        finally { ImGui.PopFont(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(hint);
        return clicked;
    }

    private static void DrawSection(string title, int count, Vector4 color)
    {
        var unit = ImGui.GetFontSize();
        var start = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetContentRegionAvail().X, unit * 1.7f);
        var canvas = ImGui.GetWindowDrawList();
        canvas.AddRectFilled(start, start + size, ImGui.GetColorU32(color with { W = .14f }), unit * .22f);
        canvas.AddRectFilled(start, start + new Vector2(unit * .16f, size.Y), ImGui.GetColorU32(color), unit * .08f);
        var origin = start + new Vector2(unit * .55f, (size.Y - unit) / 2);
        canvas.AddText(Vector2.Round(origin), ImGui.GetColorU32(color), $"{title}   {count}");
        ImGui.Dummy(size);
    }

    private void DrawActivities(DateTimeOffset now)
    {
        var document = dataService.Cached;
        if (document == null)
        {
            if (dataService.LastError == null) ImGui.TextDisabled("正在获取活动数据…");
            return;
        }
        var alert = document.CollectionStatus?.Status == "alert";
        if (alert && (document.CollectionStatus?.Code != "candidate_review_required" || document.PendingEvents is not { Count: > 0 }))
            DrawWarning("部分资料未能核验，活动列表可能不完整。");
        var (gameCount, webCount) = EventDisplay.SectionCounts(config.ShowWebEvents,
            activeEvents.Count, webEvents.Count, pendingEvents.Count, pendingWebEvents.Count);
        if (gameCount > 0)
        {
            DrawSection("游戏内", gameCount, Jade);
            foreach (var item in activeEvents.ToArray()) DrawGameRow(item, item.EndAt, now);
            if (!config.ShowWebEvents) DrawPendingGameRows(now);
        }
        if (webCount > 0)
        {
            if (gameCount > 0) ImGui.Spacing();
            DrawSection("官网活动", webCount, Gold);
            foreach (var item in webEvents) DrawWebRow(item, now);
            DrawPendingGameRows(now);
            foreach (var item in pendingWebEvents) DrawWebRow(item, now);
        }
        if (gameCount + webCount == 0)
            TextWrappedUnformatted(alert ? "当前列表暂无可确认的进行中活动。" : "暂无可显示的活动。");

        var ignored = ignoredActiveEvents.Count + ignoredPendingEvents.Count;
        if (ignored > 0 && ImGui.CollapsingHeader($"已隐藏   {ignored}"))
        {
            foreach (var item in ignoredActiveEvents.Cast<EventDetailsData>().Concat(ignoredPendingEvents).ToArray())
            {
                if (ImGui.SmallButton($"恢复显示##{item.Id}")) Restore(item);
                ImGui.SameLine();
                TextWrappedUnformatted(item.Title);
            }
        }
    }

    private void DrawPendingGameRows(DateTimeOffset now)
    {
        foreach (var item in pendingEvents.ToArray()) DrawGameRow(item, null, now);
    }

    private void DrawWebRow(WebEventData item, DateTimeOffset now)
    {
        if (DrawRow(item.Id, item.Title, item.StartAt, item.EndAt, item.EndCondition ?? "日期待定", now,
            FontAwesomeIcon.ExternalLinkAlt, false, "点击打开官网公告"))
            OpenOfficialPage(item.SourceUrl);
    }

    private void DrawGameRow(EventDetailsData item, DateTimeOffset? end, DateTimeOffset now)
    {
        var selected = expandedId == item.Id;
        var condition = item is PendingEventData p ? p.EndCondition : "";
        if (DrawRow(item.Id, item.Title, item.StartAt, end, condition, now,
            selected ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronRight, selected, "点击展开或收起详情"))
            expandedId = selected ? null : item.Id;
        if (expandedId != item.Id) return;
        var indent = ImGui.GetFontSize();
        ImGui.Indent(indent);
        if (item is PendingEventData pending)
        {
            TextWrappedUnformatted($"结束条件  {pending.EndCondition}");
            ImGui.TextDisabled($"核验于 {FormatChinaTime(pending.LastVerifiedAt)}");
            if (!PendingEventPolicy.IsFresh(pending, now)) DrawWarning("资料待重新核验。");
            else if (pending.StartAt > now) ImGui.TextDisabled("尚未开始。");
        }
        DrawEventDetails(item);
        ImGui.Unindent(indent);
        ImGui.Spacing();
    }

    private static bool DrawRow(string id, string title, DateTimeOffset start, DateTimeOffset? end,
        string condition, DateTimeOffset now, FontAwesomeIcon icon, bool selected, string hint)
    {
        var unit = ImGui.GetFontSize();
        var height = unit * 1.85f;
        var origin = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var clicked = ImGui.Selectable($"##event-{id}", selected, ImGuiSelectableFlags.None, new Vector2(width, height));
        var hovered = ImGui.IsItemHovered();
        var remaining = end.HasValue ? EventDisplay.Remaining(end.Value, now) : start > now ? "尚未开始" : "日期待定";
        var x = origin.X + width - unit * 1.9f - ImGui.CalcTextSize(remaining).X;
        var y = origin.Y + (height - unit) / 2;
        var canvas = ImGui.GetWindowDrawList();
        var titleWidth = x - origin.X - unit * 1.35f;
        var label = title.ReplaceLineEndings(" ");
        if (ImGui.CalcTextSize(label).X > titleWidth)
        {
            var low = 0;
            var high = label.Length;
            while (low < high)
            {
                var mid = (low + high + 1) / 2;
                if (ImGui.CalcTextSize(label[..mid] + "…").X <= titleWidth) low = mid;
                else high = mid - 1;
            }
            if (low > 0 && char.IsHighSurrogate(label[low - 1])) low--;
            label = label[..low] + "…";
        }
        canvas.AddText(new Vector2(origin.X + unit * .5f, y), ImGui.GetColorU32(selected ? Gold : Vector4.One), label);
        var color = end.HasValue && end.Value - now <= TimeSpan.FromDays(1) ? Soon : Muted;
        canvas.AddText(new Vector2(x, y), ImGui.GetColorU32(color), remaining);
        ImGui.PushFont(UiBuilder.IconFont);
        canvas.AddText(new Vector2(origin.X + width - unit * 1.35f, y), ImGui.GetColorU32(hovered ? Gold : Muted), icon.ToIconString());
        ImGui.PopFont();
        if (hovered)
        {
            ImGui.BeginTooltip();
            ImGui.PushTextWrapPos(unit * 28);
            ImGui.TextUnformatted(title);
            var until = end.HasValue ? TimeZoneInfo.ConvertTime(end.Value, ChinaTimeZone).ToString("yyyy/MM/dd HH:mm") : condition;
            ImGui.TextUnformatted($"{TimeZoneInfo.ConvertTime(start, ChinaTimeZone):yyyy/MM/dd HH:mm}  —  {until}（北京时间）");
            ImGui.TextDisabled(hint);
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }
        return clicked;
    }

    private void DrawSettings()
    {
        ImGui.TextColored(Gold, "右上角信息栏");
        if (activityBar == null) DrawWarning("信息栏入口不可用，请使用 /season。");
        else if (activityBar.UserHidden) ImGui.TextDisabled("此入口已在卫月信息栏设置中隐藏。");
        var mode = (int)config.BarMode;
        var hideEmpty = config.HideBarWhenEmpty;
        var includeWeb = config.ShowWebEvents;
        var changed = ImGui.Combo("显示方式", ref mode, BarOptions, BarOptions.Length);
        changed |= ImGui.Checkbox("没有未完成的季节任务时隐藏入口", ref hideEmpty);
        changed |= ImGui.Checkbox("显示官网活动链接", ref includeWeb);
        TextWrappedUnformatted("信息栏和每日提醒只跟踪可判定完成的季节任务。持续玩法和官网活动仅供查看。");
        if (changed)
        {
            config.BarMode = (BarDisplay)mode;
            config.HideBarWhenEmpty = hideEmpty;
            config.ShowWebEvents = includeWeb;
            config.Save();
            if (wasLoggedIn && dataService.Cached != null) EvaluateActiveEvents(DateTimeOffset.UtcNow);
            else UpdateBar(DateTimeOffset.UtcNow, refreshInProgress);
        }
        ImGui.Spacing();
        DrawDataSettings();
    }

    private void DrawDataSettings()
    {
        if (ImGui.CollapsingHeader("数据源设置"))
        {
            ImGui.InputText("活动 JSON 地址", ref eventsUrlInput, 1024);
            if (ImGui.Button("保存并刷新"))
            {
                if (!EventDataService.TryNormalizeSourceUrl(eventsUrlInput, out var normalizedUrl))
                {
                    statusMessage = "活动 JSON 地址必须是有效的 HTTPS 地址。";
                }
                else
                {
                    if (normalizedUrl != config.EventsUrl)
                    {
                        ClearActivities();
                        expandedId = null;
                        UpdateBar(DateTimeOffset.UtcNow, loading: true);
                    }
                    config.EventsUrl = normalizedUrl;
                    eventsUrlInput = normalizedUrl;
                    config.Save();
                    if (clientState.IsLoggedIn) StartRefresh();
                }
            }
        }
        if (ImGui.CollapsingHeader("诊断信息"))
        {
            var diagnosticText = BuildDiagnosticText();
            if (ImGui.Button("复制诊断信息")) ImGui.SetClipboardText(diagnosticText);
            TextWrappedUnformatted(diagnosticText);
        }
    }

    private void DrawEventDetails(EventDetailsData item)
    {
        var isExchange = item.QuestName == null && item.Title.Contains("大收集", StringComparison.Ordinal);
        if (!isExchange)
        {
            var level = item.QuestLevel is { } required ? $"Lv. {required}" : "等级未知";
            TextWrappedUnformatted($"任务  {item.QuestName ?? "尚未提取"}    ·    {level}");
            var position = item.Location is { DisplayX: { } x, DisplayY: { } y } ? $"    X {x:0.0}   Y {y:0.0}" : "";
            TextWrappedUnformatted($"接取  {item.QuestNpc ?? "尚未提取"}{position}");
        }
        if (completionIssues.TryGetValue(item.Id, out var issues))
        {
            foreach (var issue in issues) DrawWarning(issue);
        }
        if (!isExchange)
        {
            ImGui.BeginDisabled(item.Location == null);
            if (ImGui.Button($"打开任务地图##{item.Id}") && item.Location is { } location)
            {
                if (gameGui.OpenMapWithMapLink(location.TerritoryId, location.MapId, new Vector3(location.X, location.Y, location.Z)))
                    statusMessage = null;
                else
                    statusMessage = "无法打开任务地图，请稍后重试。";
            }
            ImGui.EndDisabled();
            if (item.Teleport != null && teleport.HasFunction)
            {
                ImGui.SameLine();
                if (ImGui.Button($"传送到附近##{item.Id}"))
                {
                    try
                    {
                        if (!teleport.InvokeFunc(item.Teleport.AetheryteId, item.Teleport.SubIndex))
                            statusMessage = "传送失败：目标可能未解锁或当前无法传送。";
                        else
                            statusMessage = null;
                    }
                    catch (Exception ex)
                    {
                        statusMessage = "传送插件不可用。";
                        log.Warning(ex, "Teleporter IPC invocation failed");
                    }
                }
            }
            if (item.Teleport == null || ImGui.GetContentRegionAvail().X > ImGui.GetFontSize() * 30)
                ImGui.SameLine();
        }
        if (ImGui.Button($"查看官网##source-{item.Id}")) OpenOfficialPage(item.SourceUrl);
        ImGui.SameLine();
        if (ImGui.Button($"隐藏##{item.Id}")) Ignore(item);
        if (item.Teleport != null && !teleport.HasFunction) ImGui.TextDisabled("启用 Teleporter 后可一键传送");
        if (!isExchange && item.Location == null) ImGui.TextDisabled("任务地图尚未核验，请查看官网。");
        if (item.Rewards.Count > 0)
        {
            ImGui.TextColored(Gold, $"奖励   {item.Rewards.Count}");
            foreach (var reward in item.Rewards)
            {
                ImGui.Bullet();
                ImGui.SameLine();
                TextWrappedUnformatted(reward.Name);
                if (ImGui.IsItemHovered() &&
                    (!string.IsNullOrWhiteSpace(reward.Description) ||
                     !string.IsNullOrWhiteSpace(reward.Category) ||
                     reward.Flags.Count > 0))
                {
                    ImGui.BeginTooltip();
                    if (!string.IsNullOrWhiteSpace(reward.Category)) ImGui.TextUnformatted(reward.Category);
                    if (!string.IsNullOrWhiteSpace(reward.Description)) TextWrappedUnformatted(reward.Description);
                    if (reward.Flags.Count > 0) ImGui.TextUnformatted(string.Join(" | ", reward.Flags));
                    ImGui.EndTooltip();
                }
            }
        }
        else
        {
            ImGui.TextDisabled("奖励：官网信息尚未提取，请查看官网。");
        }
    }
}

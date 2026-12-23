using System.Text.Json;
using System.Text.Json.Serialization;

namespace SeasonalEvent;

public sealed class EventsDocument
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("dataVersion")]
    public int DataVersion { get; set; }

    [JsonPropertyName("publishedAt")]
    public DateTimeOffset PublishedAt { get; set; }

    [JsonPropertyName("events")]
    [JsonRequired]
    public List<SeasonalEventData> Events { get; set; } = new();

    private List<WebEventData>? webEvents;

    [JsonPropertyName("webEvents")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<WebEventData>? WebEvents
    {
        get => webEvents;
        set { webEvents = value; HasWebEventsProperty = true; }
    }

    [JsonIgnore]
    public bool HasWebEventsProperty { get; private set; }

    private List<PendingEventData>? pendingEvents;

    [JsonPropertyName("pendingEvents")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PendingEventData>? PendingEvents
    {
        get => pendingEvents;
        set { pendingEvents = value; HasPendingEventsProperty = true; }
    }

    [JsonIgnore]
    public bool HasPendingEventsProperty { get; private set; }

    [JsonPropertyName("collectionStatus")]
    public EventCollectionStatus? CollectionStatus { get; set; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class WebEventData
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string SourceUrl { get; set; } = string.Empty;
    public DateTimeOffset StartAt { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? EndAt
    {
        get;
        set => field = value ?? throw new JsonException("官网活动截止时间不能为 null");
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EndCondition
    {
        get;
        set => field = value ?? throw new JsonException("官网活动结束条件不能为 null");
    }
}

public sealed class EventCollectionStatus
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("unavailableSources")]
    public List<string> UnavailableSources { get; set; } = new();
}

public abstract class EventDetailsData
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("startAt")]
    public DateTimeOffset StartAt { get; set; }

    [JsonPropertyName("questName")]
    public string? QuestName { get; set; }

    [JsonPropertyName("questLevel")]
    public int? QuestLevel { get; set; }

    [JsonPropertyName("questNpc")]
    public string? QuestNpc { get; set; }

    [JsonPropertyName("questId")]
    public uint? QuestId { get; set; }

    [JsonPropertyName("location")]
    public EventLocation? Location { get; set; }

    [JsonPropertyName("achievementId")]
    public uint? AchievementId { get; set; }

    [JsonPropertyName("teleport")]
    public TeleportTarget? Teleport { get; set; }

    [JsonPropertyName("rewards")]
    [JsonRequired]
    public List<EventReward> Rewards { get; set; } = new();

    [JsonPropertyName("sourceUrl")]
    public string SourceUrl { get; set; } = string.Empty;

    [JsonPropertyName("announcementUrl")]
    public string? AnnouncementUrl { get; set; }

    [JsonPropertyName("lastVerifiedAt")]
    public DateTimeOffset? LastVerifiedAt { get; set; }
}

public sealed class SeasonalEventData : EventDetailsData
{
    [JsonPropertyName("endAt")]
    public DateTimeOffset EndAt { get; set; }
}

public sealed class PendingEventData : EventDetailsData
{
    [JsonPropertyName("endCondition")]
    [JsonRequired]
    public string EndCondition { get; set; } = string.Empty;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }
}

public static class PendingEventPolicy
{
    public static readonly TimeSpan MaximumVerificationAge = TimeSpan.FromHours(24);

    public static bool IsFresh(PendingEventData item, DateTimeOffset now) =>
        item.LastVerifiedAt is { } verified && verified != default && verified <= now &&
        now - verified <= MaximumVerificationAge;

    public static bool CanAutoRemind(PendingEventData item, DateTimeOffset now) =>
        item.StartAt != default && item.StartAt <= now && IsFresh(item, now);
}

public sealed class TeleportTarget
{
    [JsonPropertyName("aetheryteId")]
    public uint AetheryteId { get; set; }

    [JsonPropertyName("subIndex")]
    public byte SubIndex { get; set; }
}

public sealed class EventLocation
{
    [JsonPropertyName("territoryId")]
    public uint TerritoryId { get; set; }

    [JsonPropertyName("mapId")]
    public uint MapId { get; set; }

    // Coordinates are world coordinates used by IGameGui.OpenMapWithMapLink.
    [JsonPropertyName("x")]
    [JsonRequired]
    public float X { get; set; }

    [JsonPropertyName("y")]
    [JsonRequired]
    public float Y { get; set; }

    [JsonPropertyName("z")]
    [JsonRequired]
    public float Z { get; set; }

    [JsonPropertyName("displayX")]
    public float? DisplayX { get; set; }

    [JsonPropertyName("displayY")]
    public float? DisplayY { get; set; }
}

public sealed class EventReward
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("flags")]
    public List<string> Flags { get; set; } = new();
}

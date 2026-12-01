using System.Collections.Frozen;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Serialization;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.PodcastRSS;

public sealed class PluginConfiguration : BasePluginConfiguration
{
    public int SchemaVersion { get; set; }
    public long? Revision { get; set; }
    public Guid InstanceId { get; set; }
    public bool Enabled { get; set; }
    public string PublicBaseUrl { get; set; } = string.Empty;
    public bool AllowInsecureHttp { get; set; }
    public int RssCacheLifetimeSeconds { get; set; } = 43200;
    public int MaxConcurrentStreams { get; set; } = 8;
    public FeedConfigurationEntry?[]? Feeds { get; set; }

    [XmlIgnore]
    public string? StartupError { get; set; }
}

public sealed class FeedConfigurationEntry
{
    public Guid? FeedId { get; set; }
    public string? Slug { get; set; }
    public Guid AlbumId { get; set; }
    public bool Enabled { get; set; }
    public string? AuthMode { get; set; }
    public string? Token { get; set; }
    public string? Type { get; set; }
    public string? Language { get; set; }
    public string? DatePolicy { get; set; }
    public bool? Explicit { get; set; }
    public string? Category { get; set; }
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? Author { get; set; }

    [XmlIgnore]
    public DateTimeOffset? DateAnchor { get; set; }

    [XmlElement(nameof(DateAnchor))]
    [JsonIgnore]
    public string? DateAnchorXml
    {
        get => DateAnchor is { } date ? XmlConvert.ToString(date) : null;
        set => DateAnchor = value is null ? null : XmlConvert.ToDateTimeOffset(value);
    }

    [XmlIgnore]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AcknowledgeNoAuth { get; set; }
}

public sealed record FeedDefinition(Guid Id, string Slug, Guid AlbumId, bool Enabled, string AuthMode, string? Token,
    string Type, string? Language, string DatePolicy, DateTimeOffset? DateAnchor, bool? Explicit,
    string? Category, string? Title, string? Description, string? Author);

public sealed record FeedSettings(long Revision, Guid InstanceId, bool Enabled, string PublicBaseUrl,
    int RssCacheLifetimeSeconds, int MaxConcurrentStreams, FrozenDictionary<string, FeedDefinition> Feeds);

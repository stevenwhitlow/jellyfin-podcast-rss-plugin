using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PodcastRSS;

public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public static readonly Guid PluginId = new("8c56bacb-8850-4fd6-a953-2f46062b639e");
    public static Plugin? Instance { get; private set; }
    public FeedConfiguration FeedConfiguration { get; }
    public override string Name => "Podcast RSS";
    public override string Description => "Publish selected music albums as podcast feeds.";
    public override Guid Id => PluginId;

    public Plugin(IApplicationPaths paths, IXmlSerializer serializer, AlbumReader albums, FeedCache cache, ILogger<Plugin> logger)
        : base(paths, serializer)
    {
        FeedConfiguration = new FeedConfiguration(ConfigurationFilePath, serializer, albums, logger, configuration => Configuration = configuration);
        FeedConfiguration.Changed += (_, settings) => cache.Advance(settings.Revision);
        Instance = this;
    }

    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        if (configuration is not PluginConfiguration settings) throw new ConfigurationException("Invalid configuration.");
        FeedConfiguration.Update(settings);
    }

    public override void SaveConfiguration(PluginConfiguration config) => throw new InvalidOperationException("Use the validated configuration update path.");
    public override void SaveConfiguration() => throw new InvalidOperationException("Use the validated configuration update path.");

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo { Name = "Podcast RSS", EmbeddedResourcePath = "Jellyfin.Plugin.PodcastRSS.Configuration.configPage.html" };
    }
}

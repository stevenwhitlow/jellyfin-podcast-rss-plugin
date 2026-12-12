using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PodcastRSS;

public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<JellyfinLibraryAdapter>();
        services.AddSingleton<MediaFileService>();
        services.AddSingleton<AlbumReader>();
        services.AddSingleton<LibraryEventInvalidator>();
        services.AddHostedService(provider => provider.GetRequiredService<LibraryEventInvalidator>());
        services.AddSingleton<FeedCache>();
        services.AddSingleton<DeliveryLimits>();
        services.AddSingleton<DeliveryDiagnostics>();
        services.AddScoped<FeedConfigurationFilter>();
        services.Configure<MvcOptions>(options => options.Filters.AddService<FeedConfigurationFilter>());
    }
}

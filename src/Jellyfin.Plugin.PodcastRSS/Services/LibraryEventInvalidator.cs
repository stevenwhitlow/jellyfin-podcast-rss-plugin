using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PodcastRSS;

public sealed class LibraryEventInvalidator(ILibraryManager library, ILogger<LibraryEventInvalidator> logger, TimeProvider clock)
    : IHostedService, IDisposable
{
    private long _generation;
    private int _subscribed;
    private int _healthy;
    private long _lastDebugSample = long.MinValue;

    public long Generation => Interlocked.Read(ref _generation);
    public bool RefreshDegraded => Volatile.Read(ref _healthy) == 0;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _subscribed, 1) == 0)
        {
            try
            {
                library.ItemAdded += Invalidate;
                library.ItemUpdated += Invalidate;
                library.ItemRemoved += Invalidate;
                Volatile.Write(ref _healthy, 1);
            }
            catch (Exception)
            {
                Dispose();
                logger.LogWarning("Podcast RSS library events unavailable; RSS refresh uses the configured cache lifetime.");
            }
        }

        return Task.CompletedTask;
    }

    private void Invalidate(object? sender, ItemChangeEventArgs args)
    {
        // Folders, unknown types and membership moves are not safe to narrow to a particular feed.
        if (args.Item is not (Movie or Episode) || args.Parent is MusicAlbum)
        {
            Interlocked.Increment(ref _generation);
            if (logger.IsEnabled(LogLevel.Debug))
            {
                var last = Volatile.Read(ref _lastDebugSample);
                var now = clock.GetTimestamp();
                if ((last == long.MinValue || clock.GetElapsedTime(last, now) >= TimeSpan.FromMinutes(1))
                    && Interlocked.CompareExchange(ref _lastDebugSample, now, last) == last)
                    logger.LogDebug("Podcast RSS library invalidation sample: {ItemType} (at most once per minute).",
                        args.Item?.GetType().Name);
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _subscribed, 0) != 0)
        {
            Volatile.Write(ref _healthy, 0);
            try { library.ItemAdded -= Invalidate; } catch (Exception) { }
            try { library.ItemUpdated -= Invalidate; } catch (Exception) { }
            try { library.ItemRemoved -= Invalidate; } catch (Exception) { }
        }
    }
}

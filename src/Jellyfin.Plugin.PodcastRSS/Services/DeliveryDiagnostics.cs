using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PodcastRSS;

internal enum FailureKind
{
    LibraryQuery, StorageUnavailable, TrackLimitExceeded, FeedTooLarge, DeadlineExceeded,
    Unexpected, SkippedTracks, UndatedTracks, SlowGeneration
}

internal enum Operation
{
    RssLookup, AlbumRead, RssGeneration, AudioDelivery, ArtworkDelivery, AlbumSearch, ConfigurationUpdate, TokenRotation
}

internal enum RebuildReason { NotCached, Expired, LibraryChanged }

internal readonly record struct GenerationMetrics(TimeSpan AlbumProcessing, TimeSpan MediaInspection,
    TimeSpan RssGeneration, int EpisodeCount, RebuildReason Reason)
{
    public TimeSpan Total => AlbumProcessing + MediaInspection + RssGeneration;
}

public sealed class DeliveryDiagnostics(TimeProvider clock, ILogger<DeliveryDiagnostics> logger)
{
    // Keys are server-owned configuration snapshots, never request slugs. Retired feeds can be collected.
    private readonly ConditionalWeakTable<FeedDefinition, Dictionary<(Operation, FailureKind), long>> _feeds = new();
    private readonly Dictionary<(Operation, FailureKind), long> _admin = [];

    private bool ShouldLog(FeedDefinition? feed, Operation operation, FailureKind kind, LogLevel level = LogLevel.Warning)
    {
        if (!logger.IsEnabled(level)) return false;
        var key = (operation, kind);
        var times = feed is null ? _admin : _feeds.GetOrCreateValue(feed);
        lock (times)
        {
            var now = clock.GetTimestamp();
            if (times.TryGetValue(key, out var last) && clock.GetElapsedTime(last, now) < TimeSpan.FromMinutes(1))
                return false;
            times[key] = now;
            return true;
        }
    }

    internal void Failure(Operation operation, Exception error, FeedDefinition? feed = null)
    {
        var kind = error switch
        {
            LibraryUnavailableException unavailable => unavailable.Kind,
            OperationCanceledException => FailureKind.DeadlineExceeded,
            _ => FailureKind.Unexpected
        };
        var level = kind == FailureKind.Unexpected ? LogLevel.Error : LogLevel.Warning;
        if (!ShouldLog(feed, operation, kind, level)) return;

        // Exception messages, including inner exceptions, can contain paths and bearer URLs.
        var cause = error is LibraryUnavailableException { InnerException: { } inner } ? inner : error;
        logger.Log(level,
            "Podcast RSS {Operation} failed for feed {FeedId}: {Category} ({ExceptionType}).",
            operation, feed?.Id, kind, cause.GetType().Name);
    }

    internal void FeedGenerated(FeedDefinition feed, GenerationMetrics metrics, int rssBytes)
    {
        var slow = metrics.Total >= TimeSpan.FromSeconds(5);
        var level = slow && ShouldLog(feed, Operation.RssGeneration, FailureKind.SlowGeneration)
            ? LogLevel.Warning : LogLevel.Debug;
        if (level == LogLevel.Debug && !logger.IsEnabled(level)) return;
        logger.Log(level, "Podcast RSS feed {FeedId} generated in {TotalMs:F1} ms: album {AlbumMs:F1} ms, media inspection {MediaMs:F1} ms, RSS {RssMs:F1} ms. {Episodes} episodes, {RssBytes} bytes. Reason: {Reason}.",
            feed.Id, metrics.Total.TotalMilliseconds, metrics.AlbumProcessing.TotalMilliseconds,
            metrics.MediaInspection.TotalMilliseconds, metrics.RssGeneration.TotalMilliseconds,
            metrics.EpisodeCount, rssBytes, metrics.Reason);
    }

    internal void FeedWarnings(FeedDefinition feed, PodcastAlbum album, bool undated)
    {
        if ((album.IneligibleTracks != 0 || album.UnavailableTracks != 0) && ShouldLog(feed, Operation.AlbumRead, FailureKind.SkippedTracks))
            logger.LogWarning("Podcast RSS skipped tracks in feed {FeedId}: {Ineligible} ineligible, {Unavailable} unavailable, {Included} included.",
                feed.Id, album.IneligibleTracks, album.UnavailableTracks, album.Episodes.Count);
        if (undated && ShouldLog(feed, Operation.RssGeneration, FailureKind.UndatedTracks))
            logger.LogWarning("Podcast RSS omitted synthetic dates for invalid or ambiguous track numbering in feed {FeedId}.", feed.Id);
    }
}

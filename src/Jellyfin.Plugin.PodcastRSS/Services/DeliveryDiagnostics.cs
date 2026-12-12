using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PodcastRSS;

internal enum FailureKind
{
    LibraryQuery, StorageUnavailable, TrackLimitExceeded, FeedTooLarge, DeadlineExceeded,
    Unexpected, SkippedTracks, UndatedTracks
}

internal enum Operation
{
    RssLookup, AlbumRead, RssGeneration, AudioDelivery, ArtworkDelivery, AlbumSearch, ConfigurationUpdate, TokenRotation
}

public sealed class DeliveryDiagnostics(TimeProvider clock, ILogger<DeliveryDiagnostics> logger)
{
    // Keys are server-owned configuration snapshots, never request slugs. Retired feeds can be collected.
    private readonly ConditionalWeakTable<FeedDefinition, Dictionary<FailureKind, long>> _feeds = new();
    private readonly Dictionary<FailureKind, long> _admin = [];

    private bool ShouldLog(FeedDefinition? feed, FailureKind kind)
    {
        var times = feed is null ? _admin : _feeds.GetOrCreateValue(feed);
        lock (times)
        {
            var now = clock.GetTimestamp();
            if (times.TryGetValue(kind, out var last) && clock.GetElapsedTime(last, now) < TimeSpan.FromMinutes(1))
                return false;
            times[kind] = now;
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
        if (!ShouldLog(feed, kind)) return;

        // Exception messages, including inner exceptions, can contain paths and bearer URLs.
        var cause = error is LibraryUnavailableException { InnerException: { } inner } ? inner : error;
        logger.Log(kind == FailureKind.Unexpected ? LogLevel.Error : LogLevel.Warning,
            "Podcast RSS {Operation} failed for feed {FeedId}: {Category} ({ExceptionType}).",
            operation, feed?.Id, kind, cause.GetType().Name);
    }

    internal void FeedWarnings(FeedDefinition feed, PodcastAlbum album, bool undated)
    {
        if ((album.IneligibleTracks != 0 || album.UnavailableTracks != 0) && ShouldLog(feed, FailureKind.SkippedTracks))
            logger.LogWarning("Podcast RSS skipped tracks in feed {FeedId}: {Ineligible} ineligible, {Unavailable} unavailable, {Included} included.",
                feed.Id, album.IneligibleTracks, album.UnavailableTracks, album.Episodes.Count);
        if (undated && ShouldLog(feed, FailureKind.UndatedTracks))
            logger.LogWarning("Podcast RSS omitted synthetic dates for invalid or ambiguous track numbering in feed {FeedId}.", feed.Id);
    }
}

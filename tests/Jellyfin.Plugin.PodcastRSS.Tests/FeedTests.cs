using System.Collections.Frozen;
using System.Reflection;
using System.Xml.Linq;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.PodcastRSS.Tests;

public sealed class FeedTests
{
    private const string Token = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private static readonly FeedDefinition Feed = new(Guid.NewGuid(), "show", Guid.NewGuid(), true, "token", Token,
        "serial", "en-ca", "track-order", new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero), null, null, null, null, null);

    private static FeedSettings Settings(FeedDefinition feed, long revision = 1) =>
        new(revision, Guid.Parse("d05289b8-0e60-44c2-89eb-c40907b7d554"), true, "https://podcast.example/jellyfin", 10, 8,
            new[] { feed }.ToFrozenDictionary(f => f.Slug));

    [Theory]
    [InlineData("")]
    [InlineData("?token=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA&token=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("?token=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB")]
    [InlineData("?Token=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("?token=%41AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void InvalidQueryCannotAuthorizeFeed(string raw)
    {
        Assert.Null(FeedAccess.Authorize(Settings(Feed), "show", new QueryString(raw)));
        Assert.NotNull(FeedAccess.Authorize(Settings(Feed), "show", new QueryString("?token=" + Token)));
        var clean = Feed with { Token = null, AuthMode = "none" };
        Assert.NotNull(FeedAccess.Authorize(Settings(clean), "show", QueryString.Empty));
        Assert.Null(FeedAccess.Authorize(Settings(clean), "show", new QueryString("?token=" + Token)));
    }

    [Fact]
    public void SerialDatesAndGuidsSurviveUrlChangesAndNewTracks()
    {
        var first = Episode(1, 1, "First <&📻\u0001");
        var earlier = Episode(1, 0, "Unnumbered");
        var later = Episode(2, 1, "Second disc");
        var album = new PodcastAlbum(Feed.AlbumId, "Album & Author", null, null, true, [later, first]);
        var initial = RssWriter.Build(Settings(Feed), Feed, album, DateTimeOffset.UnixEpoch.AddYears(56), default);
        var rotated = Feed with { Token = "BAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" };
        var rotatedSettings = Settings(rotated) with { PublicBaseUrl = "https://another.example" };
        var newer = RssWriter.Build(rotatedSettings, rotated, album with { Episodes = [earlier, later, first] }, DateTimeOffset.UnixEpoch.AddYears(56), default);
        Assert.NotEqual(initial.ETag, newer.ETag);
        var oldItems = Parse(initial.Bytes).Elements("item").ToArray();
        var newItems = Parse(newer.Bytes).Elements("item").ToArray();
        Assert.Equal("First <&📻\uFFFD", (string?)oldItems[0].Element("title"));
        Assert.Equal("Sat, 01 Jan 2000 00:01:00 GMT", (string?)oldItems[0].Element("pubDate"));
        Assert.Equal(oldItems[0].Element("guid")!.Value, newItems[0].Element("guid")!.Value);
        Assert.Equal(oldItems[0].Element("pubDate")!.Value, newItems[0].Element("pubDate")!.Value);
        Assert.Null(oldItems[0].Element(XName.Get("episode", "http://www.itunes.com/dtds/podcast-1.0.dtd")));
        Assert.Equal($"https://another.example/PodcastRSS/show/audio/{first.Id:N}?token={rotated.Token}",
            (string?)newItems[0].Element("enclosure")!.Attribute("url"));
        Assert.Equal("123", (string?)newItems[0].Element("enclosure")!.Attribute("length"));
    }

    [Fact]
    public void BlankOverridesFallBackToAlbumMetadata()
    {
        var blank = Feed with { Title = "  ", Description = "\t", Author = "   " };
        var now = DateTimeOffset.UnixEpoch.AddYears(56);
        var album = new PodcastAlbum(blank.AlbumId, "Album Title", "Album description", "Album author", false, []);
        var channel = Parse(RssWriter.Build(Settings(blank), blank, album, now, default).Bytes);
        Assert.Equal("Album Title", (string?)channel.Element("title"));
        Assert.Equal("Album description", (string?)channel.Element("description"));
        Assert.Equal("Album author", (string?)channel.Element(XName.Get("author", "http://www.itunes.com/dtds/podcast-1.0.dtd")));

        var bare = album with { Description = null, Author = null };
        var bareChannel = Parse(RssWriter.Build(Settings(blank), blank, bare, now, default).Bytes);
        Assert.Equal("Album Title", (string?)bareChannel.Element("title"));
        Assert.Equal("Album Title", (string?)bareChannel.Element("description"));
        Assert.Null(bareChannel.Element(XName.Get("author", "http://www.itunes.com/dtds/podcast-1.0.dtd")));
    }

    [Fact]
    public void MeaningfulOverridesArePreservedVerbatim()
    {
        var custom = Feed with { Title = " Custom Title ", Description = " Custom description ", Author = " Custom Author " };
        var album = new PodcastAlbum(custom.AlbumId, "Album Title", "Album description", "Album author", false, []);
        var channel = Parse(RssWriter.Build(Settings(custom), custom, album, DateTimeOffset.UnixEpoch.AddYears(56), default).Bytes);
        Assert.Equal(" Custom Title ", (string?)channel.Element("title"));
        Assert.Equal(" Custom description ", (string?)channel.Element("description"));
        Assert.Equal(" Custom Author ", (string?)channel.Element(XName.Get("author", "http://www.itunes.com/dtds/podcast-1.0.dtd")));
    }

    [Fact]
    public void MissingAndDuplicateNumbersNeverGetSyntheticDates()
    {
        var clean = Feed with { AuthMode = "none", Token = null };
        var album = new PodcastAlbum(clean.AlbumId, "Show", null, null, false,
            [Episode(1, 2, "Duplicate A"), Episode(1, 2, "Duplicate B"), Episode(null, 3, "No disc"), Episode(2, 1, "Valid")]);
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var result = RssWriter.Build(Settings(clean), clean, album, now, default);
        Assert.Equal(result.Bytes, RssWriter.Build(Settings(clean), clean, album with { Episodes = album.Episodes.Reverse().ToArray() }, now, default).Bytes);
        var channel = Parse(result.Bytes);
        var dated = Assert.Single(channel.Elements("item"), item => item.Element("pubDate") is not null);
        Assert.Equal("Valid", (string?)dated.Element("title"));
        Assert.All(channel.Descendants("enclosure"), element => Assert.DoesNotContain("?", element.Attribute("url")!.Value));
    }

    [Fact]
    public void AlbumLookupClassifiesAvailabilityErrorsButPropagatesUnexpectedFailures()
    {
        var library = DispatchProxy.Create<ILibraryManager, EventLibrary>();
        var source = (EventLibrary)(object)library;
        var reader = new AlbumReader(new JellyfinLibraryAdapter(library, null!), new MediaFileService(), TimeProvider.System);
        void Check(Exception cause, FailureKind expected)
        {
            source.LookupFailure = cause;
            var failure = Assert.Throws<LibraryUnavailableException>(() => reader.AlbumExists(Feed.AlbumId));
            Assert.Equal(expected, failure.Kind);
            Assert.Same(cause, failure.InnerException);
        }

        Check(new TimeoutException(), FailureKind.DeadlineExceeded);
        Check(new QueryException(), FailureKind.LibraryQuery);
        Check(new IOException(), FailureKind.StorageUnavailable);
        Check(new UnauthorizedAccessException(), FailureKind.StorageUnavailable);
        source.LookupFailure = new InvalidOperationException();
        Assert.Same(source.LookupFailure, Assert.Throws<InvalidOperationException>(() => reader.AlbumExists(Feed.AlbumId)));
        source.LookupFailure = new OperationCanceledException();
        Assert.Same(source.LookupFailure, Assert.Throws<OperationCanceledException>(() => reader.AlbumExists(Feed.AlbumId)));
    }

    private sealed class QueryException : System.Data.Common.DbException;

    [Fact]
    public async Task CacheRejectsInFlightEntriesAcrossEventsExpiryAndRevisions()
    {
        var library = DispatchProxy.Create<ILibraryManager, EventLibrary>();
        var source = (EventLibrary)(object)library;
        var clock = new TestClock();
        using var events = new LibraryEventInvalidator(library, NullLogger<LibraryEventInvalidator>.Instance, clock);
        await events.StartAsync(default);
        var cache = new FeedCache(clock, events);
        var settings = Settings(Feed);
        var slot = cache.GetSlot(settings, Feed)!;
        Assert.Null(cache.Find(slot, settings));
        Assert.Equal(RebuildReason.NotCached, slot.Reason);
        var generation = events.Generation;
        clock.Seconds = 2;
        source.Change("ItemUpdated");
        Assert.Null(cache.Publish(slot, settings, [1, 2], "etag", generation, default));
        Assert.Empty(cache.Diagnostics(settings));

        generation = events.Generation;
        clock.Seconds = 14; // Publication after a 12-second build starts a 10-second lifetime.
        var metrics = new GenerationMetrics(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(9),
            TimeSpan.FromSeconds(1), 42, slot.Reason);
        var fresh = cache.Publish(slot, settings, [1, 2], "etag", generation, metrics);
        Assert.NotNull(fresh);
        var snapshot = Assert.Single(cache.Diagnostics(settings));
        Assert.Equal(Feed.Id, snapshot.FeedId);
        Assert.Equal(12000, snapshot.DurationMs);
        Assert.Equal(9000, snapshot.MediaInspectionMs);
        Assert.Equal(42, snapshot.EpisodeCount);
        Assert.Equal(2, snapshot.RssBytes);
        Assert.Equal("NotCached", snapshot.Reason);
        Assert.Empty(cache.Diagnostics(Settings(Feed, 2)));

        var other = cache.GetSlot(settings, Feed with { Id = Guid.NewGuid() })!;
        var neighbor = cache.Publish(other, settings, [3], "other", generation, default);
        Assert.NotNull(neighbor);
        var oversized = GC.AllocateUninitializedArray<byte>(32 * 1024 * 1024 + 1);
        Assert.Null(cache.Publish(slot, settings, oversized, "oversized", generation, metrics));
        Assert.Same(fresh, cache.Find(slot, settings));
        Assert.Same(neighbor, cache.Find(other, settings));

        clock.Seconds = 23;
        Assert.Same(fresh, cache.Find(slot, settings));
        clock.Seconds = 24;
        Assert.Empty(cache.Diagnostics(settings));
        Assert.Null(cache.Find(slot, settings));
        Assert.Equal(RebuildReason.Expired, slot.Reason);
        Assert.NotNull(cache.Publish(slot, settings, [3], "etag", generation, metrics with { Reason = slot.Reason }));
        Assert.Equal("Expired", Assert.Single(cache.Diagnostics(settings)).Reason);
        source.Change("ItemRemoved");
        Assert.Empty(cache.Diagnostics(settings));
        Assert.Null(cache.Find(slot, settings));
        Assert.Null(cache.Find(slot, settings)); // Recheck under the rebuild gate.
        Assert.Equal(RebuildReason.LibraryChanged, slot.Reason);
        cache.Advance(2);
        Assert.Null(cache.GetSlot(settings, Feed));
        Assert.Null(cache.Publish(slot, settings, [4], "etag", events.Generation, default));
        var revision2 = Settings(Feed, 2);
        Assert.NotSame(slot, cache.GetSlot(revision2, Feed));
        await events.StopAsync(default);
        var stopped = events.Generation;
        source.Change("ItemAdded");
        Assert.Equal(stopped, events.Generation);
    }

    private static PodcastEpisode Episode(int? disc, int track, string title) =>
        new(Guid.NewGuid(), title, null, null, null, disc, track, TimeSpan.TicksPerSecond, 123, "audio/mpeg");

    private static XElement Parse(byte[] bytes) => XDocument.Load(new MemoryStream(bytes)).Root!.Element("channel")!;

    private sealed class TestClock : TimeProvider
    {
        public long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    [Fact]
    public void FailuresAreSanitizedAndThrottledIndependentlyByFeedOperationAndCategory()
    {
        var clock = new TestClock();
        var log = new CaptureLogger();
        var diagnostics = new DeliveryDiagnostics(clock, log);
        var error = new LibraryUnavailableException(FailureKind.StorageUnavailable,
            new IOException($"/private/media?token={Token}"));
        diagnostics.Failure(Operation.AlbumRead, error, Feed);
        clock.Seconds = 59;
        diagnostics.Failure(Operation.AlbumRead, error, Feed);
        var first = Assert.Single(log.Messages);
        Assert.Contains("StorageUnavailable", first);
        Assert.Contains("AlbumRead", first);
        Assert.Contains("IOException", first);
        Assert.Contains(Feed.Id.ToString(), first);
        diagnostics.Failure(Operation.AlbumRead, new InvalidOperationException(Token), Feed);
        Assert.Contains("Unexpected", log.Messages[1]);
        var other = Feed with { Id = Guid.NewGuid() };
        diagnostics.Failure(Operation.AlbumRead, error, other);
        Assert.Contains(other.Id.ToString(), log.Messages[2]);
        diagnostics.Failure(Operation.AudioDelivery, error, Feed);
        Assert.Contains("AudioDelivery", log.Messages[3]);
        clock.Seconds = 60;
        diagnostics.Failure(Operation.AlbumRead, error, Feed);
        Assert.Equal(first, log.Messages[4]);
        Assert.All(log.Messages, message =>
        {
            Assert.DoesNotContain(Token, message);
            Assert.DoesNotContain("/private", message);
        });
    }

    [Fact]
    public void SkippedTracksAreSummarizedWithoutLoggingAlbumMetadata()
    {
        var log = new CaptureLogger();
        var diagnostics = new DeliveryDiagnostics(new TestClock(), log);
        var album = new PodcastAlbum(Feed.AlbumId, Token, null, null, false, [])
            { IneligibleTracks = 2, UnavailableTracks = 3 };
        diagnostics.FeedWarnings(Feed, album, false);
        diagnostics.FeedWarnings(Feed, album, false);
        var message = Assert.Single(log.Messages);
        Assert.Contains("2 ineligible", message);
        Assert.Contains("3 unavailable", message);
        Assert.DoesNotContain(Token, message);
    }

    [Fact]
    public void SlowGenerationWarningsAreLimitedWithoutLosingDebugMeasurements()
    {
        var clock = new TestClock();
        var log = new CaptureLogger();
        var diagnostics = new DeliveryDiagnostics(clock, log);
        var metrics = new GenerationMetrics(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3),
            TimeSpan.FromSeconds(1), 12, RebuildReason.Expired);
        diagnostics.FeedGenerated(Feed, metrics with { MediaInspection = TimeSpan.Zero }, 512);
        diagnostics.FeedGenerated(Feed, metrics, 512);
        diagnostics.FeedGenerated(Feed, metrics, 512);
        clock.Seconds = 60;
        diagnostics.FeedGenerated(Feed, metrics, 512);
        Assert.Equal([LogLevel.Debug, LogLevel.Warning, LogLevel.Debug, LogLevel.Warning], log.Levels);
        Assert.Contains("5000", log.Messages[1]);
        Assert.Contains("Expired", log.Messages[1]);
        Assert.DoesNotContain(Token, log.Messages[1]);
    }

    [Fact]
    public void DisabledWarningsDoNotConsumeThrottleWindows()
    {
        var log = new CaptureLogger { WarningsEnabled = false };
        var diagnostics = new DeliveryDiagnostics(new TestClock(), log);
        var metrics = new GenerationMetrics(TimeSpan.FromSeconds(6), default, default, 1, RebuildReason.NotCached);
        diagnostics.FeedGenerated(Feed, metrics, 512);
        diagnostics.Failure(Operation.AlbumRead, new LibraryUnavailableException(), Feed);
        log.WarningsEnabled = true;
        diagnostics.FeedGenerated(Feed, metrics, 512);
        diagnostics.Failure(Operation.AlbumRead, new LibraryUnavailableException(), Feed);
        Assert.Equal([LogLevel.Debug, LogLevel.Warning, LogLevel.Warning], log.Levels);
    }

    [Fact]
    public async Task InvalidationSamplingDoesNotSuppressEvents()
    {
        var library = DispatchProxy.Create<ILibraryManager, EventLibrary>();
        var source = (EventLibrary)(object)library;
        var clock = new TestClock();
        var log = new CaptureLogger();
        using var events = new LibraryEventInvalidator(library, log, clock);
        await events.StartAsync(default);
        source.Change("ItemAdded");
        clock.Seconds = 59;
        source.Change("ItemUpdated");
        Assert.Single(log.Messages);
        clock.Seconds = 60;
        source.Change("ItemRemoved");
        Assert.Equal([LogLevel.Debug, LogLevel.Debug], log.Levels);
        Assert.Equal(3, events.Generation);
    }

    private sealed class CaptureLogger : ILogger<DeliveryDiagnostics>, ILogger<LibraryEventInvalidator>
    {
        public List<string> Messages { get; } = [];
        public List<LogLevel> Levels { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool WarningsEnabled { get; set; } = true;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.Warning || WarningsEnabled;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Assert.Null(exception);
            Levels.Add(level);
            Messages.Add(formatter(state, exception));
        }
    }

    public class EventLibrary : DispatchProxy
    {
        private readonly Dictionary<string, EventHandler<ItemChangeEventArgs>> _handlers = [];
        public Exception? LookupFailure { get; set; }

        public void Change(string eventName)
        {
            if (_handlers.TryGetValue(eventName, out var handler)) { handler(this, new ItemChangeEventArgs { Item = new Audio() }); }
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod!.Name;
            if (name == nameof(ILibraryManager.GetItemById) && LookupFailure is { } error) throw error;
            if (name.StartsWith("add_", StringComparison.Ordinal)) { _handlers.Add(name[4..], (EventHandler<ItemChangeEventArgs>)args![0]!); }
            else if (name.StartsWith("remove_", StringComparison.Ordinal)) { _handlers.Remove(name[7..]); }
            else { throw new InvalidOperationException(); }
            return null;
        }
    }
}

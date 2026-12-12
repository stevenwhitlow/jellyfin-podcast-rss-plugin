using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.PodcastRSS;

[ApiController]
[AllowAnonymous]
[Route("PodcastRSS/{slug}")]
public sealed class PodcastController(AlbumReader albums, FeedCache cache, LibraryEventInvalidator events,
    DeliveryLimits limits, TimeProvider clock, DeliveryDiagnostics diagnostics) : ControllerBase
{
    [HttpGet("rss.xml")]
    [HttpHead("rss.xml")]
    public async Task<IActionResult> Rss([FromRoute] string slug)
    {
        SetPrivacyHeaders();
        FeedDefinition? activeFeed = null;
        var operation = Operation.RssLookup;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (Access(slug, "rss.xml") is not { } access) { return NotFound(); }
                var (settings, feed) = access;
                activeFeed = feed;
                operation = Operation.RssLookup;
                if (cache.GetSlot(settings, feed) is not { } slot) { continue; }
                var entry = cache.Find(slot, settings);
                if (entry is null)
                {
                    await slot.Gate.WaitAsync(deadline.Token).ConfigureAwait(false);
                    try
                    {
                        if (!IsRevisionCurrent(settings)) { continue; }
                        entry = cache.Find(slot, settings);
                        if (entry is null)
                        {
                            using var permit = limits.TryMetadata();
                            if (permit is null) { return Overloaded(); }
                            var generation = events.Generation;
                            operation = Operation.AlbumRead;
                            var started = clock.GetTimestamp();
                            var album = albums.Read(feed.AlbumId, deadline.Token);
                            if (album is null)
                            {
                                if (!IsRevisionCurrent(settings) || generation != events.Generation) { continue; }
                                return NotFound();
                            }

                            operation = Operation.RssGeneration;
                            var rssStarted = clock.GetTimestamp();
                            var (bytes, tag, undated) = RssWriter.Build(settings, feed, album, clock.GetUtcNow(), deadline.Token);
                            var metrics = new GenerationMetrics(clock.GetElapsedTime(started, rssStarted) - album.MediaInspection,
                                album.MediaInspection, clock.GetElapsedTime(rssStarted), album.Episodes.Count, slot.Reason);
                            diagnostics.FeedWarnings(feed, album, undated);
                            deadline.Token.ThrowIfCancellationRequested();
                            if (!IsRevisionCurrent(settings)) { continue; }
                            entry = cache.Publish(slot, settings, bytes, tag, generation, metrics);
                            if (entry is null) { continue; }
                            diagnostics.FeedGenerated(feed, metrics, bytes.Length);
                        }
                    }
                    finally
                    {
                        slot.Gate.Release();
                    }
                }

                if (!IsRevisionCurrent(settings) || !cache.IsCurrent(entry, settings)) { continue; }
                Response.Headers.ETag = entry.ETag;
                if (EntityTagHeaderValue.TryParseList(Request.Headers.IfNoneMatch, out var validators)
                    && validators.Any(tag => tag.Tag == "*" || tag.Tag == entry.ETag))
                {
                    return StatusCode(StatusCodes.Status304NotModified);
                }

                const string contentType = "application/rss+xml; charset=utf-8";
                if (HttpMethods.IsHead(Request.Method))
                {
                    Response.ContentType = contentType;
                    Response.ContentLength = entry.Bytes.LongLength;
                    return new EmptyResult();
                }

                return File(entry.Bytes, contentType);
            }

            return Access(slug, "rss.xml") is null ? NotFound() : Overloaded();
        }
        catch (Exception e)
        {
            return Failure(e, operation, activeFeed);
        }
    }

    [HttpGet("audio/{trackId}")]
    [HttpHead("audio/{trackId}")]
    public IActionResult Audio([FromRoute] string slug, [FromRoute] string trackId) => Media(slug, trackId);

    [HttpGet("artwork")]
    [HttpHead("artwork")]
    public IActionResult Artwork([FromRoute] string slug) => Media(slug, null);

    private IActionResult Media(string slug, string? trackId)
    {
        SetPrivacyHeaders();
        FeedDefinition? activeFeed = null;
        var resource = trackId is null ? "artwork" : $"audio/{trackId}";
        var id = Guid.Empty;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (Access(slug, resource) is not { } access) { return NotFound(); }
                var (settings, feed) = access;
                activeFeed = feed;
                if (trackId is not null && (trackId.Length != 32 || trackId.AsSpan().ContainsAnyExcept("0123456789abcdef".AsSpan())
                    || !Guid.TryParseExact(trackId, "N", out id) || id == Guid.Empty))
                {
                    return NotFound();
                }

                var streamPermit = limits.TryStream(settings.MaxConcurrentStreams);
                if (streamPermit is null) { return Overloaded(); }
                var handoff = false;
                OpenMedia? media = null;
                try
                {
                    using var metadataPermit = limits.TryMetadata();
                    if (metadataPermit is null) { return Overloaded(); }
                    var generation = events.Generation;
                    media = trackId is null ? albums.OpenArtwork(feed.AlbumId, deadline.Token)
                        : albums.OpenAudio(feed.AlbumId, id, deadline.Token);
                    deadline.Token.ThrowIfCancellationRequested();
                    if (!IsRevisionCurrent(settings) || generation != events.Generation) { continue; }
                    if (media is null) { return NotFound(); }
                    var result = new LeasedFileResult(media.Stream, media.ContentType, streamPermit)
                    {
                        EnableRangeProcessing = true,
                        LastModified = media.LastModified,
                        EntityTag = EntityTagHeaderValue.Parse(media.ETag)
                    };
                    Response.RegisterForDispose(streamPermit);
                    Response.RegisterForDisposeAsync(media.Stream);
                    handoff = true;
                    return result;
                }
                finally
                {
                    if (!handoff)
                    {
                        try { media?.Stream.Dispose(); } finally { streamPermit.Dispose(); }
                    }
                }
            }

            return Access(slug, resource) is null ? NotFound() : Overloaded();
        }
        catch (Exception e)
        {
            return Failure(e, trackId is null ? Operation.ArtworkDelivery : Operation.AudioDelivery, activeFeed);
        }
    }

    private (FeedSettings Settings, FeedDefinition Feed)? Access(string slug, string resource)
    {
        var target = (HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget).AsSpan();
        var queryStart = target.IndexOf('?');
        var rawPath = queryStart < 0 ? target : target[..queryStart];
        if (rawPath.Contains('%')) { return null; }
        var origin = Request.Headers.Origin;
        var settings = Plugin.Instance?.FeedConfiguration.Current;
        if (settings is null || FeedAccess.Authorize(settings, slug, Request.QueryString) is not { } feed
            || !string.Equals(Request.Path.Value, $"/PodcastRSS/{slug}/{resource}", StringComparison.Ordinal))
        {
            return null;
        }

        // Jellyfin runs global CORS before routing; endpoint CORS metadata
        // is unsupported there. Never return the protected resource cross-origin.
        if (origin.Count != 0 && (origin.Count != 1
            || !string.Equals(origin[0], new Uri(settings.PublicBaseUrl).GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return (settings, feed);
    }

    private static bool IsRevisionCurrent(FeedSettings settings) => ReferenceEquals(Plugin.Instance?.FeedConfiguration.Current, settings);

    private void SetPrivacyHeaders()
    {
        Response.Headers.CacheControl = "private, no-cache, no-transform";
        Response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private IActionResult Overloaded()
    {
        Response.Headers.RetryAfter = "2";
        return StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    private IActionResult Failure(Exception exception, Operation operation, FeedDefinition? feed)
    {
        if (exception is OperationCanceledException && HttpContext.RequestAborted.IsCancellationRequested) { return new EmptyResult(); }
        diagnostics.Failure(operation, exception, feed);
        if (exception is LibraryUnavailableException or OperationCanceledException) { return Overloaded(); }
        return StatusCode(StatusCodes.Status500InternalServerError);
    }

    private sealed class LeasedFileResult(Stream stream, string contentType, IDisposable permit) : FileStreamResult(stream, contentType)
    {
        public override async Task ExecuteResultAsync(ActionContext context)
        {
            try { await base.ExecuteResultAsync(context).ConfigureAwait(false); }
            finally { permit.Dispose(); }
        }
    }
}

public sealed class DeliveryLimits
{
    private readonly SemaphoreSlim _metadata = new(4, 4);
    private int _streams;

    public IDisposable? TryMetadata() => _metadata.Wait(0) ? new Permit(() => _metadata.Release()) : null;

    internal IDisposable? TryStream(int maximum)
    {
        while (true)
        {
            var count = Volatile.Read(ref _streams);
            if (count >= maximum) { return null; }
            if (Interlocked.CompareExchange(ref _streams, count + 1, count) == count)
            {
                return new Permit(() => Interlocked.Decrement(ref _streams));
            }
        }
    }

    private sealed class Permit(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}

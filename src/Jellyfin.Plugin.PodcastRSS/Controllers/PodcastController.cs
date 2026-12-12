using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.PodcastRSS;

[ApiController]
[AllowAnonymous]
[Route("PodcastRSS/{slug}")]
public sealed class PodcastController(AlbumReader albums, FeedCache cache, LibraryEventInvalidator events,
    DeliveryLimits limits, TimeProvider clock, ILogger<PodcastController> logger) : ControllerBase
{
    [HttpGet("rss.xml")]
    [HttpHead("rss.xml")]
    public async Task<IActionResult> Rss([FromRoute] string slug)
    {
        SetPrivacyHeaders();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (Access(slug, "rss.xml") is not { } access) { return NotFound(); }
                var (settings, feed) = access;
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
                            var album = albums.Read(feed.AlbumId, deadline.Token);
                            if (album is null)
                            {
                                if (!IsRevisionCurrent(settings) || generation != events.Generation) { continue; }
                                return NotFound();
                            }

                            var (bytes, tag, undated) = RssWriter.Build(settings, feed, album, clock.GetUtcNow(), deadline.Token);
                            if (undated && limits.ShouldLogUndated(clock))
                            {
                                logger.LogWarning("Podcast RSS omitted synthetic dates for invalid or ambiguous track numbering in feed {FeedId}.", feed.Id);
                            }
                            deadline.Token.ThrowIfCancellationRequested();
                            if (!IsRevisionCurrent(settings)) { continue; }
                            entry = cache.Publish(slot, settings, bytes, tag, generation);
                            if (entry is null) { continue; }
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
            return Failure(e);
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
            return Failure(e);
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

    private IActionResult Failure(Exception exception)
    {
        if (exception is OperationCanceledException && HttpContext.RequestAborted.IsCancellationRequested) { return new EmptyResult(); }
        if (exception is LibraryUnavailableException or OperationCanceledException) { return Overloaded(); }
        if (limits.ShouldLogFailure(clock)) { logger.LogError("Podcast RSS delivery failed unexpectedly."); }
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
    private long _lastFailure;
    private long _lastUndated;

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

    internal bool ShouldLogFailure(TimeProvider clock) => ShouldLog(clock, ref _lastFailure);
    internal bool ShouldLogUndated(TimeProvider clock) => ShouldLog(clock, ref _lastUndated);

    private static bool ShouldLog(TimeProvider clock, ref long lastLog)
    {
        var last = Interlocked.Read(ref lastLog);
        var now = clock.GetTimestamp();
        return (last == 0 || clock.GetElapsedTime(last, now) >= TimeSpan.FromMinutes(1))
            && Interlocked.CompareExchange(ref lastLog, now, last) == last;
    }

    private sealed class Permit(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}

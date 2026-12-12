using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.PodcastRSS;

[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("PodcastRSS/Admin")]
public sealed class ManagementController(AlbumReader albums, LibraryEventInvalidator invalidator,
    DeliveryLimits limits, DeliveryDiagnostics diagnostics, FeedCache cache) : ControllerBase
{
    [HttpGet("Diagnostics")]
    public IActionResult Diagnostics()
    {
        Response.Headers.CacheControl = "no-store";
        var settings = Plugin.Instance?.FeedConfiguration.Current;
        return settings is null ? NotFound() : Ok(new { feeds = cache.Diagnostics(settings) });
    }

    [HttpGet("Albums")]
    public IActionResult Albums([FromQuery] Guid? libraryId, [FromQuery] string? search, [FromQuery] int offset = 0, [FromQuery] int limit = 50, CancellationToken cancellationToken = default)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-PodcastRSS-Refresh-Degraded"] = invalidator.RefreshDegraded ? "true" : "false";
        if (offset < 0 || limit is < 1 or > 100 || search?.Length > 200) return BadRequest(new { message = "Invalid album search parameters." });
        using var permit = limits.TryMetadata();
        if (permit is null) { Response.Headers.RetryAfter = "2"; return StatusCode(503, new { message = "Library is temporarily unavailable." }); }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try { return Ok(albums.Search(libraryId, search, offset, limit, deadline.Token)); }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                diagnostics.Failure(Operation.AlbumSearch, ex);
            return ex switch
            {
                LibraryUnavailableException => StatusCode(503, new { message = "Library is temporarily unavailable." }),
                OperationCanceledException => StatusCode(503, new { message = "Album lookup timed out." }),
                _ => StatusCode(500, new { message = "Album lookup failed." })
            };
        }
    }

    [HttpPost("Feeds/{slug}/RotateToken")]
    [Consumes("application/json")]
    public IActionResult RotateToken([FromRoute] string slug, [FromBody] RotateTokenRequest? request)
    {
        Response.Headers.CacheControl = "no-store";
        if (request is null) return BadRequest(new { message = "A revision is required." });
        if (Plugin.Instance is null) return NotFound();
        try { Plugin.Instance.FeedConfiguration.Rotate(slug, request.Revision); return NoContent(); }
        catch (ConfigurationException ex) { return StatusCode(ex.StatusCode, new { message = ex.Message }); }
        catch (Exception ex)
        {
            diagnostics.Failure(Operation.TokenRotation, ex);
            return StatusCode(500, new { message = "Token rotation failed." });
        }
    }
}

public sealed class RotateTokenRequest
{
    public long? Revision { get; set; }
}

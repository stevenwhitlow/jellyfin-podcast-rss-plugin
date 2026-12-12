using System.Text.Json;
using Jellyfin.Extensions.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.PodcastRSS;

// Action filters run after the host controller's RequiresElevation authorization.
public sealed class FeedConfigurationFilter(LibraryEventInvalidator invalidator, DeliveryDiagnostics diagnostics) : IAsyncActionFilter
{
    private static readonly JsonSerializerOptions InputOptions = new(JsonDefaults.PascalCaseOptions)
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.ActionDescriptor is not ControllerActionDescriptor action || action.ControllerName != "Plugins" ||
            action.ActionName is not ("GetPluginConfiguration" or "UpdatePluginConfiguration") ||
            !context.RouteData.Values.TryGetValue("pluginId", out var raw) || !Guid.TryParse(Convert.ToString(raw), out var id) || id != Plugin.PluginId)
        {
            await next();
            return;
        }

        context.HttpContext.Response.Headers.CacheControl = "no-store";
        if (action.ActionName == "GetPluginConfiguration")
        {
            context.HttpContext.Response.Headers["X-PodcastRSS-Refresh-Degraded"] = invalidator.RefreshDegraded ? "true" : "false";
            await next();
            return;
        }

        if (Plugin.Instance is null) { context.Result = new NotFoundResult(); return; }
        if (!context.HttpContext.Request.HasJsonContentType()) { context.Result = Error("JSON content is required.", 415); return; }
        try
        {
            var input = await JsonSerializer.DeserializeAsync<PluginConfiguration>(context.HttpContext.Request.Body,
                InputOptions, context.HttpContext.RequestAborted);
            if (input is null) throw new ConfigurationException("A configuration document is required.");
            Plugin.Instance.UpdateConfiguration(input);
            context.Result = new NoContentResult();
        }
        catch (JsonException) { context.Result = Error("Invalid configuration document.", 400); }
        catch (ConfigurationException ex) { context.Result = Error(ex.Message, ex.StatusCode); }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException || !context.HttpContext.RequestAborted.IsCancellationRequested)
                diagnostics.Failure(Operation.ConfigurationUpdate, ex);
            context.Result = ex is LibraryUnavailableException
                ? Error("Library is temporarily unavailable.", 503)
                : Error("Configuration could not be saved.", 500);
        }
    }

    private static ObjectResult Error(string message, int status) => new(new { message }) { StatusCode = status };
}

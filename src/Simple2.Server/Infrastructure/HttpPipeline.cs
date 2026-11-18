using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;
using Simple2.Contracts;
using Simple2.Server.Configuration;

namespace Simple2.Server.Infrastructure;

internal static class HttpPipeline
{
    public static void UseSafeErrorsAndHeaders(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self' 'wasm-unsafe-eval'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; font-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'; object-src 'none'";
            if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path == "/verify-email")
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers.Pragma = "no-cache";
            }
            try
            {
                var settings = context.RequestServices.GetRequiredService<ServerSettings>();
                if (!context.Request.IsHttps && settings.IsPrivateHttpEnvironment && context.Connection.RemoteIpAddress is { } remote && !IPAddress.IsLoopback(remote))
                    throw new ApiFault(400, "https_required", "Development HTTP is restricted to loopback. Use HTTPS for remote access.");
                if (!context.Request.IsHttps && !settings.IsPrivateHttpEnvironment)
                    throw new ApiFault(400, "https_required", "HTTPS is required.");
                await next(context);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                if (!context.Response.HasStarted) context.Response.StatusCode = 499;
            }
            catch (Exception exception) when (!context.Response.HasStarted)
            {
                var fault = exception switch
                {
                    ApiFault known => known,
                    BadHttpRequestException bad when bad.StatusCode == 413 => new ApiFault(400, "validation_failed", "The request exceeds the upload size limit."),
                    BadHttpRequestException or JsonException or DecoderFallbackException or InvalidDataException => new ApiFault(400, "validation_failed", "The request body, content type, or parameters are invalid."),
                    DbUpdateConcurrencyException => new ApiFault(409, "conversation_changed", "The resource changed. Reload before trying again."),
                    _ => new ApiFault(500, "internal_error", "The request could not be completed. Try again later.")
                };
                if (fault.Status == 500)
                    app.Logger.LogError("Request failed with {ExceptionType}; sensitive exception details suppressed.", exception.GetType().Name);
                context.Response.StatusCode = fault.Status;
                await context.Response.WriteAsJsonAsync(fault.Error, JsonDefaults.Options, context.RequestAborted);
            }
        });
    }

    public static void UseApiCsrf(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api") &&
                (HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsPut(context.Request.Method) ||
                 HttpMethods.IsPatch(context.Request.Method) || HttpMethods.IsDelete(context.Request.Method)))
            {
                // Never let antiforgery fall back to reading a multipart form before validating the header.
                if (string.IsNullOrWhiteSpace(context.Request.Headers["X-CSRF-TOKEN"]))
                    throw new ApiFault(400, "csrf_invalid", "A security token header is required. Refresh the session and try again.");
                try { await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context); }
                catch (AntiforgeryValidationException)
                { throw new ApiFault(400, "csrf_invalid", "The security token is missing or expired. Refresh the session and try again."); }
            }
            await next(context);
        });
    }

    public static void MapUiAndApiFallbacks(this WebApplication app)
    {
        // Only known UI routes get an SPA fallback. An absent frontend never disguises an API result as HTML.
        foreach (var route in new[] { "/", "/login", "/verify-email", "/chat", "/chat/{id:guid}", "/admin" })
        {
            app.MapGet(route, (HttpContext context, IWebHostEnvironment environment) =>
            {
                var file = environment.WebRootFileProvider.GetFileInfo("index.html");
                return file.Exists
                    ? Results.Stream(file.CreateReadStream(), "text/html; charset=utf-8")
                    : Results.Json(new ApiError("The frontend is not built. Add Simple2.Client and rebuild the host; the API is available.", "client_not_built"), statusCode: 503);
            });
        }
        app.MapFallback((HttpContext context) => Results.Json(new ApiError("The requested resource was not found.", "not_found"), statusCode: 404));
    }
}

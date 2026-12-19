using System.Runtime.InteropServices;
using CloudflarePlayground;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics.AddAspNetCoreInstrumentation())
    .WithTracing(tracing => tracing.AddAspNetCoreInstrumentation());

var siteOrigin = builder.Configuration["SITE_ORIGIN"]
    ?? throw new InvalidOperationException("Set SITE_ORIGIN to the Astro site's origin.");
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
    policy.WithOrigins(siteOrigin).WithMethods("GET")));

var app = builder.Build();
app.UseCors();
app.MapGet("/health", () => Results.Ok());
app.MapGet("/api/status", (HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    app.Logger.LogInformation("Hybrid API served status request {RequestId}", context.TraceIdentifier);
    return Results.Ok(new
    {
        service = "Hybrid.Api",
        runtime = RuntimeInformation.FrameworkDescription,
        region = builder.Configuration["API_REGION"] ?? "Local",
        timestampUtc = DateTimeOffset.UtcNow,
        requestId = context.TraceIdentifier
    });
});

app.Run();

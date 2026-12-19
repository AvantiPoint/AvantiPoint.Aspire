using System.Runtime.InteropServices;

var builder = WebApplication.CreateBuilder(args);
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

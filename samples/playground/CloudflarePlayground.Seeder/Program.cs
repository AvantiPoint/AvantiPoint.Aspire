using AvantiPoint.Aspire.Cloudflare.R2;
using CloudflarePlayground;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// A local-only provisioning step: connects to the R2 bucket and uploads the data file the API
// serves. Think of it as a migration/seed task. It runs to completion during `aspire run`; it is
// NOT deployed to Cloudflare (excluded from the manifest in the AppHost).

var builder = Host.CreateApplicationBuilder(args);
builder.AddServiceDefaults();
builder.AddR2Client("uploads");

using var host = builder.Build();
// Start the telemetry providers before the one-shot upload, then flush on shutdown.
await host.StartAsync();

var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Seeder");
var r2 = host.Services.GetRequiredService<IR2Client>();

// The data the API will serve and the frontend will render.
const string Key = "data.json";
const string Data = """
{
  "title": "AvantiPoint Aspire for Cloudflare",
  "tagline": "Seeded into R2, served by the API, rendered by Pages.",
  "features": [
    { "name": "R2 Storage", "description": "S3-compatible object storage, emulated locally with MinIO." },
    { "name": "Containers", "description": "Your .NET API runs as a Cloudflare Container." },
    { "name": "Pages", "description": "Your JavaScript frontend is deployed to Cloudflare Pages." }
  ]
}
""";

logger.LogInformation("Uploading playground data to R2.");

await r2.PutObjectAsync(Key, Data, "application/json");

logger.LogInformation("Uploaded playground data to R2.");
await host.StopAsync();

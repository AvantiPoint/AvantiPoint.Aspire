namespace AvantiPoint.Aspire.Hosting.Cloudflare.IntegrationTests.Dashboard.Cloud;

internal sealed class DashboardCliFailure(string command, int exitCode, string stdout, string stderr, IEnumerable<string> events)
    : InvalidOperationException($"{command} failed (exit {exitCode}). {DashboardTestDiagnostics.Describe(stdout, stderr, events)}");

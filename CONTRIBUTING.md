# Contributing

Start with an issue for substantial API or architecture changes. Include the affected package, behavior and a small reproducible example. Never include credentials or generated publish artifacts.

## Build and test

Use a .NET 10 SDK and Aspire CLI 17.0.2. `global.json` deliberately does not pin an SDK version. Use Node.js 24 for JavaScript builds, the TypeScript AppHost and the Pages subprocess regression test.

When changing hosting APIs, regenerate the [TypeScript sample](samples/typescript/README.md) with `aspire restore` from `samples/typescript` after `npm ci`. Run `npm run check` and the sample's credential-free interop validation. Keep the C# and TypeScript examples in the [quickstart](docs/src/content/docs/cloudflare/getting-started/quickstart.mdx) in sync.

```bash
dotnet build AvantiPoint.Aspire.slnx -c Release
dotnet test --project tests/AvantiPoint.Aspire.Hosting.Cloudflare.Pages.Tests/AvantiPoint.Aspire.Hosting.Cloudflare.Pages.Tests.csproj -c Release
```

The repository uses native Microsoft Testing Platform, so use `--project` or `--solution`, not a positional solution argument. The unit-test project allowlist in `.github/workflows/ci.yml` excludes `IntegrationTests`. Run those projects individually for a credential-free unit suite.

```bash
dotnet test --solution AvantiPoint.Aspire.slnx -c Release
```

The solution-wide command also includes integration tests. Playground end-to-end tests need Docker and Node/npm/wrangler and may start containers; they do not require a Cloudflare token. MinIO is used only for local R2 emulation and is omitted in publish/deploy mode. Its community image is pinned by digest; the test checks image availability before starting the AppHost. Real-cloud tests validate token activeness, R2 CRUD, and the actual publish/deploy steps for an isolated Worker with an R2 binding, including HTTP content and verified cleanup through scoped Cloudflare APIs. These tests require Cloudflare credentials and create/delete randomly named `ap-aspire-it-*` resources; they do not deploy the playground or modify production routes/domains. Review their implementation before opting in; do not use a production account. Missing prerequisites cause individual gated tests to skip, not the whole integration project.

For docs changes, run `npm ci`, `npm run check` and `npm run build` in `docs`. Keep public examples complete with package setup and imports.

## Pull requests

Explain the observable change, related issues and validation actually performed. Preserve existing C# consumers. Keep one new type per file, use the existing `.slnx` solution and shared build templates, and do not add SDK pins, NuGet configuration files or bespoke build wrappers. Pull requests build unsigned; trusted pushes to master retain signing through the shared template.

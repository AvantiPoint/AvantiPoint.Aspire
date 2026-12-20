import { readFileSync } from 'node:fs';
import { setTimeout as sleep } from 'node:timers/promises';

// A missing release asset must not leave a documented install command pointing at a nonexistent version.
const requiredPackages = [
  'AvantiPoint.Aspire.Hosting.Cloudflare',
  'AvantiPoint.Aspire.Hosting.Cloudflare.Azure',
  'AvantiPoint.Aspire.Hosting.Cloudflare.Pages',
  'AvantiPoint.Aspire.Hosting.Cloudflare.R2',
  'AvantiPoint.Aspire.Hosting.Extensions',
  'AvantiPoint.Aspire.Cloudflare.R2',
];

// GitHub publishes the release before NuGet finishes validating the packages.
// Check the complete release, including newly added integrations.
export async function publishedVersion(release, { request = fetch, attempts = 30, wait = sleep } = {}) {
  const { tagName: version, assets } = release;
  if (release.isDraft || release.isPrerelease || typeof version !== 'string' || !/^\d+\.\d+\.\d+$/.test(version)) {
    throw new Error('Expected a stable AvantiPoint release');
  }
  const suffix = `.${version}.nupkg`;
  const pending = new Set();
  for (const { name } of assets) {
    if (!name.endsWith('.nupkg')) continue;
    if (!name.endsWith(suffix) || !/^AvantiPoint\.Aspire\.[A-Za-z0-9.]+$/.test(name)) {
      throw new Error(`Unexpected package in release ${version}: ${name}`);
    }
    pending.add(name.slice(0, -suffix.length).toLowerCase());
  }
  for (const id of requiredPackages) {
    if (!pending.has(id.toLowerCase())) throw new Error(`Missing ${id} package`);
  }

  for (let attempt = 1; attempt <= attempts; attempt++) {
    await Promise.all([...pending].map(async id => {
      const url = `https://api.nuget.org/v3-flatcontainer/${id}/${version}/${id}.nuspec`;
      const response = await request(url, { signal: AbortSignal.timeout(15_000) }).catch(() => null);
      if (response?.ok) pending.delete(id);
      await response?.body?.cancel();
    }));
    if (!pending.size) return version;
    console.error(`Waiting for ${version} on NuGet.org: ${[...pending].join(', ')}`);
    if (attempt < attempts) await wait(60_000);
  }
  throw new Error('Incomplete NuGet publication. Retry Docs after indexing completes.');
}

if (import.meta.main) {
  const release = JSON.parse(readFileSync(0, 'utf8'));
  console.log(`AVANTIPOINT_PACKAGE_VERSION=${await publishedVersion(release)}`);
}

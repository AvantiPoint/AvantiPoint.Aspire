import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { packageVersion } from '../src/package-version.mjs';

const { sdk } = JSON.parse(await readFile('../samples/typescript/aspire.config.json', 'utf8'));

async function page(path) {
  const html = await readFile(`dist/cloudflare/${path}/index.html`, 'utf8');
  assert.doesNotMatch(html, /available-17\.0-package-version|\$AVANTIPOINT_VERSION/, path);
  return html;
}

function codeBlocks(html) {
  // Check the displayed code, ignoring highlighting spans and copy-button attributes.
  return [...html.matchAll(/<pre\b[^>]*>([\s\S]*?)<\/pre>/g)].map(([, code]) =>
    code.replaceAll('</div>', '\n').replace(/<[^>]+>/g, '').replace(/&(?:quot|#x22|#34);/g, '"'));
}

const quickstart = codeBlocks(await page('getting-started/quickstart'));
const dashboard = codeBlocks(await page('dashboard/deployment'));
const migration = await page('getting-started/upgrade-to-aspire-17');
assert(migration.includes(packageVersion), 'Upgrade guide is missing the AvantiPoint version');

function checkCommand(blocks, project, id, version) {
  const command = `dotnet add ${project}/${project}.csproj package ${id} --version ${version}`;
  assert(blocks.some(block => block.split('\n').some(line => line.trim() === command)), `Missing command: ${command}`);
}

const config = quickstart.find(block => block.includes('"sdk"') && block.includes('"packages"'));
assert(config, 'Missing TypeScript AppHost configuration');
const appHost = JSON.parse(config);
assert.equal(appHost.sdk.version, sdk.version);
for (const name of ['Cloudflare', 'Cloudflare.R2', 'Cloudflare.Pages', 'Extensions']) {
  const id = `AvantiPoint.Aspire.Hosting.${name}`;
  checkCommand(quickstart, 'AppHost', id, packageVersion);
  assert.equal(appHost.packages[id], packageVersion, id);
}
checkCommand(quickstart, 'Api', 'AvantiPoint.Aspire.Cloudflare.R2', packageVersion);
checkCommand(dashboard, 'AppHost', 'AvantiPoint.Aspire.Hosting.Cloudflare.Azure', packageVersion);
checkCommand(quickstart, 'AppHost', 'Aspire.Hosting.AppHost', sdk.version);
for (const id of ['Aspire.Hosting.Dotnet', 'Aspire.Hosting.JavaScript']) {
  checkCommand(quickstart, 'AppHost', id, sdk.version);
  assert.equal(appHost.packages[id], sdk.version, id);
}
console.log(`Verified rendered examples for AvantiPoint ${packageVersion} and Aspire ${sdk.version}.`);

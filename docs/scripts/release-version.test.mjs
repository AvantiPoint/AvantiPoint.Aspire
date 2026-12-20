import assert from 'node:assert/strict';
import { test } from 'node:test';
import { publishedVersion } from './release-version.mjs';

const core = 'AvantiPoint.Aspire.Hosting.Cloudflare';
const release = {
  tagName: '17.0.99',
  assets: [
    ...[core, `${core}.Azure`, `${core}.Pages`, `${core}.R2`, 'AvantiPoint.Aspire.Hosting.Extensions',
      'AvantiPoint.Aspire.Cloudflare.R2', `${core}.D1`].map(id => ({ name: `${id}.17.0.99.nupkg` })),
    { name: `${core}.17.0.99.snupkg` },
  ],
};

test('waits for every package, only retrying pending packages', async () => {
  const urls = [];
  const version = await publishedVersion(release, {
    request: async url => {
      urls.push(url);
      const requests = urls.filter(item => item === url).length;
      if (url.includes('.azure') && requests === 1) throw new Error('network unavailable');
      return { ok: !url.includes('.azure') || requests >= 3 };
    },
    wait: async () => {},
    attempts: 4,
  });
  assert.equal(version, '17.0.99');
  const url = id => `https://api.nuget.org/v3-flatcontainer/${id}/17.0.99/${id}.nuspec`;
  const azure = url(`${core.toLowerCase()}.azure`);
  const packages = release.assets.filter(asset => asset.name.endsWith('.nupkg'))
    .map(asset => url(asset.name.split('.17.0.99.')[0].toLowerCase()));
  assert.deepEqual(urls, [...packages, azure, azure]);
});

test('never advertises partially published packages', async () => {
  await assert.rejects(publishedVersion(release, {
    request: async url => ({ ok: !url.includes('.azure') }),
    attempts: 1,
  }), /Incomplete NuGet publication/);
});

test('rejects drafts, previews, invalid tags and inconsistent assets before fetching', async () => {
  for (const invalid of [
    { isDraft: true }, { isPrerelease: true }, { tagName: '17.0.99-preview' },
    { tagName: '17.0.99\nOTHER=value' }, { assets: [] },
    { assets: release.assets.filter(asset => !asset.name.includes('.Azure.')) },
    { assets: [...release.assets, { name: `${core}.Pages.17.0.98.nupkg` }] },
  ]) {
    await assert.rejects(publishedVersion({ ...release, ...invalid }, { request: () => assert.fail() }),
      /Expected|Missing|Unexpected/);
  }
});

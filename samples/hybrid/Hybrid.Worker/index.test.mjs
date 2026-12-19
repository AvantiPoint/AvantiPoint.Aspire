import assert from 'node:assert/strict';
import test from 'node:test';
import worker from './index.mjs';

const origin = 'https://api.example.eastus2.azurecontainerapps.io';
const status = { service: 'Hybrid.Api', requestId: '0HNQU3GU7RTFH:00000001' };
const probe = (path = '/api/status', method = 'GET', api = origin) =>
  worker.fetch(new Request(`https://probe.example${path}`, {
    method, headers: { Authorization: 'Bearer private', Cookie: 'private' }
  }), { API_ORIGIN: api });

test('correlates only the Azure status request and never forwards caller input', async t => {
  const fetch = t.mock.method(globalThis, 'fetch', async () =>
    Response.json({ ...status, unrelated: 'private' }, { headers: { 'Set-Cookie': 'private' } }));
  const log = t.mock.method(console, 'log', () => {});
  const result = await probe();
  assert.equal(fetch.mock.callCount(), 1);
  assert.deepEqual(fetch.mock.calls[0].arguments, [`${origin}/api/status`, { redirect: 'manual' }]);
  assert.equal(result.status, 200);
  assert.equal(result.headers.get('Cache-Control'), 'no-store');
  assert.equal(result.headers.has('Set-Cookie'), false);
  assert.deepEqual(await result.json(), status);
  assert.deepEqual(log.mock.calls[0].arguments, [{ message: `Hybrid edge probe reached Azure ${status.requestId}`, ...status }]);
});

test('rejects other routes, methods and non-ACA origins without calling upstream', async t => {
  const fetch = t.mock.method(globalThis, 'fetch', assert.fail);
  assert.equal((await probe('/')).status, 404);
  assert.equal((await probe('/api/status?next=private')).status, 404);
  assert.equal((await probe('/api/status', 'POST')).status, 405);
  for (const value of ['', 'http://localhost', origin.replace('https:', 'http:'), `${origin}/other`,
    `${origin}.example`, `${origin}?private`, `${origin}:1234`, 'https://user:private@api.example.azurecontainerapps.io']) {
    assert.equal((await probe(undefined, 'GET', value)).status, 503);
  }
  assert.equal(fetch.mock.callCount(), 0);
});

test('rejects redirects, upstream errors and unexpected responses without leaking details', async t => {
  const warnings = t.mock.method(console, 'warn', () => {});
  const responses = [
    Response.redirect('https://example.org/private'),
    new Response('private', { status: 500 }),
    new Response('private'),
    Response.json({ ...status, service: 'other' }),
    Response.json({ ...status, requestId: 'private' })
  ];
  t.mock.method(globalThis, 'fetch', async () => {
    if (!responses.length) throw new Error('private');
    return responses.shift();
  });
  const count = responses.length + 1;
  for (let i = 0; i < count; i++) {
    const result = await probe();
    assert.equal(result.status, 502);
    assert.equal(await result.text(), '');
    assert.deepEqual(warnings.mock.calls[i].arguments, [{ message: 'Hybrid edge probe failed' }]);
  }
});

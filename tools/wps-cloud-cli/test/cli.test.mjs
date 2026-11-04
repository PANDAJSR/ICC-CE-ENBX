import assert from 'node:assert/strict';
import { test } from 'node:test';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import http from 'node:http';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { fileURLToPath } from 'node:url';
import { createHash, createPublicKey, verify } from 'node:crypto';
import { CookieJar } from 'tough-cookie';
import { createIdentity, createPkce, signPop, tokenBody } from '../lib/auth.mjs';
import { addBrowserCookies, loadSession, saveSession, redact, pointerValue } from '../lib/state.mjs';
import { buildRoute, makeUrl } from '../lib/routes.mjs';
import { Client, download, readJson } from '../lib/http.mjs';
import { apiObservation } from '../lib/login.mjs';

const exec = promisify(execFile);
const cli = fileURLToPath(new URL('../cli.mjs', import.meta.url));
const fixture = Buffer.concat([Buffer.from('504b0304', 'hex'), Buffer.alloc(10000, 0x51)]);

async function temporary(t) {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'wps-cli-test-'));
  t.after(() => fs.rm(directory, { recursive: true, force: true }));
  return directory;
}

async function server(t, handler) {
  const instance = http.createServer(handler);
  await new Promise(resolve => instance.listen(0, '127.0.0.1', resolve));
  t.after(() => new Promise(resolve => { instance.closeAllConnections(); instance.close(resolve); }));
  return `http://127.0.0.1:${instance.address().port}`;
}

function clientFor(base) {
  const jar = new CookieJar();
  jar.setCookieSync('wps_sid=test-session; Path=/', base);
  jar.setCookieSync('csrf=test-csrf; Path=/', base);
  return new Client({ jar, session: createIdentity(), headers: { Authorization: 'Bearer example' }, timeout: 3000 });
}

test('PKCE is S256 and independent per attempt', () => {
  const first = createPkce();
  assert.match(first.verifier, /^[A-Za-z0-9_-]{43}$/);
  assert.equal(first.challenge, createHash('sha256').update(first.verifier).digest('base64url'));
  assert.notEqual(first.verifier, createPkce().verifier);
});

test('authorization code uses verifiable ES256 raw r||s and public JWK', () => {
  const session = createIdentity();
  const body = tokenBody(session, 'example-authorization-code');
  const publicJwk = JSON.parse(Buffer.from(body.public_key, 'base64url'));
  const publicKey = createPublicKey({ key: publicJwk, format: 'jwk' });
  const signature = Buffer.from(body.code_sign, 'base64url');
  assert.equal(publicJwk.crv, 'P-256');
  assert.equal(signature.length, 64);
  assert.equal(body.code_verifier, session.pkce.verifier);
  assert.ok(verify('sha256', Buffer.from(body.code), { key: publicKey, dsaEncoding: 'ieee-p1363' }, signature));
  assert.ok(!verify('sha256', Buffer.from('wrong-code'), { key: publicKey, dsaEncoding: 'ieee-p1363' }, signature));
});

test('PoP signs uppercase method, supplied URI, challenge and epoch seconds', () => {
  const { privateKeyPem } = createIdentity();
  const token = signPop(privateKeyPem, { method: 'get', uri: '/v7/drives?a=1', cv: 'challenge', now: 1234 });
  const [header, payload, signature] = token.split('.');
  assert.deepEqual(JSON.parse(Buffer.from(header, 'base64url')), { alg: 'ES256', typ: 'JWT' });
  assert.deepEqual(JSON.parse(Buffer.from(payload, 'base64url')), { htm: 'GET', htu: '/v7/drives?a=1', cv: 'challenge', iat: 1234 });
  assert.ok(verify('sha256', Buffer.from(`${header}.${payload}`), {
    key: createPublicKey(privateKeyPem), dsaEncoding: 'ieee-p1363',
  }, Buffer.from(signature, 'base64url')));
});

test('routes encode IDs, preserve base prefixes and require unknown v7 fields explicitly', () => {
  const route = buildRoute('files', { api: 'v7', drive: 'a/b', parent: 'root', query: ['order_by=mtime'] });
  assert.equal(makeUrl('https://example.com/gateway/', route.pathname, route.query).href,
    'https://example.com/gateway/v7/drives/a%2Fb/files/root/children?page_size=100&order_by=mtime');
  assert.throws(() => buildRoute('drives', {}), /allotee-type/);
  assert.throws(() => buildRoute('files', { api: 'v7', drive: 'x' }), /parent/);
  assert.throws(() => buildRoute('request', { path: '//external.example/file' }), /path/);
  assert.equal(buildRoute('download', { group: '1', file: '2' }).pathname, '/api/v5/groups/1/files/2/download');
});

test('browser Cookie import respects host/domain, path, expiry and HttpOnly', () => {
  const jar = new CookieJar();
  addBrowserCookies(jar, [
    { name: 'wps_sid', value: 'domain-session', domain: '.wps.cn', path: '/', secure: true, httpOnly: true, expires: -1 },
    { name: 'rtk', value: 'refresh', domain: 'account.wps.cn', path: '/passport', secure: true, httpOnly: true },
    { name: 'expired', value: 'gone', domain: '.wps.cn', path: '/', expires: 1 },
    { name: 'kso_sid', value: 'kdocs-session', domain: '.kdocs.cn', path: '/', secure: true, httpOnly: true },
  ]);
  assert.equal(jar.getCookieStringSync('https://drive.wps.cn/'), 'wps_sid=domain-session');
  assert.match(jar.getCookieStringSync('https://account.wps.cn/passport/a'), /rtk=refresh/);
  assert.ok(!jar.getCookieStringSync('https://other.example/'));
  assert.ok(!jar.getCookieStringSync('http://drive.wps.cn/'));
  assert.equal(jar.getCookieStringSync('https://www.kdocs.cn/'), 'kso_sid=kdocs-session');
  assert.equal(jar.getCookieStringSync('https://account.wps.cn/'), 'wps_sid=domain-session');
});

test('login observes redirected kdocs web APIs beyond native routes without query values', () => {
  const response = (url, resourceType = 'fetch') => ({
    url: () => url, status: () => 200,
    request: () => ({ method: () => 'GET', resourceType: () => resourceType }),
  });
  // Synthetic paths verify coverage; these are not claimed as observed WPS endpoints.
  assert.deepEqual(apiObservation(response('https://www.kdocs.cn/web/list?token=secret')), {
    origin: 'https://www.kdocs.cn', path: '/web/list', method: 'GET', status: 200, resourceType: 'fetch',
  });
  assert.ok(apiObservation(response('https://www.kdocs.cn/api/v9/example', 'other')));
  assert.ok(apiObservation(response('https://drive.wps.cn/v7/drives', 'other')));
  assert.equal(apiObservation(response('https://www.kdocs.cn/asset.js', 'script')), undefined);
  assert.equal(apiObservation(response('https://www.kdocs.cn/', 'document')), undefined);
  assert.equal(apiObservation(response('https://kdocs.cn.example.com/web/list')), undefined);
  assert.equal(apiObservation(response('https://example.com/web/list')), undefined);
});

test('redaction hides camel-case sessions, refresh tokens and signed query strings', () => {
  const value = redact({ wpsSid: 'secret', refresh_token: 'secret', nested: { kso_sid: 'secret' },
    url: 'https://cdn.example/file?signature=secret&token=secret', status: 200 });
  assert.ok(!JSON.stringify(value).includes('secret'));
  assert.equal(value.status, 200);
  assert.equal(pointerValue({ 'a/b': { '~': 1 } }, '/a~1b/~0'), 1);
});

test('API requests persist Set-Cookie and send CSRF without following login redirects', async t => {
  const base = await server(t, (request, response) => {
    assert.match(request.headers.cookie, /wps_sid=test-session/);
    assert.equal(request.headers['x-csrftoken'], 'test-csrf');
    response.writeHead(302, { Location: 'https://account.wps.cn/login', 'Set-Cookie': 'wps_sid=renewed; Path=/' });
    response.end();
  });
  const client = clientFor(base);
  const response = await client.request(base);
  assert.equal(response.status, 302);
  assert.match(client.jar.getCookieStringSync(base), /wps_sid=renewed/);
  await response.body.cancel();
});

test('JSON download pointer streams bytes and checks digest without forwarding credentials to CDN', async t => {
  const directory = await temporary(t);
  const cdn = await server(t, (request, response) => {
    assert.equal(request.headers.cookie, undefined);
    assert.equal(request.headers.authorization, undefined);
    assert.equal(request.headers['x-csrftoken'], undefined);
    assert.equal(request.headers['x-pop-token'], undefined);
    response.writeHead(200, { 'Content-Type': 'application/octet-stream' });
    response.write(fixture.subarray(0, 100));
    response.end(fixture.subarray(100));
  });
  const base = await server(t, (request, response) => {
    assert.match(request.headers.cookie, /wps_sid=test-session/);
    response.writeHead(200, { 'Content-Type': 'application/json' });
    response.end(JSON.stringify({ data: { link: `${cdn}/object?signature=secret` } }));
  });
  const sha256 = createHash('sha256').update(fixture).digest('hex');
  const output = path.join(directory, 'example.pptx');
  const result = await download(clientFor(base), base, { output, urlPointer: '/data/link', expectedSha256: sha256, expectedSize: fixture.length });
  assert.equal(result.sha256, sha256);
  assert.equal(result.bytes, fixture.length);
  assert.deepEqual(await fs.readFile(output), fixture);
});

test('redirect download strips credentials across origins', async t => {
  const directory = await temporary(t);
  const cdn = await server(t, (request, response) => {
    assert.equal(request.headers.cookie, undefined);
    assert.equal(request.headers.authorization, undefined);
    response.writeHead(200, { 'Content-Type': 'application/octet-stream' });
    response.end(fixture);
  });
  const base = await server(t, (request, response) => {
    response.writeHead(302, { Location: `${cdn}/file` });
    response.end();
  });
  const result = await download(clientFor(base), base, { output: path.join(directory, 'file.docx') });
  assert.equal(result.container, 'zip');
});

test('download rejects guessed JSON fields and retains no output on bad hash or existing destination', async t => {
  const directory = await temporary(t);
  const base = await server(t, (request, response) => {
    response.writeHead(200, { 'Content-Type': request.url === '/json' ? 'application/json' : 'application/octet-stream' });
    response.end(request.url === '/json' ? JSON.stringify({ data: { url: '/file' } }) : fixture);
  });
  const client = clientFor(base);
  const output = path.join(directory, 'file.xlsx');
  await assert.rejects(download(client, `${base}/json`, { output }), /url-pointer/);
  await assert.rejects(download(client, base, { output, expectedSha256: '0'.repeat(64) }), /SHA-256/);
  assert.deepEqual(await fs.readdir(directory), []);
  await fs.writeFile(output, 'existing user data');
  await assert.rejects(download(client, base, { output }), { code: 'EEXIST' });
  assert.equal(await fs.readFile(output, 'utf8'), 'existing user data');
  assert.deepEqual(await fs.readdir(directory), ['file.xlsx']);
});

test('download rejects HTML, mismatched Office headers and excessive bytes', async t => {
  const directory = await temporary(t);
  const base = await server(t, (request, response) => {
    response.writeHead(200, { 'Content-Type': request.url === '/html' ? 'text/html' : 'application/octet-stream' });
    response.end(request.url === '/html' ? '<html>login</html>' : fixture);
  });
  const client = clientFor(base);
  await assert.rejects(download(client, `${base}/html`, { output: path.join(directory, 'html.docx') }), /text\/html/);
  await assert.rejects(download(client, base, { output: path.join(directory, 'zip.doc') }), /OLE/);
  await assert.rejects(download(client, base, { output: path.join(directory, 'large.pptx'), maxBytes: 100 }), /max-bytes/);
  assert.deepEqual(await fs.readdir(directory), []);
});

test('HTTP errors stay inspectable JSON; login HTML fails clearly', async t => {
  const base = await server(t, (request, response) => {
    response.writeHead(401, { 'Content-Type': request.url === '/html' ? 'text/html' : 'application/json' });
    response.end(request.url === '/html' ? '<html>login</html>' : JSON.stringify({ result: 'unauthorized' }));
  });
  const client = clientFor(base);
  assert.deepEqual(await readJson(await client.request(base)), { status: 401, ok: false, data: { result: 'unauthorized' } });
  await assert.rejects(readJson(await client.request(`${base}/html`)), /未返回 JSON/);
});

test('CLI init/status/dry-run and mocked list/token exchange persist a usable independent session', async t => {
  const directory = await temporary(t);
  const filename = path.join(directory, 'session.json');
  await exec(process.execPath, [cli, 'init', '--session', filename]);
  const original = (await loadSession(filename)).session;
  await exec(process.execPath, [cli, 'init', '--session', filename]);
  assert.equal((await loadSession(filename)).session.privateKeyPem, original.privateKeyPem);
  const dry = await exec(process.execPath, [cli, 'files', '--group', '123', '--base', 'https://example.com', '--dry-run']);
  assert.match(dry.stdout, /api\/v5\/groups\/123\/files\/quick/);
  const base = await server(t, async (request, response) => {
    response.setHeader('Content-Type', 'application/json');
    if (request.method === 'POST') {
      let text = '';
      for await (const chunk of request) text += chunk;
      const body = JSON.parse(text);
      const pub = createPublicKey({ key: JSON.parse(Buffer.from(body.public_key, 'base64url')), format: 'jwk' });
      assert.ok(verify('sha256', Buffer.from(body.code), { key: pub, dsaEncoding: 'ieee-p1363' }, Buffer.from(body.code_sign, 'base64url')));
      assert.equal(request.headers['client-type'], 'wps-pc');
      response.setHeader('Set-Cookie', 'wps_sid=fresh-cookie; Path=/');
      response.end(JSON.stringify({ result: 'ok', data: { challengeValue: 'new-cv', ksoSid: 'not-for-stdout' } }));
    } else response.end(JSON.stringify({ result: 'ok', groups: [{ id: '123' }] }));
  });
  const list = await exec(process.execPath, [cli, 'groups', '--session', filename, '--base', base]);
  assert.equal(JSON.parse(list.stdout).data.groups[0].id, '123');
  const loaded = await loadSession(filename);
  loaded.session.authorizationCode = 'test-code';
  await saveSession(filename, loaded.session, loaded.jar);
  const exchange = await exec(process.execPath, [cli, 'exchange', '--session', filename, '--account-base', base, '--cv-pointer', '/data/challengeValue']);
  assert.ok(!exchange.stdout.includes('not-for-stdout'));
  const final = await loadSession(filename);
  assert.equal(final.session.cv, 'new-cv');
  assert.match(final.jar.getCookieStringSync(base), /wps_sid=fresh-cookie/);
  assert.equal(final.session.authorizationCode, undefined);
  const status = await exec(process.execPath, [cli, 'status', '--session', filename]);
  const summary = JSON.parse(status.stdout);
  assert.ok(Array.isArray(summary.cookies));
  assert.equal(summary.cookies[0].name, 'wps_sid');
  assert.ok(!status.stdout.includes('fresh-cookie'));
  assert.ok(!status.stdout.includes('PRIVATE KEY'));
});

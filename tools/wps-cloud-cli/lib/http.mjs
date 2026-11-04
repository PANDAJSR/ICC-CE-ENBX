import { createHash, randomUUID } from 'node:crypto';
import fs from 'node:fs/promises';
import path from 'node:path';
import { Readable, Transform } from 'node:stream';
import { pipeline } from 'node:stream/promises';
import { signPop } from './auth.mjs';
import { pointerValue, safeUrl } from './state.mjs';

export function validateUrl(value) {
  const url = new URL(value);
  const local = ['127.0.0.1', '[::1]', 'localhost'].includes(url.hostname);
  if (url.protocol !== 'https:' && !(url.protocol === 'http:' && local)) throw new Error('请求需要 HTTPS（本机测试可使用 HTTP）');
  if (url.username || url.password) throw new Error('URL 不能包含用户名或密码');
  return url;
}

export class Client {
  constructor({ jar, session, timeout = 30000, pop, cv, headers = {}, trace = () => {} }) {
    this.jar = jar;
    this.session = session;
    this.timeout = timeout;
    this.pop = pop;
    this.cv = cv;
    this.extraHeaders = headers;
    this.trace = trace;
  }

  async request(input, { method = 'GET', body, authenticated = true } = {}) {
    const url = validateUrl(input);
    const headers = new Headers({ Accept: 'application/json' });
    if (authenticated) {
      for (const [name, value] of Object.entries(this.extraHeaders)) headers.set(name, value);
      const cookie = this.jar.getCookieStringSync(url.href);
      if (cookie) headers.set('Cookie', cookie);
      const csrf = this.jar.getCookiesSync(url.href).find(item => item.key === 'csrf');
      if (csrf && !headers.has('X-CSRFToken')) headers.set('X-CSRFToken', csrf.value);
      if (this.pop) {
        const uri = this.pop === 'path' ? `${url.pathname}${url.search}` : url.href;
        headers.set('X-Pop-Token', signPop(this.session.privateKeyPem, { method, uri, cv: this.cv }));
      }
    }
    if (body !== undefined) headers.set('Content-Type', 'application/json');
    this.trace({ method, url: safeUrl(url.href), authenticated });
    let response;
    try {
      response = await fetch(url, {
        method, headers, body: body === undefined ? undefined : JSON.stringify(body),
        redirect: 'manual', signal: AbortSignal.timeout(this.timeout),
      });
    } catch (error) {
      throw new Error(`网络请求失败: ${error.name} (${url.origin}${url.pathname})`);
    }
    if (authenticated) {
      for (const cookie of response.headers.getSetCookie()) this.jar.setCookieSync(cookie, url.href, { ignoreError: true });
    }
    this.trace({ status: response.status, url: safeUrl(url.href), contentType: response.headers.get('content-type') });
    return response;
  }
}

export function isJson(response) {
  return /(?:application|text)\/(?:[\w.-]+\+)?json\b/i.test(response.headers.get('content-type') ?? '');
}

export async function readJson(response) {
  // Bound diagnostic bodies, including endpoints that unexpectedly return HTML.
  const chunks = [];
  let bytes = 0;
  for await (const chunk of response.body ?? []) {
    bytes += chunk.length;
    if (bytes > 8 * 1024 * 1024) throw new Error('JSON/错误响应超过 8 MiB，请缩小分页');
    chunks.push(chunk);
  }
  let data;
  try { data = JSON.parse(Buffer.concat(chunks).toString('utf8')); }
  catch { throw new Error(`HTTP ${response.status} 未返回 JSON（可能是登录页、重定向或加密响应），请检查基址和会话`); }
  return { status: response.status, ok: response.ok, data };
}

export async function download(client, initialUrl, {
  output, urlPointer, expectedSha256, expectedSize, maxBytes = 2 * 1024 ** 3,
  authenticated = true, metadataOnly = false,
}) {
  let url = validateUrl(initialUrl);
  const credentialOrigin = url.origin;
  let mayAuthenticate = authenticated;
  for (let step = 0; step < 8; step++) {
    const response = await client.request(url, { authenticated: mayAuthenticate && url.origin === credentialOrigin });
    if ([301, 302, 303, 307, 308].includes(response.status)) {
      const location = response.headers.get('location');
      await response.body?.cancel();
      if (!location) throw new Error('重定向缺少 Location');
      url = validateUrl(new URL(location, url));
      // Once the request leaves the API origin, never reattach API credentials.
      mayAuthenticate &&= url.origin === credentialOrigin;
      continue;
    }
    if (isJson(response) || !response.ok) {
      const result = await readJson(response);
      if (metadataOnly) return result;
      if (!response.ok) throw new Error(`下载接口返回 HTTP ${response.status}；先用 download-info 检查响应`);
      if (!urlPointer) throw new Error('接口返回 JSON；先运行 download-info，再用 --url-pointer /实际/字段 指定下载 URL');
      const next = pointerValue(result.data, urlPointer);
      if (typeof next !== 'string' || !next) throw new Error('--url-pointer 没有指向下载 URL 字符串');
      url = validateUrl(new URL(next, url));
      mayAuthenticate &&= url.origin === credentialOrigin;
      continue;
    }
    if (metadataOnly) {
      await response.body?.cancel();
      return { status: response.status, contentType: response.headers.get('content-type'), directBytes: true };
    }
    const type = response.headers.get('content-type') ?? '';
    if (/text\/|html|xml/i.test(type)) {
      await response.body?.cancel();
      throw new Error(`下载返回 ${type}，未保存为 Office 文件`);
    }
    if (!response.body) throw new Error('下载响应没有正文');
    return saveDownload(response, { output, expectedSha256, expectedSize, maxBytes });
  }
  throw new Error('下载重定向/元信息链超过 8 次');
}

async function saveDownload(response, { output, expectedSha256, expectedSize, maxBytes }) {
  if (!output) throw new Error('缺少 --out');
  if (expectedSha256 && !/^[a-f\d]{64}$/i.test(expectedSha256)) throw new Error('--sha256 需要 64 位十六进制');
  const target = path.resolve(output);
  await fs.mkdir(path.dirname(target), { recursive: true });
  const temporary = `${target}.${randomUUID()}.part`;
  let handle;
  let bytes = 0;
  let signature = Buffer.alloc(0);
  const hash = createHash('sha256');
  try {
    handle = await fs.open(temporary, 'wx', 0o600);
    const inspect = new Transform({
      transform(chunk, encoding, callback) {
        bytes += chunk.length;
        if (bytes > maxBytes) return callback(new Error('下载超过 --max-bytes'));
        hash.update(chunk);
        if (signature.length < 8) signature = Buffer.concat([signature, chunk.subarray(0, 8 - signature.length)]);
        callback(null, chunk);
      },
    });
    await pipeline(Readable.fromWeb(response.body), inspect, handle.createWriteStream());
    handle = undefined; // The stream closes the descriptor.
    if (bytes === 0) throw new Error('下载为空');
    if (expectedSize !== undefined && bytes !== expectedSize) throw new Error(`文件大小不匹配: ${bytes} != ${expectedSize}`);
    const sha256 = hash.digest('hex');
    if (expectedSha256 && sha256 !== expectedSha256.toLowerCase()) throw new Error('SHA-256 不匹配');
    const kind = signature.subarray(0, 4).equals(Buffer.from('504b0304', 'hex')) ? 'zip' :
      signature.equals(Buffer.from('d0cf11e0a1b11ae1', 'hex')) ? 'ole' : 'other';
    const extension = path.extname(target).toLowerCase();
    if (['.docx', '.xlsx', '.pptx'].includes(extension) && kind !== 'zip') throw new Error('文件头不是 Office Open XML/ZIP，未保留下载');
    if (['.doc', '.xls', '.ppt'].includes(extension) && kind !== 'ole') throw new Error('文件头不是 OLE Office，未保留下载');
    // Hard-link publication is atomic and fails if the destination exists.
    await fs.link(temporary, target);
    return { output: target, bytes, sha256, container: kind, validation: '文件头；未验证 Office ZIP 内部结构' };
  } finally {
    await handle?.close();
    await fs.rm(temporary, { force: true });
  }
}

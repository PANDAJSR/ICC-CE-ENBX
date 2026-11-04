import fs from 'node:fs/promises';
import path from 'node:path';
import { randomUUID } from 'node:crypto';
import { CookieJar } from 'tough-cookie';
import { createIdentity } from './auth.mjs';

export async function loadSession(filename, { create = false } = {}) {
  try {
    const session = JSON.parse(await fs.readFile(filename, 'utf8'));
    if (session.version !== 1 || !session.privateKeyPem || !session.cookies) throw new Error('会话文件格式不支持');
    return { session, jar: CookieJar.deserializeSync(session.cookies) };
  } catch (error) {
    if (error.code !== 'ENOENT' || !create) throw error;
    const jar = new CookieJar();
    return { session: { version: 1, ...createIdentity(), cookies: jar.serializeSync(), observedApis: [] }, jar };
  }
}

export async function saveSession(filename, session, jar) {
  session.cookies = jar.serializeSync();
  const directory = path.dirname(filename);
  await fs.mkdir(directory, { recursive: true, mode: 0o700 });
  const temporary = path.join(directory, `.session-${randomUUID()}.tmp`);
  try {
    await fs.writeFile(temporary, `${JSON.stringify(session, null, 2)}\n`, { mode: 0o600, flag: 'wx' });
    await fs.rename(temporary, filename);
  } finally {
    await fs.rm(temporary, { force: true });
  }
}

export async function importCookies(jar, filename, scope) {
  const text = (await fs.readFile(filename, 'utf8')).trim();
  if (!text.startsWith('[')) {
    const url = new URL(scope);
    for (const pair of text.replace(/^Cookie:\s*/i, '').split(';')) {
      if (!pair.trim()) continue;
      if (!pair.includes('=')) throw new Error('Cookie 文件应为 Cookie 请求头文本，或浏览器 Cookie JSON 数组');
      jar.setCookieSync(`${pair.trim()}; Path=/;${url.protocol === 'https:' ? ' Secure;' : ''}`, url.href);
    }
    return;
  }
  addBrowserCookies(jar, JSON.parse(text), scope);
}

export function addBrowserCookies(jar, cookies, scope = 'https://account.wps.cn') {
  if (!Array.isArray(cookies)) throw new Error('Cookie JSON 必须是数组');
  for (const item of cookies) {
    if (!item.name || typeof item.value !== 'string') throw new Error('Cookie 缺少 name/value');
    const domain = (item.domain ?? new URL(scope).hostname).replace(/^\./, '');
    const url = `${item.secure === false ? 'http' : 'https'}://${domain}${item.path || '/'}`;
    const attributes = [`${item.name}=${item.value}`, `Path=${item.path || '/'}`];
    // Playwright uses a leading dot to distinguish domain cookies from host cookies.
    if (item.hostOnly === false || item.domain?.startsWith('.')) attributes.push(`Domain=${domain}`);
    if (item.secure !== false) attributes.push('Secure');
    if (item.httpOnly) attributes.push('HttpOnly');
    if (item.expires > 0) attributes.push(`Expires=${new Date(item.expires * 1000).toUTCString()}`);
    jar.setCookieSync(attributes.join('; '), url);
  }
}

const secretName = /cookie|token|authorization|password|passwd|secret|private.?key|verifier|challenge|^cv$|^code$|code_sign|sid$|^itk$|^rtk|^_ku$/i;

export function safeUrl(value) {
  try {
    const url = new URL(value);
    url.username = '';
    url.password = '';
    for (const key of url.searchParams.keys()) url.searchParams.set(key, '[redacted]');
    url.hash = '';
    return url.href;
  } catch { return '[invalid URL]'; }
}

export function redact(value) {
  if (Array.isArray(value)) return value.map(redact);
  if (value && typeof value === 'object') {
    return Object.fromEntries(Object.entries(value).map(([key, item]) => [key, secretName.test(key) ? '[redacted]' : redact(item)]));
  }
  if (typeof value === 'string' && /^https?:\/\//i.test(value)) return safeUrl(value);
  return value;
}

export function pointerValue(value, pointer) {
  if (pointer === '') return value;
  if (!pointer?.startsWith('/')) throw new Error('字段位置使用 JSON Pointer，例如 /data/url');
  return pointer.slice(1).split('/').reduce((current, key) => {
    const decoded = key.replace(/~1/g, '/').replace(/~0/g, '~');
    return current && Object.hasOwn(current, decoded) ? current[decoded] : undefined;
  }, value);
}

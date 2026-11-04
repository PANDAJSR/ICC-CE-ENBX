import path from 'node:path';
import fs from 'node:fs/promises';
import { createInterface } from 'node:readline/promises';
import { chromium } from 'playwright-core';
import { addBrowserCookies, saveSession } from './state.mjs';

function wpsHost(host) {
  return ['wps.cn', 'kdocs.cn', 'wps.com'].some(domain => host === domain || host.endsWith(`.${domain}`));
}

export function apiObservation(response) {
  const url = new URL(response.url());
  if (url.protocol !== 'https:' || !wpsHost(url.hostname)) return;
  const request = response.request();
  const resourceType = request.resourceType();
  if (!['xhr', 'fetch'].includes(resourceType) && !/^\/(api\/|v\d+\/drives(?:\/|$))/.test(url.pathname)) return;
  return { origin: url.origin, path: url.pathname, method: request.method(), status: response.status(), resourceType };
}

export async function login({ filename, session, jar, options }) {
  if (!process.stdin.isTTY) throw new Error('login 需要交互终端；也可用 import-cookies 导入自己导出的会话');
  const loginUrl = new URL(options['login-url'] ?? 'https://www.kdocs.cn/');
  if (loginUrl.protocol !== 'https:' || !wpsHost(loginUrl.hostname)) throw new Error('--login-url 需要是 WPS/金山文档 HTTPS 页面');
  const profile = path.join(path.dirname(filename), 'browser');
  await fs.mkdir(profile, { recursive: true });
  let context;
  try {
    context = await chromium.launchPersistentContext(profile, {
      channel: options.browser ?? 'msedge', headless: false, viewport: null,
    });
  } catch {
    throw new Error('无法启动独立浏览器。请安装 Edge，或使用 --browser chrome；关闭使用此工具配置目录的旧窗口后重试');
  }
  const observed = new Map();
  context.on('response', response => {
    const entry = apiObservation(response);
    if (!entry) return;
    observed.set(`${entry.method} ${entry.origin}${entry.path}`, entry);
  });
  const terminal = createInterface({ input: process.stdin, output: process.stderr });
  try {
    const page = context.pages()[0] ?? await context.newPage();
    await page.goto(loginUrl.href, { waitUntil: 'domcontentloaded', timeout: 60000 });
    console.error('请在金山文档页面扫码/登录，进入自己的文档列表并打开一个目录，以记录列表请求。');
    console.error('跳转到 https://www.kdocs.cn/ 后可继续操作；保持浏览器打开，完成后回到此终端按 Enter 保存。');
    const controller = new AbortController();
    const closed = () => controller.abort();
    context.once('close', closed);
    try {
      await terminal.question('', { signal: controller.signal });
    } catch {
      throw new Error('浏览器已关闭，会话尚未导入；保持浏览器打开并在终端按 Enter');
    } finally {
      context.off('close', closed);
    }
    const cookies = (await context.cookies()).filter(cookie => wpsHost(cookie.domain.replace(/^\./, '')));
    if (!cookies.some(cookie => /^(wps_sid|wps_sids|kso_sid)$/.test(cookie.name))) {
      throw new Error('未发现 wps_sid/wps_sids/kso_sid；请重新 login 并确认已经进入自己的文档目录');
    }
    jar.removeAllCookiesSync();
    addBrowserCookies(jar, cookies);
    delete session.cv;
    delete session.authorizationCode;
    session.observedApis = [...observed.values()];
    session.browserPages = context.pages().map(page => new URL(page.url()))
      .filter(url => url.protocol === 'https:' && wpsHost(url.hostname))
      .map(url => ({ origin: url.origin, path: url.pathname }));
    await saveSession(filename, session, jar);
    return {
      saved: filename,
      cookieNames: [...new Set(cookies.map(cookie => cookie.name))],
      browserPages: session.browserPages,
      observedApis: session.observedApis,
      note: 'Cookie 已按原域导入。observedApis 包含网页请求候选；页面主机不等于原生云 API 基址，请按实际路径验证',
    };
  } finally {
    terminal.close();
    await context.close();
  }
}

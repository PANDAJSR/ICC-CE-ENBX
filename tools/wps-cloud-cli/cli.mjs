#!/usr/bin/env node
import fs from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { createPkce, publicKeyValue, tokenBody } from './lib/auth.mjs';
import { loadSession, saveSession, importCookies, pointerValue, redact } from './lib/state.mjs';
import { buildRoute, makeUrl } from './lib/routes.mjs';
import { Client, download, readJson, validateUrl } from './lib/http.mjs';

const help = `wps-cloud-cli — WPS 云文档协议验证 (Node.js >=22)

用法: node cli.mjs <命令> [选项]

  init                 创建独立会话和 P-256 密钥；不联网
  login                在独立 Edge 窗口登录，终端 Enter 后导入 Cookie
  import-cookies       --from 文件 --scope https://主机（Cookie 头/JSON 数组）
  status               显示 Cookie 名称、保存时页面及观测路由；不显示值，不联网
  pkce                 生成新的 PKCE；输出 challenge，verifier 留在会话中
  grant-code           --mode JSON值 [--persistent] 获取授权码并留在会话中
  exchange             使用保存的授权码（或 --code-file 文件）兑换 token
  refresh              用当前 Cookie 发起 refresh_token 请求
  groups               --base URL 列出 v3 空间
  drives               --base URL --allotee-type 值 列出 v7 空间
  files                --base URL [--api v3|v5|v7] --group ID 或 --drive ID
                       [--parent ID] [--limit N] [--page-token TOKEN]
  download-info        --base URL --group/--drive ID --file ID [--api v5|v7]
  download             同上，加 --out 文件 [--url-pointer /data/url]
                       或 --url-file 文件 --out 文件 下载已知链接（不带会话）
  request              --base URL --path /路径 发送诊断 GET 请求

公共选项:
  --session 文件       默认工具目录 .state/session.json
  --base URL           云 API 基址；也可用 WPS_CLOUD_BASE（无猜测默认值）
  --account-base URL   默认 https://account.wps.cn
  --query name=value   可重复，传入/覆盖查询参数（分页手动执行）
  --headers-file JSON  额外 API 请求头文件，仅发给指定 API 主机
  --pop url|path       启用实验 PoP，显式选择 htu 形式
  --cv-file 文件       PoP challenge value，或使用会话保存的 cv
  --cv-pointer /字段   从账号响应指定字段保存 cv
  --timeout-ms N       每个请求超时，默认 30000
  --sha256 HEX         下载期望 SHA-256；--size N 期望字节数
  --max-bytes N        下载大小上限，默认 2 GiB
  --browser msedge     login 使用 msedge 或 chrome
  --login-url URL      login 默认 https://www.kdocs.cn/
  --raw                输出原始 JSON（可能含凭据及签名下载 URL）
  --verbose            输出隐藏查询值的 HTTP 状态，不输出请求头/正文
  --dry-run            检查云请求 URL；不联网、不输出认证信息
  --help               显示帮助

示例:
  node cli.mjs login
  node cli.mjs status
  node cli.mjs groups --base https://实际观测的云API主机
  node cli.mjs files --base https://实际主机 --group 123 --parent 0
  node cli.mjs download-info --base https://实际主机 --group 123 --file 456

详情见 README.md。协议来源见 ../../docs/wps-cloud-research.md。
`;

const stringOptions = ['session', 'base', 'account-base', 'from', 'scope', 'mode', 'code-file', 'cv-file', 'cv-pointer',
  'headers-file', 'pop', 'timeout-ms', 'api', 'group', 'drive', 'file', 'parent', 'limit', 'offset', 'filter',
  'allotee-type', 'page-token', 'path', 'out', 'url-pointer', 'url-file', 'sha256', 'size', 'max-bytes', 'browser', 'login-url'];
const booleanOptions = ['help', 'raw', 'verbose', 'dry-run', 'persistent'];

function numberOption(options, key, fallback) {
  if (options[key] === undefined) return fallback;
  const value = Number(options[key]);
  if (!Number.isSafeInteger(value) || value <= 0) throw new Error(`--${key} 需要正整数`);
  return value;
}

async function textFile(filename) {
  return filename ? (await fs.readFile(filename, 'utf8')).trim() : undefined;
}

async function main() {
  const { values: options, positionals } = parseArgs({
    allowPositionals: true,
    options: {
      ...Object.fromEntries(stringOptions.map(key => [key, { type: 'string' }])),
      ...Object.fromEntries(booleanOptions.map(key => [key, { type: 'boolean' }])),
      query: { type: 'string', multiple: true },
    },
  });
  const command = positionals[0];
  if (options.help || !command) { console.log(help); return; }
  if (positionals.length !== 1) throw new Error('只接受一个命令，参数需要使用 --选项');
  const known = ['init', 'login', 'import-cookies', 'status', 'pkce', 'grant-code', 'exchange', 'refresh',
    'groups', 'drives', 'files', 'download-info', 'download', 'request'];
  if (!known.includes(command)) throw new Error(`未知命令: ${command}；使用 --help`);
  const cloudCommand = ['groups', 'drives', 'files', 'download-info', 'download', 'request'].includes(command);
  const base = options.base ?? process.env.WPS_CLOUD_BASE;
  let cloudUrl;
  if (cloudCommand && !options['url-file']) {
    if (!base) throw new Error('需要 --base 或 WPS_CLOUD_BASE；主机以实际观测为准，login 后用 status 查看候选');
    const route = buildRoute(command, options);
    cloudUrl = validateUrl(makeUrl(base, route.pathname, route.query));
  }
  if (options['dry-run']) {
    if (!cloudUrl) throw new Error('--dry-run 仅用于有 --base 的云 GET 请求');
    console.log(JSON.stringify({ method: 'GET', url: cloudUrl.href, network: false }, null, 2));
    return;
  }
  const filename = path.resolve(options.session ?? path.join(path.dirname(fileURLToPath(import.meta.url)), '.state/session.json'));
  const { session, jar } = await loadSession(filename, { create: ['init', 'login', 'import-cookies', 'pkce'].includes(command) });
  const print = value => console.log(JSON.stringify(options.raw ? value : redact(value), null, 2));
  if (command === 'init') {
    await saveSession(filename, session, jar);
    print({ session: filename, publicKey: publicKeyValue(session.privateKeyPem), note: 'P-256 密钥已准备；再次 init 不会更换密钥' });
    return;
  }
  if (command === 'status') {
    console.log(JSON.stringify({ session: filename, cookies: jar.serializeSync().cookies.map(cookie => ({
      name: cookie.key, domain: cookie.domain, path: cookie.path, expires: cookie.expires, secure: cookie.secure,
    })), hasCv: Boolean(session.cv), hasAuthorizationCode: Boolean(session.authorizationCode),
      browserPages: session.browserPages ?? [], observedApis: session.observedApis }, null, 2));
    return;
  }
  if (command === 'login') {
    const { login } = await import('./lib/login.mjs');
    console.log(JSON.stringify(await login({ filename, session, jar, options }), null, 2));
    return;
  }
  if (command === 'import-cookies') {
    if (!options.from || !options.scope) throw new Error('需要 --from 和 --scope');
    validateUrl(options.scope);
    await importCookies(jar, options.from, options.scope);
    await saveSession(filename, session, jar);
    console.log(JSON.stringify({ saved: filename, cookieCount: jar.serializeSync().cookies.length }, null, 2));
    return;
  }
  if (command === 'pkce') {
    session.pkce = createPkce();
    delete session.authorizationCode;
    await saveSession(filename, session, jar);
    // The challenge is public and needed by a browser callback experiment.
    console.log(JSON.stringify({ code_challenge: session.pkce.challenge, code_challenge_method: 'S256', verifierSaved: true }, null, 2));
    return;
  }
  if (options.pop && !['url', 'path'].includes(options.pop)) throw new Error('--pop 必须是 url 或 path');
  const headers = options['headers-file'] ? JSON.parse(await fs.readFile(options['headers-file'], 'utf8')) : {};
  if (!headers || Array.isArray(headers) || typeof headers !== 'object' || Object.values(headers).some(value => typeof value !== 'string')) {
    throw new Error('--headers-file 需要字符串键值对象');
  }
  if (Object.keys(headers).some(key => /^(host|content-length|connection|transfer-encoding)$/i.test(key))) throw new Error('不能覆盖 HTTP 传输头');
  const client = new Client({
    jar, session, headers, pop: options.pop, cv: await textFile(options['cv-file']) ?? session.cv,
    timeout: numberOption(options, 'timeout-ms', 30000),
    trace: options.verbose ? item => console.error(JSON.stringify(item)) : undefined,
  });
  let result;
  try {
    if (['grant-code', 'exchange', 'refresh'].includes(command)) {
      let body;
      let endpoint = '/passport/secure/api/grant_token';
      if (command === 'grant-code') {
        if (options.mode === undefined) throw new Error('--mode 为必填项；其值尚未验证，请按实际登录请求提供');
        let mode;
        try { mode = JSON.parse(options.mode); } catch { mode = options.mode; }
        // Keep the verifier paired with this request, even if the network fails.
        session.pkce = createPkce();
        delete session.authorizationCode;
        body = { mode, code_challenge: session.pkce.challenge };
        if (options.persistent) body.persistent = true;
        endpoint = '/passport/secure/api/grant_authorize_code';
      } else if (command === 'exchange') {
        body = tokenBody(session, await textFile(options['code-file']) ?? session.authorizationCode);
      } else body = { grant_type: 'refresh_token' };
      client.extraHeaders = { ...headers, 'Client-Type': 'wps-pc' };
      const response = await client.request(makeUrl(options['account-base'] ?? 'https://account.wps.cn', endpoint), { method: 'POST', body });
      result = await readJson(response);
      if (command === 'grant-code' && result.ok && result.data?.result === 'ok' && typeof result.data?.data?.authorization_code === 'string') {
        session.authorizationCode = result.data.data.authorization_code;
      }
      if (command === 'exchange' && result.ok && result.data?.result === 'ok') delete session.authorizationCode;
      if (options['cv-pointer']) {
        const cv = pointerValue(result.data, options['cv-pointer']);
        if (typeof cv !== 'string' || !cv) throw new Error('--cv-pointer 未指向有效字符串');
        session.cv = cv;
      }
    } else if (command === 'download' || command === 'download-info') {
      const directUrl = await textFile(options['url-file']);
      if (directUrl && command !== 'download') throw new Error('--url-file 仅用于 download');
      if (command === 'download' && !options.out) throw new Error('下载需要 --out');
      result = await download(client, directUrl ?? cloudUrl, {
        output: options.out, urlPointer: options['url-pointer'], metadataOnly: command === 'download-info',
        expectedSha256: options.sha256, expectedSize: numberOption(options, 'size'),
        maxBytes: numberOption(options, 'max-bytes', 2 * 1024 ** 3), authenticated: !directUrl,
      });
    } else result = await readJson(await client.request(cloudUrl));
  } finally {
    await saveSession(filename, session, jar);
  }
  print(result);
  if (result.ok === false || (typeof result.data?.result === 'string' && !['ok', 'success'].includes(result.data.result))) process.exitCode = 2;
}

main().catch(error => {
  // Do not echo server response text, URL queries, request bodies or credentials.
  console.error(`wps-cloud-cli: ${error.code === 'ENOENT' ? '文件不存在；请检查文件路径，首次使用先运行 init 或 login' : error.message}`);
  process.exitCode = 1;
});

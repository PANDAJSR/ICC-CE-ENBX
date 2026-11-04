const part = value => encodeURIComponent(value);

function required(options, name) {
  if (options[name] === undefined || options[name] === '') throw new Error(`缺少 --${name}`);
  return options[name];
}

export function buildRoute(command, options) {
  const query = new URLSearchParams();
  const api = options.api ?? 'v5';
  if (!['v3', 'v5', 'v7'].includes(api)) throw new Error('--api 必须是 v3、v5 或 v7');
  let pathname;
  if (command === 'groups') {
    pathname = '/api/v3/groups';
    query.set('limit', options.limit ?? '100');
    query.set('offset', options.offset ?? '0');
  } else if (command === 'drives') {
    pathname = '/v7/drives';
    query.set('allotee_type', required(options, 'allotee-type'));
    query.set('page_size', options.limit ?? '100');
  } else if (command === 'files') {
    if (api === 'v7') {
      pathname = `/v7/drives/${part(required(options, 'drive'))}/files/${part(required(options, 'parent'))}/children`;
      query.set('page_size', options.limit ?? '100');
    } else {
      pathname = `/api/${api}/groups/${part(required(options, 'group'))}/files${api === 'v5' ? '/quick' : ''}`;
      if (options.parent !== undefined) query.set('parentid', options.parent);
      if (api === 'v5') {
        query.set('include_linkfolder', '1');
        query.set('count', options.limit ?? '100');
      } else {
        query.set('filter', options.filter ?? 'file');
        query.set('offset', options.offset ?? '0');
      }
    }
  } else if (command === 'download' || command === 'download-info') {
    if (api === 'v3') throw new Error('普通下载请使用 --api v5 或 v7');
    if (api === 'v7') {
      pathname = `/v7/drives/${part(required(options, 'drive'))}/files/${part(required(options, 'file'))}/download`;
    } else {
      pathname = `/api/v5/groups/${part(required(options, 'group'))}/files/${part(required(options, 'file'))}/download`;
      query.set('support_checksums', 'md5,sha1,sha256');
    }
  } else if (command === 'request') {
    pathname = required(options, 'path');
    if (!pathname.startsWith('/') || pathname.startsWith('//') || /[?#\\]/.test(pathname)) {
      throw new Error('--path 必须是不带主机、查询或片段的绝对路径；查询使用 --query');
    }
  } else throw new Error(`未知请求命令: ${command}`);
  if (options['page-token'] !== undefined) query.set('page_token', options['page-token']);
  for (const item of options.query ?? []) {
    const index = item.indexOf('=');
    if (index <= 0) throw new Error('--query 格式为 name=value');
    query.set(item.slice(0, index), item.slice(index + 1));
  }
  return { pathname, query };
}

export function makeUrl(base, pathname, query = new URLSearchParams()) {
  const url = new URL(base);
  if (url.username || url.password || url.search || url.hash) throw new Error('基址不能包含凭据、查询参数或片段');
  // Preserve a configured gateway prefix; do not let a path switch origins.
  url.pathname = `${url.pathname.replace(/\/$/, '')}${pathname}`;
  url.search = query.toString();
  return url;
}

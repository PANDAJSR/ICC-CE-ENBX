# wps-cloud-cli

WPS 云文档接入验证工具。支持独立浏览器登录、Cookie 会话、v3/v5/v7 空间与目录请求、下载、PKCE 授权码兑换及 ES256 PoP 实验。协议来源与未知项见 [调查报告](../../docs/wps-cloud-research.md)。

需要 Node.js 22 或更新版本。浏览器登录使用本机 Edge，也可选 Chrome；不下载浏览器、不依赖已安装的 WPS。工具不会读取你日常浏览器或 WPS 的账号目录。

## 安装与登录

在仓库根目录运行：

```powershell
cd tools/wps-cloud-cli
npm ci
node cli.mjs --help
node cli.mjs login
```

`login` 打开工具专用的 Edge 配置目录，默认进入 `https://www.kdocs.cn/`。旧入口 `drive.wps.cn` 跳转到金山文档时，可以继续在跳转后的页面登录。在浏览器中自行扫码/登录，进入自己的文档列表并打开一个目录，再保持浏览器打开，回到终端按 Enter。

工具按原有域和路径导入 WPS/金山文档 Cookie，并记录这些域内的 XHR/fetch 请求及 `/api/`、`/v数字/drives` 路径请求的 **主机、路径、方法、状态码、资源类型**。记录不包含查询参数、响应正文或浏览器请求头。`status` 的 `browserPages` 显示保存时的页面主机与路径，`observedApis` 显示网页 API 候选；其中可能包括配置、账号或统计请求，HTTP 成功不代表它一定是目录接口。

```powershell
# 可改为明确的账号页，或者使用 Chrome
node cli.mjs login --login-url https://account.wps.cn/qinglogin.html
node cli.mjs login --browser chrome
node cli.mjs status
```

登录成功的判据是浏览器出现会话 Cookie；原生云 API 是否接受此会话需继续验证。若页面依赖 WPS 原生桥接而登录失败，工具会保留独立浏览器配置供排查，不会伪造登录成功。

默认会话保存在工具目录 `.state/session.json`，浏览器配置在 `.state/browser`。整个 `.state` 已加入本工具的 `.gitignore`。其中包含 Cookie 和本工具的私钥，应仅留在本机；Windows 文件访问控制继承父目录。可以通过 `--session E:/private/wps/session.json` 指定其他位置，浏览器配置随之保存在同目录下。

也可以导入**自己导出的** Cookie 请求头文本或 Playwright/浏览器 Cookie JSON 数组：

```powershell
node cli.mjs import-cookies --from E:/private/wps-cookies.json --scope https://实际主机
```

文本中的 Cookie 仅绑定 `--scope` 的精确主机。JSON 数组可保留 `domain`、`path`、`secure`、`httpOnly`、Unix 秒级 `expires`；带前导点的 domain 表示跨子域 Cookie。不会把 `kso_sid` 重命名为 `wps_sid`。

## 列空间与目录

**云 API 没有猜测的默认主机。** 先看 `status` 的 `observedApis`，核对目录请求的主机和路径。只有实际路径与下述命令匹配时，才用对应主机测试 `groups/files/drives`；金山文档网页可能使用另一组接口，不能直接把 `www.kdocs.cn` 填为这些原生接口的基址。其他 GET 路径可用 `request --base https://观测主机 --path /实际路径 --query 参数=值` 验证；查询值需另外按实际请求提供。

Cookie 保留真实作用域，`.kdocs.cn` Cookie 不会复制到 `.wps.cn`。因此网页登录完成后，是否能访问某个原生 API 仍需实际请求确认。可以设置环境变量或逐条传 `--base`：

```powershell
$env:WPS_CLOUD_BASE = 'https://实际观测的云API主机'
node cli.mjs groups
node cli.mjs files --group 你的groupid --parent 0

# v3 目录：file/folder 由接口分别过滤
node cli.mjs files --api v3 --group 你的groupid --filter folder

# v7：allotee_type 和根 parent_id 尚未实测，不内置假定值
node cli.mjs drives --allotee-type 实际值
node cli.mjs files --api v7 --drive 你的drive_id --parent 实际根目录ID
```

输出保留服务器 JSON 结构，不预设 `files`、`groups` 或下载字段。分页手动执行：v3/v5 可以 `--query offset=100`，v7 可以 `--page-token ...`；其他参数使用可重复的 `--query key=value`。该选项会覆盖内置默认参数。

```powershell
node cli.mjs files --group 123 --parent 0 --query orderBy=mtime --query order=desc
node cli.mjs request --path /api/v3/groups --query limit=10
node cli.mjs groups --dry-run
```

`--dry-run` 无需已有会话，不联网，只显示请求 URL。实际请求不自动跳转登录页。JSON HTTP 错误仍会输出状态和响应结构，进程退出码为 `2`；网络、参数或下载校验错误为 `1`，正常完成为 `0`。

## 下载验证

先检查真实下载响应：

```powershell
node cli.mjs download-info --group 123 --file 456
```

工具支持 API 直接返回字节、HTTP 重定向，以及 JSON 提供后续 URL 三种情况。JSON 的字段必须按实际响应明确指定，例如确实存在 `data.url` 时：

```powershell
node cli.mjs download --group 123 --file 456 --url-pointer /data/url --out downloads/example.pptx
node cli.mjs download --api v7 --drive 你的drive_id --file 你的file_id --url-pointer /data/url --out downloads/example.docx
```

`/data/url` 是 JSON Pointer 示例，**不是已确认的 WPS 响应字段**。支持 `~1` 表示字段名中的 `/`、`~0` 表示 `~`。不从未知对象中自动寻找 URL，也不会把整个 JSON 当文件保存。

如果需要单独验证已获得的签名 URL，把 URL 存入本地文本文件：

```powershell
node cli.mjs download --url-file E:/private/download-url.txt --out downloads/example.xlsx
```

此方式不附加 API 会话。通过下载 API 转到另一个 origin（包括不同端口）的 CDN 时，也不转发 Cookie、PoP 或额外请求头；如果跨域后返回原始 API 主机，仍不重新附加凭据。

下载流式写入临时文件，成功才发布到目标路径，已有文件不会被覆盖。默认上限 2 GiB，每个 HTTP 请求默认超时 30 秒，大文件可以调整：

```powershell
node cli.mjs download --group 123 --file 456 --url-pointer /data/url --out downloads/example.pptx --timeout-ms 300000 --size 123456 --sha256 已知SHA256
```

成功后输出字节数、SHA-256 和文件容器类型。`.docx/.xlsx/.pptx` 检查 ZIP 文件头，`.doc/.xls/.ppt` 检查 OLE 文件头；尚不验证 ZIP 内部 Office 结构。HTML/XML/文本响应、空文件、超限、校验不符都会失败并清理临时文件。

## PKCE、授权码与 PoP 实验

这组命令用于验证原生账号协议，浏览器 Cookie 登录不要求先执行它们。`init` 创建此工具自己的 P-256 私钥，重复执行不更换现有私钥；`pkce` 创建新的 verifier/challenge，verifier 只保存在会话文件。

```powershell
node cli.mjs init
node cli.mjs pkce
```

已登录的账号会话可以尝试申请授权码。`mode` 含义尚未确认，必须按实际请求提供，值可为字符串或 JSON 数值。此命令生成新的 PKCE，成功后保存 `data.authorization_code`，供下一条兑换命令使用：

```powershell
node cli.mjs grant-code --mode 实际值
node cli.mjs exchange
node cli.mjs refresh
```

如果授权码来自另一个已验证的回调实验，可使用 `exchange --code-file 文件`，但它必须与当前会话保存的 PKCE verifier 配对。

`exchange` 提交 `{grant_type, code, code_verifier, public_key, code_sign}`。`public_key` 是 Base64URL 编码的 P-256 JWK JSON，`code_sign` 是授权码 UTF-8 字节的 SHA-256/ECDSA 签名，格式为 Base64URL(`r || s`)。`refresh` 使用 Cookie 加 `{grant_type:"refresh_token"}`，不会猜测原生 token 响应到 Cookie 的转换。

响应若包含新 Cookie，会按请求 URL 的标准域/路径规则合并到会话。JSON token 字段不会自动改名为 Cookie。需要保存 PoP 的 challenge value 时，按实际响应指定字段：

```powershell
node cli.mjs exchange --cv-pointer /data/实际challenge字段
node cli.mjs groups --pop url
# 或提供本地 challenge 文本；显式实验 htu 是 URL 还是路径
node cli.mjs groups --pop path --cv-file E:/private/cv.txt
```

PoP 包含 `htm`、`htu`、`cv`、`iat`，使用工具自己的 ES256 密钥。密钥与当前 Cookie 所属会话未必绑定，所以不能保证给浏览器 Cookie 增加此头就能通过。尚未实现未知的回环授权契约和 `V7EncryptRequest` 加密协议。

## 诊断与测试

默认递归隐藏 JSON 中常见 Cookie/token/session/challenge/verifier 字段及 URL 查询值。`--raw` 可输出原始 JSON，便于核对服务器返回字段；输出可能包含凭据、用户数据和签名 URL，请保存在自己的私有目录。脱敏规则不是任意服务器内容的完整过滤器。

`--verbose` 只在 stderr 输出方法、去掉查询值的 URL、状态码及内容类型，不输出 Cookie/请求正文。额外 API 请求头可由 `--headers-file` 传入 JSON 字符串对象；不转发到 CDN。不要在公共日志里粘贴会话文件或 `--raw` 输出。

```powershell
npm test
```

测试全部使用本地 HTTP 模拟服务和临时会话，不连接 WPS。覆盖签名独立验签、PKCE、Cookie 作用域、目录路由、授权码兑换、Set-Cookie 持久化、下载跳转的凭据隔离、流式校验及已有文件保护。浏览器扫码登录和 WPS 线上端到端流程需要你用账号进行实际验证。

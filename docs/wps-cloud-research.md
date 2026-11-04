# WPS 账号与云文档接入调查

调查日期：2026-11-03。目标：本机 WPS Office `12.1.0.28488`，安装于 `D:\Program Files\Kingsoft\WPS Office`。

## 2026-11-04 线上验证与插件实现补充

以下是静态调查之后新增的运行结果；下文原调查的“未验证”和“未调用账号 API”描述仅适用于 11 月 3 日的调查阶段。

- 官网“免费使用”实际链接为 `https://www.kdocs.cn/latest?from=docs`。用浏览器打开后会转到金山办公账号登录页；根路径是官网介绍页。
- 使用用户在独立验证浏览器中完成登录并保存的会话，Node CLI 与 C# `WpsApiClient` 均成功访问 `https://drive.kdocs.cn/api/v3/userinfo`、`/api/v3/groups` 及空间根目录，无需额外 PKCE/PoP 头。
- v3 目录分别使用 `filter=folder` 和 `filter=file`；实测 `limit=1` 仍返回多个条目，而 `offset=1` 正确跳过第一条。因此插件按实际返回数推进 offset，读至空页，不以请求的 limit 判断末页。
- v5 下载响应已确认顶层 `url`、`fsize`、`fver`、`checksums.sha1`。C# 已下载内置欢迎 DOCX（15,485 字节），文件大小、SHA-1 和 ZIP 文件头均通过验证。签名 URL 不写入报告，下载请求不附加账号 Cookie。
- 插件实现位于 `src/Wps/`，账号管理入口集成在 `SeewoCloudWindow.Wps.cs`。支持独立 WebView2 登录、DPAPI 账号保存、空间选择、目录树和路径导航、双击下载并调用系统默认关联程序。测试位于 `tests/Wps/`；首次扫码与系统关联程序实际启动仍需在宿主交互验收，尚未声明 v7 与原生 PKCE/PoP 线上流程可用。

## 结论与验证状态

**第三方客户端接入有明确技术依据，值得做最小原型；当前尚未证明“首次登录 → 列出云文件 → 下载 Office 文件”的完整流程可用。**

安装程序中已经恢复出账号授权码/PKCE 请求、P-256 / ES256 签名实现、会话 Cookie 工厂，以及两套云文档目录/下载请求构造。主要缺口是线上登录交接、服务主机注入、账号实际选择的 API 版本、下载响应解析及文件字节传输。

| 问题 | 当前状态 | 证据边界 |
| --- | --- | --- |
| 是否存在登录入口 | 部分回答 | 安装配置明确给出中国区登录页；没有验证独立浏览器完成登录 |
| 是否存在可复现的认证机制 | 部分回答 | 授权码兑换字段、PoP JWT、ES256 和本地密钥生成已恢复；服务端接受条件未知 |
| 是否能列出云文件 | 请求构造已确认 | v3/v5 与 v7 均存在；主机、账号路由及实际响应未验证 |
| 是否能取得下载入口 | 请求构造已确认 | 普通下载、版本下载、导出均有实现；响应到文件字节尚未追通 |
| 是否已实现独立客户端 | 未实现 | 本次只做安装资源静态调查 |

全程没有启动 WPS、登录真实账号、读取用户 Cookie/密钥或云端资料，也没有调用账号/云 API。下文“确认”指安装文件及反编译中的静态观察，不代表线上执行成功。

## 分析环境和目标身份

- Ghidra：`E:\ghidra\ghidra_12.1.4_PUBLIC`。
- Temurin JDK：`E:\Java\jdk-21.0.13+9`，满足 JDK 不安装到 C 盘的要求。
- REA 已通过显式环境配置使用上述工具，成功反编译多个 DLL；无需重启整个 OpenCode。
- `kcloudcoresdk.dll` 的默认自动分析发生 `provider_timeout`，330 秒未完成；改从较小的请求构造 DLL 调查。

以下路径相对于安装目录的 `12.1.0.28488\office6`：

| 组件 | SHA-256 | 用途 |
| --- | --- | --- |
| `kaccountsdk.dll` | `45a157277358780c5595686a47e2c96f4c6082951725937cd15c4e435a59675c` | 授权码、会话、PoP、ECDSA |
| `addons\kcloudsdk\kcloudyunkitapi.dll` | `cfad7e253894bd8ea9a7596528175cc07f57bc9221f1d15977e03cd0e4474719` | 云 API 请求、Cookie、可选加密 |
| `addons\kcloudsdk\kcloudsdkapiclient.dll` | `b7080e245e94105271fcb229ec5b51baa81d73c4a98003407ae4f59016c49b2c` | 前端下载动作的 IPC 代理 |
| `addons\kcloudsdk\kcloudcoresdk.dll` | `1767b16c300ad9cfd7dd6f7401eb04336eccc9501bebffbfb465ad6c96c2f01d` | 核心云 SDK；深度分析未完成 |

## 登录与会话

### 首次登录入口与回调

`cfgs\domain_qing.cfg` 第 45–88 行的中国区配置包含：

```text
account: https://account.wps.cn
login:   https://account.wps.cn/qinglogin.html
drive:   https://drive.wps.cn
cookie root domain: .wps.cn
```

`kaccountsdk.dll` 文件偏移 `0x22CD08`、`0x22CD48` 包含两种页面模板：

```text
%1/passport/checkin?code=%2&cb=%3&uid=%4&codeverifier=%5
%1/passport/checkin?loopbackurl=%2&cb=%3&uid=%4
```

`kqingaccountsdk.dll` 还包含 `/passport/reverseauthorize`、`loopbackUrl`、`randomCode`、`loginCallback` 和 `grantLoopbackUrl`。这些是浏览器授权和回环交接的线索；完整参数校验及回调流程未恢复。此处偏移是 0-based 文件偏移，不是反编译虚拟地址。

二维码流程有相邻端点模板：`%1/api/v3/channel`、`%1/api/authcode/qrcode/img`、`%1/api/v3/channel/wait`，分别位于 `kqingaccountsdk.dll` 文件偏移 `0x2FBD20`、`0x2FBD38`、`0x2FBD58`。相邻日志支持 channel → image → wait → 临时 `ssid` 的推断，但其 qrapi 主机与完整参数未确认。

### 授权码和兑换请求

`kaccountsdk.dll` 的 `FUN_18006d140` 构造：

```text
POST {account}/passport/secure/api/grant_authorize_code
JSON: { mode, code_challenge, persistent? }
```

响应处理 `FUN_1801a8ef0` 检查 `result == "ok"`，读取 `data.authorization_code`。这一步已有账号/会话上下文，不能把它当成无需登录即可获取授权码的接口。

`FUN_18006d360` 构造：

```text
POST {account}/passport/secure/api/grant_token
JSON: {
  grant_type: "authorization_code",
  code,
  code_verifier,
  public_key,
  code_sign
}
```

`code_sign` 的输入是授权码的 UTF-8 字节，输出来自注入的签名接口虚调用 `+0x90`；公钥来自同一接口的首槽。`FUN_18006dc20` 把这两类请求映射为 POST JSON，并添加 `Client-Type: wps-pc`。账号基址通过服务键 `account` 解析。

`KAuthSignHandler` 的接口表 `0x18022dc48` 首槽指向 `FUN_1801ae480`，`+0x90` 槽指向 `FUN_1801b2ab0`，后者调用 `FUN_1801b2ac0`。这条实现链使用下述本地 ECDSA 对象；上层接口注入是否在所有部署中都选择此实现，仍需运行核对。

### PoP 与 ECDSA 的恢复结果

`FUN_1801b2c90` 已恢复 PoP 主体：

```text
header:  { typ: "JWT", alg: crypto.algorithm() }
payload: { htm: upper(method), htu: uri, cv, iat: currentSecsSinceEpoch() }
input:   base64url(header JSON) + "." + base64url(payload JSON)
token:   input + "." + crypto.sign(input)
```

`cv` 可由调用者提供，空值时从账号状态中的 challenge value 取值。此函数本身没有规范化 URI，因此 `htu` 应使用完整 URL 还是某种路径形式，需要继续核对调用方；不能直接当作标准 DPoP 契约。

通过构造器、虚表原始字节和签名函数相互核对，确认 `KECDSACrypto`：

- `FUN_18000d8a0` 返回算法名 `ES256`。
- `FUN_18000e090` 调用 `EC_KEY_new_by_curve_name(0x19f)` 和 `EC_KEY_generate_key`；JWK 转换代码明确写入 `crv: "P-256"`。
- `FUN_18000e5c0` 汇编设置 Qt hash 算法参数为 `4`（SHA-256），再调用 ECDSA 签名。
- `FUN_18000e6d0` 用 `ECDSA_do_sign`，取出大整数 `r`、`s`，各左补零至 32 字节后拼接，再由上层 Base64URL 编码（Qt Base64 选项 `3`）。
- `FUN_18000dbf0` 将公钥转为 `{kty:"EC", crv:"P-256", x, y}`；初始化代码对 JWK JSON 整体再作 Base64URL 编码，存入公开公钥字符串。
- `FUN_18000e2a0` 先尝试载入已有密钥，再尝试本地生成；密钥保存层涉及配置中心和可选本地存储。调查仅分析这些代码，没有读取实际密钥。

这证明安装包包含自行生成签名密钥的实现，降低了复现算法的不确定性。尚未验证服务端是否接受独立客户端生成的公钥、是否要求额外设备状态，以及 `code_sign` 与 PoP 在实际登录中的全部绑定条件。

`FUN_1801ac6b0` 的 WebView 请求拦截受 `SecureLogin` 控制；它检查带有 `kso_sid` 的 Cookie，以及是否已有 `X-Pop-Token`，并对符合条件的 URL 补充签名头。不能据此断言每个云 API 请求都需要 PoP。

### 刷新和 Cookie 交接

网页资源 `addons\ksearchpanel\mui\default\html2\kso-acct-sdk.esm.js` 包含：

```text
POST {account_login_sdk_base_url 或默认 account 主机}/passport/secure/api/grant_token
JSON: { grant_type: "refresh_token" }
withCredentials: true
```

这里的凭据由浏览器 Cookie 携带，请求正文没有显式 refresh token。`checkKsoSid()` 检查 `_ku`、`exp`、`nexp` 的存在状态，并合并并发刷新。资源中的 PKCE/`loginCallback` 桥接分支指向 Android，不能直接推断 Windows 提供相同 JS 桥接。

原生 `FUN_1801ba070`（`KAccountCookieFactory::queryAuthCookies`）按账号状态和请求路径构造认证 Cookie，涉及 `itk`、`rtk`、`rtk_p`、`rtk_s`、`rtk_c`、`kso_sid`、`wps_sid`、`wps_sids`。其中 `rtk` 只在特定账号状态下对 `grant_token` 路径添加；`wps_sid` / `wps_sids` 从原生账号数据的不同字段构造，并设置 Secure 和 HttpOnly。**不能通过重命名 `kso_sid` 得到 `wps_sid`。**

账号状态序列化还包含 `wpsSid`、`ksoSid`、`idToken`、`refreshToken`、`refreshTokenList`、`challengeValue` 等独立字段。token 线上响应到这些字段的完整解析链仍未完成。

## 云目录与下载请求

下面的方法来自请求类型字段与方法常量原始字节核对：类型 `0` 对应 GET。路由均从原生请求构造恢复，**没有实测服务响应**。

| 目的 | 方法与路径 | 已观察参数/备注 |
| --- | --- | --- |
| 旧版空间发现 | `GET /api/v3/groups` | `include`、`ignore`、`multi_included`、`category`、`offset`、`limit` |
| 旧版目录 | `GET /api/v3/groups/{groupid}/files` | `filter=file/folder`、`offset`、`parentid` |
| 快速目录 | `GET /api/v5/groups/{groupid}/files/quick` | `include_linkfolder`、`count`，以及 `parentid`、`minfileid`、`filter`、`order`、`orderBy`、`include_exts` 等 |
| 普通下载 | `GET /api/v5/groups/{groupid}/files/{fileid}/download` | 支持 `support_checksums=md5,sha1,sha256`，可选 `use_backup_store=true` |
| 预览 | `GET /api/v5/groups/{groupid}/files/{fileid}/preview` | 与下载共用部分构造逻辑 |
| v7 空间发现 | `GET /v7/drives` | 必需 `allotee_type`、`page_size`；可选 `allotee_id`、`page_token`、`sources` |
| v7 目录 | `GET /v7/drives/{drive_id}/files/{parent_id}/children` | 必需 `page_size`；可选分页、过滤、排序、权限、链接、扩展属性 |
| v7 下载 | `GET /v7/drives/{drive_id}/files/{file_id}/download` | 可选 `with_hash`、`internal`、`storage_base_domain`、`delegate_user_id` |
| v7 版本下载 | `GET /v7/drives/{drive_id}/files/{file_id}/versions/{version}/download` | 版本号参与路径格式化 |
| v7 导出 | `/v7/drives/{drive_id}/files/{file_id}/export` | 已确认路由；此表不认定其请求方法或导出格式契约 |

历史下载字符串也存在，但部分格式化模板的反编译异常，暂不把它列为可直接实现的请求规范。v3/v5 与 v7 的空间及文件 ID 不能假定相同；字符串显示存在 ID 映射组件，映射规则与版本选择尚未恢复。

### 主机和请求头

v3/v5 从注入对象取域类型 `0`；v7 由 `FUN_18010cba0` 选择域类型 `2/3`；加密配置请求取域类型 `5`。`FUN_18010d230` 只负责向宿主注入的服务对象取地址，不能据安装配置直接指定某个 API 的固定主机。

网页 `constants-COc6EFEh.js` 的候选服务包括 `account.wps.cn`、`account.kdocs.cn`、`drive.wps.cn`、`docs.wps.cn`、`www.kdocs.cn`、`yun-api.wps.cn`、`yunbiz.wps.cn`。实际解析优先 `window.__KD_CONFIG__.addresses` 的 `{host,path,scheme,port}`，然后才回退默认值。

云请求 Cookie 构造含 `wps_sid`、`wps_sids`、`wpsua`；公共头处理含 `Cookie`、`X-Cookie`，以及 `csrf=` 与 `X-CSRFToken`。尚未确定不同 API 路由的最小必要头集合。

### 可选请求加密

`V7EncryptRequest` 与服务配置共同控制加密。配置从某个注入基址请求 `gateway/config`，解析 `encryption` 及 `entry_json_config.encryption_mode`。请求封装使用算法标识 `AES256`，涉及：

```text
Encryption-Algorithm
API-Parameters
Encryption-Parameters
```

目前没有恢复足以独立实现的完整密钥协商、封装和解密协议，也没有证据表明所有账号都启用加密。仅带 Cookie 的最简 HTTP 原型可能足够，也可能因配置失败；需实际请求判定。

### 下载响应的明确限制

已确认下载元信息的请求入口，但尚未确认返回体是直接字节、跳转，还是带后续下载 URL 的 JSON，也未确认临时 URL 所需头、有效期及 Office 文件校验方法。

曾发现 `dst_info` / `dst_ks3_url` 模型，同时包含 `err_code`、`status`、`task_id`。它没有与普通下载入口建立调用关系，**不得把 `dst_ks3_url` 当作已确认的普通下载响应字段**。

## 最小原型建议与剩余工作

建议先做单账号、单个普通 Office 文件的验证，待请求和响应契约确认后再接入插件 UI。这是实现建议，未纳入本次业务源码修改。

1. 用独立 WebView 会话打开官方登录页，确认页面能否正常登录，以及是否需要补充原生桥接。若使用系统浏览器，先恢复并验证回环授权流程。
2. 确认授权码、公钥、`code_sign`、PKCE 的实际交接；新建应用自己的密钥对并验证 token 兑换和刷新。
3. 从实际请求确认云服务主机、Cookie/PoP/CSRF 与加密开关，并选择 v3/v5 或 v7。不要同时猜测多个域名和协议版本。
4. 请求空间和根目录，记录实际分页及文件字段，再进入一个含 `.docx`、`.xlsx` 或 `.pptx` 的目录。
5. 获取下载响应并追踪后续字节请求，校验文件大小、内容类型、可用校验和与 ZIP/Office 结构。

现阶段最大的不确定性在账号交接和线上路由。文件列表与下载路径本身已有充分静态依据。

## 证据与复查索引

本地原始产物位于 `.local/wps-research/`，未添加到版本控制：

- `kcloudyunkitapi-analysis.json`：云请求 DLL 的 REA 关闭快照及 70 条 Evidence。
- `kaccountsdk-analysis.json`：账号 DLL 的 REA 关闭快照及 61 条 Evidence。
- `20261103-evidence.json`：最近一次账号/JS 会话导出；不代表此前各目标的完整合并历史。
- `combined-evidence.json`：由上述文件逐条按 Evidence ID 合并的复查包；保留原始记录，不重新推导 Evidence。
- `combine-evidence.mjs`：生成合并包的本地脚本。REA 切换原生目标后导出范围会变化，因此两个关闭快照作为分别保存的依据。

以下 ID 可在合并包的 `records[].evidence_id` 中精确查找，`normalized_result` 保留完整结果：

| 结论 | 函数/操作 | Evidence ID |
| --- | --- | --- |
| 授权码请求 | `FUN_18006d140` | `ev_4fc330e1c54d1c6826e8b91b79498e19301f67a9e96c19958c04fcd38c71bd61` |
| 授权码响应 | `FUN_1801a8ef0` | `ev_f681f73a74eb86673fc41849bb6bfac823cf0eef4f1e3680a36d75bab602a56f` |
| token 兑换 | `FUN_18006d360` | `ev_945d6c0bda214543fa94c6905ab4a2ffcf462f99d448d06822865c33b01bd519` |
| 账号请求公共构造 | `FUN_18006dc20` | `ev_d3b7496332f24bf02d8978a99cca866f936dfd659a3d33b3113288b5ef3425c6` |
| PoP JWT 主体 | `FUN_1801b2c90` | `ev_53f1e070a7055427aa6b1ad9785363706eb0912fc4a19143fbb3762e14ddf9f1` |
| 签名接口槽映射 | `read_bytes 0x18022dbe8` | `ev_2b3b09d3ca85eb761c2ed29cdf5b88588a5d2f8ca3e475cac2c5e373d97a9af2` |
| 算法名 ES256 | `FUN_18000d8a0` | `ev_70290747befed5bb567af085ed399e7cd87d2b8bfc631841adbfc780cc4fb9f7` |
| 哈希算法及编码参数 | `procedure_assembly 0x18000e5c0` | `ev_f6ccc60d48d143abd852776c68ac05dbc0d414dbaad2b50425d3a0f26d150129` |
| ECDSA 签名格式 | `FUN_18000e6d0` | `ev_8733af8ed561bfc2bd2241723e87d99eaa86e21c9965b42f5f86dccac0bd695a` |
| 本地密钥生成 | `FUN_18000e090` | `ev_e4eaa20be1e70a10c3ea409373d85c8f90a6440a334ba8850dfe2f742af1f374` |
| JWK 公钥格式 | `FUN_18000dbf0` | `ev_3ad4a3d27f0cb1d4a627ac0a99171bc2ae20a504020b72542113fec658fa5cd1` |
| Cookie 工厂 | `FUN_1801ba070` | `ev_62d5d86c69d3902fb93cda24256de286dfceaf53a6e94f713b569aec24bab836` |
| 空间列表 | `FUN_180006c20` | `ev_ded533c068f32869fb6bcdf1bb0cc5882f94768d4ace470b88658f9690ab4317` |
| v3 目录 | `FUN_180006650` | `ev_d6cf768e65f6dc3f24d86cf339e464162113a0b4cbe86ef81d439b555e36c24c` |
| v5 快速目录 | `FUN_180007410` | `ev_012d442f658184d9e0fe7f1b85925871769eaf59b7fb76b0a382b327923a80dc` |
| v5 下载/预览 | `FUN_18000f770` | `ev_6add8c15c84a510f14937275cba6e09d1e850b3ea7a1905f4ae377d2aa4ac2e8` |
| v7 空间 | `FUN_18006eee0` | `ev_0d7943bd233dd062a0db9d0f6289fb9eee7a0e4846302d27440f2a7c7e21c273` |
| v7 目录 | `FUN_180070a90` | `ev_61bce1ca3c501135e04bcd91f4ab3f27d6be035bd11a39d6b5c6c7c8029ef979` |
| v7 下载 | `FUN_18005aba0` | `ev_1110595f79008d39bcf436d301324c6d1aa3a5c47f72da4ee029b45ee5d286f3` |
| v7 导出 | `FUN_18005ce90` | `ev_8d31bc5f9779d79b6e0acc7fe2bb5c84aa2d09974689e0b27f782e7f8b87dcfc` |
| 云请求 Cookie | `FUN_1800ad1e0` | `ev_8c8610eb65fe10935602e5018e0b4caddf25be84c15d41c8c06dfe7a59e22a6d` |
| 加密配置解析 | `FUN_1800bbdb0` | `ev_4b419f4d3d244e2bf6c916305c30c8112c31358fe1af6b70aeb279c0102025e5` |
| 加密封装 | `FUN_1800b9f60` | `ev_2593d5f5d7452c469812915db142bf2d439cf255d23ef0aa8e7e1713a91a87ec` |
| 网页域名配置 | 单文件 JavaScript 分析 | `ev_7f28827b038c2ad039ccbd95b1936ec2aebc20856385ad23df09a6ea2b6ac63e` |

Ghidra 对 Qt 类型、隐式返回参数和部分函数边界有误判，关键签名路径已补充虚表字节及汇编核对。JavaScript 分析只覆盖选定文件，关系覆盖为 partial；静态字符串候选与已经恢复调用关系的接口在上文分别标明。

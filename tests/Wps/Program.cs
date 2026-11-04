using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using ICC.CE.ENBX.Seewo.Services;
using ICC.CE.ENBX.Seewo.UI;
using ICC.CE.ENBX.Wps.Models;
using ICC.CE.ENBX.Wps.Services;
using ICC.CE.ENBX.Wps.UI;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp", "opencode", "wps-plugin-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            if (args.Length == 2 && args[0] == "--live-session")
            {
                Task.Run(() => LiveAsync(args[1], root)).GetAwaiter().GetResult();
                return;
            }
            Task.Run(() => ApiChecksAsync(root)).GetAwaiter().GetResult();
            Task.Run(() => CacheChecks.RunAsync(Path.Combine(root, "cache"))).GetAwaiter().GetResult();
            StoreChecks(root);
            UiChecks(root);
            Console.WriteLine("PASS: WPS Cookie 作用域、分页、认证错误、下载校验与取消、加密账号存储、账号入口、目录树导航与下载打开回调");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }

    private static WpsAccount Account() => new()
    {
        UserId = "42", Name = "测试账号", Cookies = new()
        {
            new() { Name = "wps_sid", Value = "session", Domain = ".kdocs.cn", Secure = true, HttpOnly = true },
            new() { Name = "host", Value = "host-only", Domain = "drive.kdocs.cn", Secure = true },
            new() { Name = "csrf", Value = "csrf-value", Domain = ".kdocs.cn", Secure = true },
            new() { Name = "rtk", Value = "refresh", Domain = ".kdocs.cn", Path = "/passport/secure", Secure = true },
            new() { Name = "outside", Value = "ignored", Domain = ".example.com", Secure = true }
        }
    };

    private static async Task ApiChecksAsync(string root)
    {
        var account = Account();
        var jar = account.CreateCookies();
        Check(jar.GetCookieHeader(new Uri("https://drive.kdocs.cn/")).Contains("wps_sid=session"), "金山文档 Cookie");
        Check(!jar.GetCookieHeader(new Uri("https://drive.wps.cn/")).Contains("session"), "不同根域不复制 Cookie");
        Check(!jar.GetCookieHeader(new Uri("https://child.drive.kdocs.cn/")).Contains("host-only"), "保留 host-only Cookie");
        Check(!jar.GetCookieHeader(new Uri("http://drive.kdocs.cn/")).Contains("session"), "Secure Cookie");
        Check(!jar.GetCookieHeader(new Uri("https://drive.kdocs.cn/api/v3/groups")).Contains("refresh"), "refresh Cookie 路径");
        Check(jar.GetCookieHeader(new Uri("https://example.com/")).Length == 0, "不导入外部 Cookie");

        using (var api = new WpsApiClient(account, new Handler((request, ct) =>
        {
            Check(request.Headers.GetValues("X-CSRFToken").Single() == "csrf-value", "CSRF Header");
            var url = request.RequestUri!;
            if (url.AbsolutePath == "/api/v3/userinfo") return Json(new { id = 42, name = "测试账号" });
            if (url.AbsolutePath == "/api/v3/groups")
            {
                var second = url.Query.Contains("offset=100");
                return Json(new { groups = new[] { new { id = second ? 2 : 1, name = "空间" } }, has_next = !second });
            }
            if (url.Query.Contains("filter=folder"))
                return url.Query.Contains("offset=0") ? Json(new { files = new[] { new { id = 100, fname = "目录", ftype = "folder", fver = 0 } } }) : Json(new { files = System.Array.Empty<object>() });
            if (url.Query.Contains("offset=0")) return Json(new
            {
                files = Enumerable.Range(1, 100).Select(i => new { id = 100 + i, fname = "file" + i, ftype = "file", fver = 1 })
            });
            return url.Query.Contains("offset=100") ? Json(new { files = new[] { new { id = 201, fname = "末页.docx", ftype = "file", fver = 2 } } }) : Json(new { files = System.Array.Empty<object>() });
        })))
        {
            await api.ValidateAsync(default);
            Check((await api.GetGroupsAsync(default)).Count == 2, "空间分页");
            var files = await api.GetFilesAsync("g /&", "0", default);
            Check(files.Count == 102 && files[0].IsFolder && files.Any(f => f.Id == "201"), "包含文件夹和所有分页文件");
            api.CaptureCookies();
            Check(!account.CreateCookies().GetCookieHeader(new Uri("https://child.drive.kdocs.cn/")).Contains("host-only"), "保存更新后的 Cookie 仍保留 host-only");
        }
        using (var api = new WpsApiClient(account, new Handler((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized))))
            await Reject<WpsAuthenticationException>(() => api.GetGroupsAsync(default), "过期账号");
        using (var api = new WpsApiClient(account, new Handler((_, _) => Json(new { groups = new[] { new { id = 1, name = "重复" } }, has_next = true }))))
            await Reject<InvalidDataException>(() => api.GetGroupsAsync(default), "重复分页不能无限循环");

        var fixture = new byte[10004];
        new byte[] { 0x50, 0x4b, 3, 4 }.CopyTo(fixture, 0);
        var hash = Convert.ToHexString(SHA1.HashData(fixture));
        var item = new WpsFileItem("file", "group", "0", "../课件.pptx", false, fixture.Length, 0, "1");
        var metadata = new { result = "ok", url = "https://cdn.example/file?signature=secret", fsize = fixture.Length, fver = 1, checksums = new { sha1 = hash } };
        var downloadCount = 0;
        using (var api = new WpsApiClient(account, new Handler((_, _) => Json(metadata)), new Handler((request, _) =>
        {
            Check(!request.Headers.Contains("Cookie") && !request.Headers.Contains("X-CSRFToken") && !request.Headers.Contains("Authorization"), "CDN 隔离凭据");
            if (downloadCount++ == 0) return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://second.example/object") } };
            return Bytes(fixture);
        })))
        {
            var file = await api.DownloadAsync(item, root, null, default);
            Check(File.ReadAllBytes(file).SequenceEqual(fixture), "下载字节和 SHA-1");
            Check(Path.GetFullPath(file).StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar), "路径不能越界");
            var saved = File.ReadAllBytes(file);
            var changedMetadata = new { metadata.result, metadata.url, metadata.fsize, fver = 2, metadata.checksums };
            using var bad = new WpsApiClient(account, new Handler((_, _) => Json(changedMetadata)), new Handler((_, _) => Bytes(Encoding.UTF8.GetBytes("bad content"))));
            await Reject<InvalidDataException>(() => bad.DownloadAsync(item, root, null, default), "错误内容拒绝发布");
            Check(File.ReadAllBytes(file).SequenceEqual(saved), "失败保留旧缓存");
        }
        using (var api = new WpsApiClient(account, new Handler((_, _) => Json(metadata)), new Handler((_, _) =>
        {
            var wrong = (byte[])fixture.Clone(); wrong[20] = 1; return Bytes(wrong);
        }))) await Reject<InvalidDataException>(() => api.DownloadAsync(item, Path.Combine(root, "bad-hash"), null, default), "相同大小错误校验和");
        using (var api = new WpsApiClient(account, new Handler((_, _) => Json(metadata)), new Handler((_, _) =>
        {
            var result = Bytes(Encoding.UTF8.GetBytes("<html>login</html>")); result.Content.Headers.ContentType = new("text/html"); return result;
        }))) await Reject<InvalidDataException>(() => api.DownloadAsync(item, Path.Combine(root, "bad-html"), null, default), "登录 HTML 不当作文件");
        using (var api = new WpsApiClient(account, new Handler((_, _) => Json(metadata)), new Handler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct); return Bytes(fixture);
        })))
        {
            using var cancel = new CancellationTokenSource(50);
            await Reject<OperationCanceledException>(() => api.DownloadAsync(item, Path.Combine(root, "cancel"), null, cancel.Token), "下载可取消");
        }
        Check(!Directory.EnumerateFiles(root, "*.part", SearchOption.AllDirectories).Any(), "失败清理临时文件");
        using (var api = new WpsApiClient(account, new Handler((_, _) => Json(new { url = "https://cdn.example/text", fsize = 5 })), new Handler((_, _) =>
        {
            var result = Bytes(Encoding.UTF8.GetBytes("hello")); result.Content.Headers.ContentType = new("text/plain"); return result;
        })))
        {
            var file = await api.DownloadAsync(item with { Name = "文本.txt" }, root, null, default);
            Check(File.ReadAllText(file) == "hello", "支持普通文本文件");
        }
    }

    private static void StoreChecks(string root)
    {
        var folder = Path.Combine(root, "accounts");
        var store = new WpsAccountStore(folder);
        store.Save(Account());
        var path = Path.Combine(folder, "wps_accounts.dat");
        Check(!Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains("session"), "账号凭据加密");
        store = new WpsAccountStore(folder);
        Check(store.Current?.UserId == "42" && store.Accounts.Count == 1, "恢复账号");
        store.Save(Account());
        Check(store.Accounts.Count == 1, "重复登录更新账号");
        var second = Account(); second.UserId = "43";
        store.Save(second);
        store.Activate(store.Accounts[0]);
        Check(new WpsAccountStore(folder).Current?.UserId == "42", "切换账号持久化");
        store.Remove(store.Accounts[0]);
        Check(new WpsAccountStore(folder).Accounts.Count == 1, "移除账号持久化");
    }

    private static void UiChecks(string root)
    {
        var app = new Application();
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(app.Dispatcher));
        app.Resources.MergedDictionaries.Add(new iNKORE.UI.WPF.Modern.ThemeResources());
        app.Resources.MergedDictionaries.Add(new iNKORE.UI.WPF.Modern.Controls.XamlControlsResources());
        var plugin = new ICC.CE.ENBX.Plugin { PluginConfigFolder = Path.Combine(root, "ui") };
        var auth = new SeewoAuthManager(plugin.PluginConfigFolder);
        var api = new SeewoApiClient(auth);
        var window = new SeewoCloudWindow(plugin, auth, api, new SeewoDownloader(api, plugin.PluginConfigFolder));
        typeof(SeewoCloudWindow).GetMethod("ShowAccountManager", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(bool) }, null)!.Invoke(window, new object[] { false });
        var content = (Grid)window.FindName("MainContentContainer");
        var panel = (StackPanel)((ScrollViewer)content.Children[0]).Content;
        var buttons = panel.Children.OfType<Button>().ToList();
        Check(buttons[^2].Content.ToString() == "＋ 添加希沃账号" && buttons[^1].Content.ToString() == "＋ 添加 WPS 账号", "WPS 添加按钮位于希沃下方");
        using var browser = new WpsBrowserControl(Account(), root);
        browser.Measure(new Size(980, 600));
        browser.Arrange(new Rect(0, 0, 980, 600));
        Check(browser.ActualWidth == 980, "WPS 浏览器布局");
        BrowserNavigationChecks(root);
        window.Close();
    }

    private static void BrowserNavigationChecks(string root)
    {
        var fixture = new byte[] { 0x50, 0x4b, 3, 4, 1, 2, 3, 4 };
        string? opened = null;
        using var api = new WpsApiClient(Account(), new Handler((request, ct) =>
        {
            var url = request.RequestUri!;
            if (url.AbsolutePath == "/api/v3/userinfo") return Json(new { id = 42, name = "测试账号" });
            if (url.AbsolutePath == "/api/v3/groups") return Json(new { groups = new[] { new { id = 1, name = "我的云文档" }, new { id = 2, name = "共享空间" } } });
            if (url.AbsolutePath.EndsWith("/download")) return Json(new { url = "https://cdn.example/object", fsize = fixture.Length });
            var folder = url.Query.Contains("filter=folder") && url.Query.Contains("parentid=0");
            var files = !url.Query.Contains("filter=folder") && url.Query.Contains("parentid=10");
            if (!url.Query.Contains("offset=0")) return Json(new { files = System.Array.Empty<object>() });
            return Json(new { files = folder ? new[] { new { id = 10, fname = "教学课件", ftype = "folder" } } :
                files ? new[] { new { id = 11, fname = "课件.pptx", ftype = "file" } } : System.Array.Empty<object>() });
        }), new Handler((_, _) => Bytes(fixture)));
        using var browser = new WpsBrowserControl(Account(), root, api: api, openFile: path => opened = path);
        T Field<T>(string name) => (T)typeof(WpsBrowserControl).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(browser)!;
        Task Invoke(string name, params object[] args) => (Task)typeof(WpsBrowserControl).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(browser, args)!;
        Pump(Invoke("LoadAsync"));
        var tree = Field<TreeView>("_tree");
        var list = Field<ListView>("_files");
        Check(tree.Items.Count == 2 && list.Items.Count == 1, "空间树及根目录");
        var group = (TreeViewItem)tree.Items[0];
        Check(((TreeViewItem)group.Items[0]).Header.ToString() == "教学课件", "目录树子节点");
        var folder = (WpsFileItem)list.Items[0];
        Pump(Invoke("OpenAsync", folder));
        Check(list.Items.Count == 1 && ((WpsFileItem)list.Items[0]).Name == "课件.pptx", "双击文件夹进入子目录");
        Pump(Invoke("OpenAsync", list.Items[0]));
        Check(opened != null && File.Exists(opened), "下载成功后调用默认打开回调");
        Field<Button>("_up").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Drain();
        Check(list.Items.Count == 1 && ((WpsFileItem)list.Items[0]).IsFolder, "返回上级目录");
        Field<ComboBox>("_groups").SelectedIndex = 1;
        Drain();
        Check(((WpsFileItem)list.Items[0]).GroupId == "2", "空间切换后列表属于新空间");
    }

    private static void Pump(Task task)
    {
        if (!task.IsCompleted)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)));
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }
        task.GetAwaiter().GetResult();
        Drain();
    }

    private static void Drain()
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    private static async Task LiveAsync(string filename, string root)
    {
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(filename));
        var account = new WpsAccount();
        foreach (var cookie in document.RootElement.GetProperty("cookies").GetProperty("cookies").EnumerateArray())
        {
            var domain = cookie.GetProperty("domain").GetString()!;
            var hostOnly = cookie.TryGetProperty("hostOnly", out var host) && host.GetBoolean();
            DateTime? expires = cookie.TryGetProperty("expires", out var exp) && exp.ValueKind == JsonValueKind.String && DateTime.TryParse(exp.GetString(), out var expiry) ? expiry.ToUniversalTime() : null;
            account.Cookies.Add(new WpsCookie
            {
                Name = cookie.GetProperty("key").GetString()!, Value = cookie.GetProperty("value").GetString()!,
                Domain = hostOnly ? domain : "." + domain.TrimStart('.'), Path = cookie.GetProperty("path").GetString()!,
                Secure = cookie.TryGetProperty("secure", out var secure) && secure.GetBoolean(), Expires = expires
            });
        }
        using var api = new WpsApiClient(account);
        await api.ValidateAsync(default);
        var groups = await api.GetGroupsAsync(default);
        Check(groups.Count > 0, "真实空间列表");
        var group = groups.FirstOrDefault(g => g.Name == "我的云文档") ?? groups[0];
        var files = await api.GetFilesAsync(group.Id, "0", default);
        Console.WriteLine($"PASS: C# 真实账号验证、{groups.Count} 个空间、根目录 {files.Count} 个条目（不输出账号凭据）");
        var example = files.FirstOrDefault(f => f.Name == "欢迎使用WPS云文档.docx");
        if (example != null)
        {
            var path = await api.DownloadAsync(example, root, null, default);
            Check(new FileInfo(path).Length > 0, "真实下载");
            Console.WriteLine($"PASS: 示例文档下载、大小与 SHA-1 校验（{new FileInfo(path).Length} 字节）；未启动关联程序");
        }
    }

    private static async Task Reject<T>(Func<Task> action, string message) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception(message);
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Bytes(byte[] value) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(value) };

    private sealed class Handler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public Handler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler) => _handler = (r, c) => Task.FromResult(handler(r, c));
        public Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => _handler(request, cancellationToken);
    }
}

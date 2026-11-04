using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using ICC.CE.ENBX.Wps.Models;
using ICC.CE.ENBX.Wps.Services;

internal static class CacheChecks
{
    public static async Task RunAsync(string root)
    {
        var account = new WpsAccount();
        var item = new WpsFileItem("file", "group", "0", "课件.pptx", false, 8, 0, "1");
        var bytes = new byte[] { 0x50, 0x4b, 3, 4, 1, 2, 3, 4 };
        var version = 1;
        var downloads = 0;
        using var api = new WpsApiClient(account, new Handler(() => Json(new
        {
            result = "ok", url = "https://cdn.example/object", fsize = bytes.Length, fver = version,
            checksums = new { sha1 = Convert.ToHexString(SHA1.HashData(bytes)) }
        })), new Handler(() => { downloads++; return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }; }));
        var original = await api.DownloadAsync(item, root, null, default);
        using (var locked = new FileStream(original, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Check(await api.DownloadAsync(item, root, null, default) == original && downloads == 1, "未变化且独占锁定时复用原路径，不重复下载");
            // Reopening the client simulates returning to the browser or restarting the host.
            using var reopened = new WpsApiClient(account, new Handler(() => Json(new
            {
                url = "https://cdn.example/object", fsize = bytes.Length, fver = version,
                checksums = new { sha1 = Convert.ToHexString(SHA1.HashData(bytes)) }
            })), new Handler(() => throw new Exception("不应重新下载")));
            Check(await reopened.DownloadAsync(item, root, null, default) == original, "重启后缓存信息仍可用");
            version = 2;
            bytes = new byte[] { 0x50, 0x4b, 3, 4, 9, 8, 7, 6 };
            var updated = await api.DownloadAsync(item, root, null, default);
            Check(updated != original && Path.GetFileName(updated).StartsWith("课件_") && updated.EndsWith(".pptx"), "云端变化且锁定时加时间后缀");
            Check(File.ReadAllBytes(updated).SequenceEqual(bytes), "新文件为新内容");
            locked.Position = 4;
            Check(locked.ReadByte() == 1, "占用中的旧文件保持不变");
            using var updatedLock = new FileStream(updated, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Check(await api.DownloadAsync(item, root, null, default) == updated && downloads == 2, "再次打开复用带后缀文件，不产生更多副本");
        }
        version = 3;
        bytes = new byte[] { 0x50, 0x4b, 3, 4, 5, 5, 5, 5 };
        Check(await api.DownloadAsync(item, root, null, default) == original && downloads == 3, "云端变化且未占用时更新原路径");
        Check(File.ReadAllBytes(original).SequenceEqual(bytes), "未占用文件更新成功");

        // Legacy version-directory downloads can be reused without downloading again.
        var legacyRoot = Path.Combine(root, "legacy");
        var legacy = Path.Combine(legacyRoot, account.AccountId, "group", "file", "3", "课件.pptx");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllBytes(legacy, bytes);
        using (var legacyLock = new FileStream(legacy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Check(await api.DownloadAsync(item, legacyRoot, null, default) == legacy && downloads == 3, "旧版缓存被独占锁定时仍复用原路径");
            Check(await api.DownloadAsync(item, legacyRoot, null, default) == legacy && downloads == 3, "旧版缓存迁移后继续复用");
        }
        version = 4;
        bytes = new byte[] { 0x50, 0x4b, 3, 4, 6, 6, 6, 6 };
        var migrated = await api.DownloadAsync(item, legacyRoot, null, default);
        Check(migrated != legacy && downloads == 4 && File.ReadAllBytes(migrated).SequenceEqual(bytes), "旧版缓存的云端版本变化后下载新内容");
        Check(!Directory.EnumerateFiles(root, "*.part", SearchOption.AllDirectories).Any(), "缓存复用与更新没有残留临时文件");
        Console.WriteLine("PASS: 独占锁定文件复用、缓存持久化、版本变化时更新或时间后缀、新副本复用与旧缓存迁移");
    }

    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    private sealed class Handler(Func<HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(callback());
    }
}

using System.Net;
using System.Text.Json.Serialization;

namespace ICC.CE.ENBX.Wps.Models;

public sealed class WpsAccount
{
    public string AccountId { get; set; } = Guid.NewGuid().ToString("N");
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "WPS 用户";
    public string AvatarUrl { get; set; } = "";
    public bool IsExpired { get; set; }
    public List<WpsCookie> Cookies { get; set; } = new();
    [JsonIgnore] public string DisplayName => Name + " · WPS";

    public CookieContainer CreateCookies()
    {
        var jar = new CookieContainer(1000, 100, 16384);
        foreach (var item in Cookies)
        {
            if (!WpsCookie.IsWpsDomain(item.Domain)) continue;
            if (item.Expires is { } expiry && expiry <= DateTime.UtcNow) continue;
            var cookie = new Cookie(item.Name, item.Value, item.Path)
            {
                Secure = item.Secure, HttpOnly = item.HttpOnly
            };
            if (item.Expires is { } expires) cookie.Expires = expires;
            if (item.Domain.StartsWith('.')) { cookie.Domain = item.Domain; jar.Add(cookie); }
            else jar.Add(new Uri($"{(item.Secure ? "https" : "http")}://{item.Domain}{item.Path}"), cookie);
        }
        return jar;
    }
}

public sealed class WpsCookie
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Path { get; set; } = "/";
    public bool Secure { get; set; }
    public bool HttpOnly { get; set; }
    public DateTime? Expires { get; set; }

    public static bool IsWpsDomain(string domain)
    {
        var host = domain.TrimStart('.');
        return new[] { "wps.cn", "kdocs.cn", "wps.com" }.Any(root =>
            host.Equals(root, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + root, StringComparison.OrdinalIgnoreCase));
    }
}

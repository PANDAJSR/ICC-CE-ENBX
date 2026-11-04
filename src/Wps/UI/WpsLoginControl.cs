using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ICC.CE.ENBX.Wps.Models;
using ICC.CE.ENBX.Wps.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace ICC.CE.ENBX.Wps.UI;

public sealed class WpsLoginControl : UserControl, IDisposable
{
    private readonly WebView2 _web = new();
    private readonly TextBlock _status = new() { Text = "正在打开 WPS 登录页面…", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8) };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly CancellationTokenSource _lifetime = new();
    private readonly WpsAccountStore _store;
    private readonly string _configFolder;
    private bool _initialized, _checking, _disposed, _completed;
    public event Action<WpsAccount>? LoginSuccess;
    public event Action? CancelRequested;

    public WpsLoginControl(WpsAccountStore store, string configFolder)
    {
        _store = store;
        _configFolder = configFolder;
        var root = new DockPanel { Margin = new Thickness(16) };
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        var back = new Button { Content = "返回账号", Padding = new Thickness(12, 6, 12, 6) };
        back.Click += (_, _) => CancelRequested?.Invoke();
        toolbar.Children.Add(back);
        var refresh = new Button { Content = "刷新", Margin = new Thickness(8, 0, 0, 0) };
        refresh.Click += (_, _) => _web.CoreWebView2?.Reload();
        toolbar.Children.Add(refresh);
        toolbar.Children.Add(new TextBlock { Text = "在 WPS 页面完成扫码或手机号登录，成功后自动进入文件列表。", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) });
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);
        DockPanel.SetDock(_status, Dock.Bottom);
        root.Children.Add(_status);
        root.Children.Add(_web);
        Content = root;
        Loaded += OnLoaded;
        _timer.Tick += OnPoll;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialized || _disposed) return;
        _initialized = true;
        try
        {
            var folder = Path.Combine(_configFolder, "WpsLoginSessions", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: folder);
            if (_disposed) return;
            await _web.EnsureCoreWebView2Async(environment);
            if (_disposed) return;
            var core = _web.CoreWebView2;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.NewWindowRequested += OnNewWindow;
            core.NavigationCompleted += OnNavigationCompleted;
            core.Navigate(WpsApiClient.LoginUrl);
            _status.Text = "请完成 WPS 登录；若出现介绍页，点击“免费使用”。";
            _timer.Start();
        }
        catch (Exception ex) { if (!_disposed) _status.Text = $"无法打开登录页面：{ex.Message}。请检查 WebView2 Runtime。"; }
    }

    private void OnNewWindow(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && uri.Scheme == "https" && WpsCookie.IsWpsDomain(uri.Host))
            _web.CoreWebView2.Navigate(uri.AbsoluteUri);
    }
    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e) => await CheckAsync();
    private async void OnPoll(object? sender, EventArgs e) => await CheckAsync();

    private async Task CheckAsync()
    {
        if (_disposed || _checking || _completed || _web.CoreWebView2 == null) return;
        _checking = true;
        try
        {
            var cookies = await _web.CoreWebView2.CookieManager.GetCookiesAsync(null);
            if (_disposed) return;
            var account = new WpsAccount
            {
                Cookies = cookies.Where(c => WpsCookie.IsWpsDomain(c.Domain)).Select(c => new WpsCookie
                {
                    Name = c.Name, Value = c.Value, Domain = c.Domain, Path = c.Path,
                    Secure = c.IsSecure, HttpOnly = c.IsHttpOnly, Expires = c.IsSession ? null : c.Expires.ToUniversalTime()
                }).ToList()
            };
            if (!account.Cookies.Any(c => c.Name is "wps_sid" or "kso_sid" && c.Value.Length > 0 &&
                c.Domain.TrimStart('.').EndsWith("kdocs.cn", StringComparison.OrdinalIgnoreCase))) return;
            using var api = new WpsApiClient(account);
            await api.ValidateAsync(_lifetime.Token);
            if (_disposed) return;
            api.CaptureCookies();
            _store.Save(account);
            _completed = true;
            var success = LoginSuccess;
            Dispose();
            success?.Invoke(account);
        }
        catch (OperationCanceledException) { }
        catch (WpsAuthenticationException) { if (!_disposed) _status.Text = "等待登录完成…"; }
        catch (Exception ex) { if (!_disposed) _status.Text = $"保存或验证 WPS 登录失败：{ex.Message}，稍后自动重试。"; }
        finally { _checking = false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _timer.Stop();
        _timer.Tick -= OnPoll;
        Loaded -= OnLoaded;
        if (_web.CoreWebView2 is { } core)
        {
            core.NewWindowRequested -= OnNewWindow;
            core.NavigationCompleted -= OnNavigationCompleted;
        }
        _web.Dispose();
        _lifetime.Dispose();
    }
}

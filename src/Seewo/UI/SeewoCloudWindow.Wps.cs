using System.IO;
using System.Windows;
using System.Windows.Controls;
using ICC.CE.ENBX.Wps.Models;
using ICC.CE.ENBX.Wps.Services;
using ICC.CE.ENBX.Wps.UI;

namespace ICC.CE.ENBX.Seewo.UI;

public partial class SeewoCloudWindow
{
    private WpsAccountStore _wpsAccounts = null!;
    private WpsLoginControl? _wpsLogin;
    private WpsBrowserControl? _wpsBrowser;
    private bool _showingWps;

    private void InitializeWps() => _wpsAccounts = new WpsAccountStore(_plugin.PluginConfigFolder);

    private void DisposeWpsView()
    {
        _wpsLogin?.Dispose();
        _wpsLogin = null;
        _wpsBrowser?.Dispose();
        _wpsBrowser = null;
    }

    private void ShowWpsLogin()
    {
        if (!CanChangeAccount()) return;
        ClearContent();
        _wpsLogin = new WpsLoginControl(_wpsAccounts, _plugin.PluginConfigFolder);
        _wpsLogin.LoginSuccess += ShowWpsBrowser;
        _wpsLogin.CancelRequested += () => ShowAccountManager();
        MainContentContainer.Children.Add(_wpsLogin);
    }

    private void ShowWpsBrowser(WpsAccount account)
    {
        if (_closed || !CanChangeAccount()) return;
        try
        {
            _wpsAccounts.Activate(account);
            ClearContent();
            _showingWps = true;
            _plugin.Settings.CloudAccountProvider = "wps";
            _plugin.SaveSettings();
            UpdateUserUi();
            _wpsBrowser = new WpsBrowserControl(account, Path.Combine(_plugin.PluginConfigFolder, "WpsDownloads"), () => _wpsAccounts.Save(account));
            _wpsBrowser.FileOpened += () => { if (!_closed) WindowState = WindowState.Minimized; };
            MainContentContainer.Children.Add(_wpsBrowser);
        }
        catch (Exception ex)
        {
            if (!_closed) MessageBox.Show(this, ex.Message, "无法打开 WPS 账号", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void AddWpsAccountMenu(ContextMenu menu)
    {
        foreach (var account in _wpsAccounts.Accounts.ToList())
        {
            var item = new MenuItem { Header = account.DisplayName, IsCheckable = true, IsChecked = _showingWps && account == _wpsAccounts.Current };
            item.Click += (_, _) => ShowWpsBrowser(account);
            menu.Items.Add(item);
        }
        if (_showingWps)
        {
            var login = new MenuItem { Header = "重新登录 WPS 账号" };
            login.Click += (_, _) => ShowWpsLogin();
            menu.Items.Add(login);
        }
    }

    private void AddWpsAccountCards(StackPanel panel)
    {
        if (_wpsAccounts.LoadError != null) panel.Children.Add(new TextBlock { Text = _wpsAccounts.LoadError, TextWrapping = TextWrapping.Wrap });
        foreach (var account in _wpsAccounts.Accounts.ToList())
        {
            var card = new DockPanel { Margin = new Thickness(0, 0, 0, 24) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(actions, Dock.Right);
            var enter = new Button { Content = "进入", Padding = new Thickness(12, 7, 12, 7) };
            enter.Click += (_, _) => ShowWpsBrowser(account);
            actions.Children.Add(enter);
            var more = new Button { Content = "⌄", Margin = new Thickness(4, 0, 0, 0), ToolTip = "WPS 账号选项" };
            more.Click += (_, _) =>
            {
                var menu = new ContextMenu { PlacementTarget = more };
                var login = new MenuItem { Header = "重新登录" };
                login.Click += (_, _) => ShowWpsLogin();
                menu.Items.Add(login);
                var remove = new MenuItem { Header = "从此设备移除" };
                remove.Click += (_, _) =>
                {
                    if (MessageBox.Show(this, $"移除“{account.DisplayName}”的本机登录信息？不会删除云端文件。", "移除 WPS 账号", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                    try
                    {
                        var wasCurrent = account == _wpsAccounts.Current;
                        _wpsAccounts.Remove(account);
                        if (wasCurrent) _showingWps = false;
                        ShowAccountManager();
                    }
                    catch (Exception ex) { MessageBox.Show(this, ex.Message, "移除 WPS 账号失败"); }
                };
                menu.Items.Add(remove);
                menu.IsOpen = true;
            };
            actions.Children.Add(more);
            card.Children.Add(actions);
            var identity = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), MaxWidth = 280 };
            identity.Children.Add(new TextBlock { Text = account.DisplayName, FontSize = 20, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            identity.Children.Add(new TextBlock { Text = account.IsExpired ? "登录已过期，请重新登录" : "金山文档 / WPS 云文档", FontSize = 12, Margin = new Thickness(0, 4, 0, 0) });
            card.Children.Add(identity);
            panel.Children.Add(card);
        }
    }
}

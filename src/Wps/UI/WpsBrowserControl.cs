using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using ICC.CE.ENBX.Wps.Models;
using ICC.CE.ENBX.Wps.Services;

namespace ICC.CE.ENBX.Wps.UI;

public sealed class WpsBrowserControl : UserControl, IDisposable
{
    private readonly WpsApiClient _api;
    private readonly string _cacheRoot;
    private readonly Action? _saveAccount;
    private readonly Action<string> _openFile;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _operation;
    private readonly ComboBox _groups = new() { MinWidth = 180, DisplayMemberPath = nameof(WpsGroup.Name), Margin = new Thickness(8, 0, 8, 0) };
    private readonly ListView _files = new();
    private readonly TextBlock _status = new() { Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _breadcrumbs = new() { Orientation = Orientation.Horizontal };
    private readonly ProgressBar _progress = new() { Height = 4, Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed };
    private readonly Button _cancel = new() { Content = "取消", Visibility = Visibility.Collapsed, Margin = new Thickness(8, 0, 0, 0) };
    private readonly Button _up = new() { Content = "上一级", Padding = new Thickness(12, 6, 12, 6) };
    private readonly Button _refresh = new() { Content = "刷新", Padding = new Thickness(12, 6, 12, 6) };
    private readonly TreeView _tree = new() { Width = 200, Margin = new Thickness(0, 0, 12, 0) };
    private readonly Dictionary<string, TreeViewItem> _groupNodes = new();
    private readonly HashSet<TreeViewItem> _loadingNodes = new();
    private List<(string Id, string Name)> _path = new();
    private bool _disposed, _initialized, _loading;
    public bool IsDownloading { get; private set; }
    public event Action? FileOpened;

    public WpsBrowserControl(WpsAccount account, string cacheRoot, Action? saveAccount = null,
        WpsApiClient? api = null, Action<string>? openFile = null)
    {
        _api = api ?? new WpsApiClient(account);
        _cacheRoot = cacheRoot;
        _saveAccount = saveAccount;
        _openFile = openFile ?? (path => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }));
        var root = new DockPanel { Margin = new Thickness(20) };
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        toolbar.Children.Add(new TextBlock { Text = "文档空间", VerticalAlignment = VerticalAlignment.Center });
        toolbar.Children.Add(_groups);
        toolbar.Children.Add(_up);
        toolbar.Children.Add(_refresh);
        toolbar.Children.Add(_cancel);
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);
        var crumbs = new ScrollViewer { Content = _breadcrumbs, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(crumbs, Dock.Top);
        root.Children.Add(crumbs);
        var footer = new StackPanel();
        footer.Children.Add(_progress);
        footer.Children.Add(_status);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        var view = new GridView();
        view.Columns.Add(new GridViewColumn { Header = "名称", DisplayMemberBinding = new Binding(nameof(WpsFileItem.Name)), Width = 390 });
        view.Columns.Add(new GridViewColumn { Header = "类型", DisplayMemberBinding = new Binding(nameof(WpsFileItem.Kind)), Width = 90 });
        view.Columns.Add(new GridViewColumn { Header = "大小", DisplayMemberBinding = new Binding(nameof(WpsFileItem.DisplaySize)), Width = 100 });
        view.Columns.Add(new GridViewColumn { Header = "修改时间", DisplayMemberBinding = new Binding(nameof(WpsFileItem.DisplayTime)), Width = 160 });
        _files.View = view;
        _files.MouseDoubleClick += OnDoubleClick;
        _files.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && _files.SelectedItem is WpsFileItem item) { e.Handled = true; await OpenAsync(item); }
        };
        var body = new DockPanel();
        DockPanel.SetDock(_tree, Dock.Left);
        body.Children.Add(_tree);
        body.Children.Add(_files);
        root.Children.Add(body);
        Content = root;
        _groups.SelectionChanged += async (_, _) =>
        {
            if (!_initialized || _disposed || IsDownloading) return;
            if (_groups.SelectedItem is WpsGroup group) await NavigateAsync(new() { ("0", group.Name) });
        };
        _up.Click += async (_, _) => { if (_path.Count > 1) await NavigateAsync(_path.Take(_path.Count - 1).ToList()); };
        _refresh.Click += async (_, _) => await LoadAsync();
        _cancel.Click += (_, _) => _operation?.Cancel();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialized || _disposed) return;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (_loading || IsDownloading || _disposed) return;
        _loading = true;
        SetBusy(true);
        _status.Text = "正在加载 WPS 文档空间…";
        try
        {
            await _api.ValidateAsync(_lifetime.Token);
            if (_disposed) return;
            SaveAccount();
            var groups = await _api.GetGroupsAsync(_lifetime.Token);
            if (_disposed) return;
            var selected = (_groups.SelectedItem as WpsGroup)?.Id;
            _initialized = false;
            _groups.ItemsSource = groups;
            _groups.SelectedItem = groups.FirstOrDefault(g => g.Id == selected) ?? groups.FirstOrDefault(g => g.Name == "我的云文档") ?? groups.FirstOrDefault();
            _tree.Items.Clear();
            _groupNodes.Clear();
            foreach (var entry in groups)
            {
                var node = MakeFolderNode(entry, new() { ("0", entry.Name) });
                _groupNodes.Add(entry.Id, node);
                _tree.Items.Add(node);
            }
            _initialized = true;
            if (_groups.SelectedItem is WpsGroup group)
            {
                var path = selected == group.Id && _path.Count > 0 ? _path.ToList() : new() { ("0", group.Name) };
                await LoadFolderAsync(group, path, _lifetime.Token);
            }
            else { _files.ItemsSource = null; _status.Text = "此账号暂无文档空间。"; }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_disposed) _status.Text = ex.Message; }
        finally { _loading = false; if (!_disposed) SetBusy(false); }
    }

    private async Task NavigateAsync(List<(string Id, string Name)> path)
    {
        if (_loading || IsDownloading || _disposed || _groups.SelectedItem is not WpsGroup group) return;
        _loading = true;
        SetBusy(true);
        // Clear the previous directory immediately, so its entries cannot be opened in a new space.
        _files.ItemsSource = null;
        _status.Text = "正在读取目录…";
        try { await LoadFolderAsync(group, path, _lifetime.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_disposed) _status.Text = ex.Message; }
        finally { _loading = false; if (!_disposed) SetBusy(false); }
    }

    private async Task LoadFolderAsync(WpsGroup group, List<(string Id, string Name)> path, CancellationToken ct)
    {
        _path = path;
        _files.ItemsSource = null;
        _breadcrumbs.Children.Clear();
        for (var i = 0; i < _path.Count; i++)
        {
            var depth = i + 1;
            var button = new Button { Content = _path[i].Name, Margin = new Thickness(0, 0, 4, 0), Padding = new Thickness(8, 4, 8, 4) };
            button.Click += async (_, _) => await NavigateAsync(_path.Take(depth).ToList());
            _breadcrumbs.Children.Add(button);
        }
        var files = await _api.GetFilesAsync(group.Id, path[^1].Id, ct);
        if (_disposed) return;
        _files.ItemsSource = files;
        UpdateFolderTree(group, files);
        SaveAccount();
        _status.Text = files.Count == 0 ? "此文件夹为空。" : $"{files.Count(x => x.IsFolder)} 个文件夹，{files.Count(x => !x.IsFolder)} 个文件。双击文件下载并使用默认程序打开。";
    }

    private async void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(_files, e.OriginalSource as DependencyObject) is ListViewItem row && row.Content is WpsFileItem item)
        { e.Handled = true; await OpenAsync(item); }
    }

    private async Task OpenAsync(WpsFileItem item)
    {
        if (_disposed || _loading || IsDownloading) return;
        if (item.IsFolder) { await NavigateAsync(_path.Append((item.Id, item.Name)).ToList()); return; }
        IsDownloading = true;
        SetBusy(true);
        _cancel.Visibility = _progress.Visibility = Visibility.Visible;
        _progress.Value = 0;
        _operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _status.Text = $"正在下载 {item.Name}…";
        try
        {
            var path = await _api.DownloadAsync(item, _cacheRoot, new Progress<double>(value =>
            {
                if (!_disposed && IsDownloading) { _progress.Value = value; _status.Text = $"正在下载 {item.Name}… {value:F0}%"; }
            }), _operation.Token);
            if (_disposed) return;
            _openFile(path);
            _status.Text = $"已使用默认程序打开：{item.Name}";
            FileOpened?.Invoke();
        }
        catch (OperationCanceledException) { if (!_disposed) _status.Text = "下载已取消或超时。"; }
        catch (Exception ex) { if (!_disposed) _status.Text = $"无法打开文件：{ex.Message}"; }
        finally
        {
            _operation.Dispose();
            _operation = null;
            IsDownloading = false;
            if (!_disposed) { _cancel.Visibility = _progress.Visibility = Visibility.Collapsed; SetBusy(false); }
        }
    }

    private void SetBusy(bool busy)
    {
        _groups.IsEnabled = _files.IsEnabled = _refresh.IsEnabled = _breadcrumbs.IsEnabled = _tree.IsEnabled = !busy;
        _up.IsEnabled = !busy && _path.Count > 1;
    }

    private TreeViewItem MakeFolderNode(WpsGroup group, List<(string Id, string Name)> path)
    {
        var node = new TreeViewItem { Header = path[^1].Name, Tag = path, ToolTip = path[^1].Name };
        node.Items.Add(new TreeViewItem { Header = "正在加载…", IsEnabled = false });
        node.Selected += async (_, e) =>
        {
            e.Handled = true;
            if (_loading || IsDownloading || _disposed) return;
            // Suppress SelectionChanged while choosing the tree node's space.
            _initialized = false;
            _groups.SelectedItem = group;
            _initialized = true;
            await NavigateAsync(path.ToList());
        };
        node.Expanded += async (_, e) =>
        {
            e.Handled = true;
            if (node.Items.Count != 1 || node.Items[0] is not TreeViewItem { Tag: null }) return;
            if (!_loadingNodes.Add(node)) return;
            try
            {
                var files = await _api.GetFilesAsync(group.Id, path[^1].Id, _lifetime.Token);
                if (_disposed) return;
                FillFolderNode(node, group, path, files);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!_disposed) { node.IsExpanded = false; _status.Text = ex.Message; }
            }
            finally { _loadingNodes.Remove(node); }
        };
        return node;
    }

    private void FillFolderNode(TreeViewItem node, WpsGroup group, List<(string Id, string Name)> path, List<WpsFileItem> files)
    {
        node.Items.Clear();
        foreach (var folder in files.Where(f => f.IsFolder))
            node.Items.Add(MakeFolderNode(group, path.Append((folder.Id, folder.Name)).ToList()));
    }

    private void UpdateFolderTree(WpsGroup group, List<WpsFileItem> files)
    {
        if (!_groupNodes.TryGetValue(group.Id, out var root)) return;
        TreeViewItem? node = root;
        for (var i = 1; i < _path.Count; i++)
        {
            var id = _path[i].Id;
            node = node.Items.OfType<TreeViewItem>().FirstOrDefault(n => n.Tag is List<(string Id, string Name)> p && p[^1].Id == id);
            if (node == null) return;
        }
        FillFolderNode(node, group, _path, files);
        node.IsExpanded = true;
    }

    private void SaveAccount()
    {
        _api.CaptureCookies();
        _saveAccount?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _operation?.Cancel();
        _api.Dispose();
        _lifetime.Dispose();
        Loaded -= OnLoaded;
    }
}

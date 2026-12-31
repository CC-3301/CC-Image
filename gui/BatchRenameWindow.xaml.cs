using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace ImageUpscaleGui;

// 文件列表的一行：名称含扩展名，路径列显示所在目录；规则未接入前新名称显示原名
public sealed class BatchRenameItem
{
    public string FullPath { get; init; }
    public string Name { get; init; }
    public string Directory { get; init; }
    public string NewName => Name;
}

public partial class BatchRenameWindow : Window
{
    private enum SortColumn
    {
        Name,
        NewName,
        Path,
    }

    private readonly List<BatchRenameItem> _items = new();

    // 按完整路径去重（Windows 大小写不敏感）
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);

    private SortColumn _sortColumn = SortColumn.Name;
    private bool _sortAscending = true;

    public BatchRenameWindow()
    {
        InitializeComponent();
        RefreshView();
        UpdateSortHeaders();
    }

    // 加入文件与文件夹：文件夹递归收集其下全部文件（不加入文件夹本身），按完整路径去重
    private void AddPaths(IEnumerable<string> paths)
    {
        var added = 0;
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;
            foreach (var file in BatchRenamePath.CollectFiles(path))
            {
                if (!_paths.Add(file))
                    continue;
                _items.Add(new BatchRenameItem
                {
                    FullPath = file,
                    Name = Path.GetFileName(file),
                    Directory = Path.GetDirectoryName(file) ?? "",
                });
                added++;
            }
        }
        RefreshView();
        SetStatus(added > 0 ? $"已添加 {added} 个文件" : "所选文件已在列表中，未重复添加");
    }

    private void RefreshView()
    {
        Func<BatchRenameItem, string> key = _sortColumn switch
        {
            SortColumn.NewName => x => x.NewName,
            SortColumn.Path => x => x.FullPath,
            _ => x => x.Name,
        };
        var rows = _sortAscending
            ? _items.OrderBy(key, NaturalStringComparer.Instance).ToList()
            : _items.OrderByDescending(key, NaturalStringComparer.Instance).ToList();
        FileList.ItemsSource = rows;
        EmptyHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ExecuteButton.IsEnabled = rows.Count > 0;
    }

    private void UpdateSortHeaders()
    {
        NameHeader.Content = "名称" + SortMark(SortColumn.Name);
        NewNameHeader.Content = "新名称" + SortMark(SortColumn.NewName);
        PathHeader.Content = "路径" + SortMark(SortColumn.Path);
    }

    private string SortMark(SortColumn column)
        => _sortColumn == column ? (_sortAscending ? " ▲" : " ▼") : "";

    private void SetStatus(string text) => StatusText.Text = text;

    // 点列头：点当前列切换升序 / 降序，点其它列改为该列升序
    private void ToggleSort(SortColumn column)
    {
        if (_sortColumn == column)
            _sortAscending = !_sortAscending;
        else
        {
            _sortColumn = column;
            _sortAscending = true;
        }
        RefreshView();
        UpdateSortHeaders();
    }

    private void OnSortByName(object sender, RoutedEventArgs e) => ToggleSort(SortColumn.Name);

    private void OnSortByNewName(object sender, RoutedEventArgs e) => ToggleSort(SortColumn.NewName);

    private void OnSortByPath(object sender, RoutedEventArgs e) => ToggleSort(SortColumn.Path);

    // 「添加」直接弹出选择窗口，选中项原样交给 AddPaths 展开文件夹
    private void OnAdd(object sender, RoutedEventArgs e)
    {
        var dlg = new AddPickerWindow { Owner = this };
        if (dlg.ShowDialog() == true && dlg.SelectedPaths != null)
            AddPaths(dlg.SelectedPaths);
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        _items.Clear();
        _paths.Clear();
        RefreshView();
        SetStatus("已清空文件列表");
    }

    // 执行重命名逻辑在规则接入后实现
    private void OnExecute(object sender, RoutedEventArgs e)
    {
    }

    // 窗口级隧道拖拽事件：只拦截文件拖放，先于列表等子控件接收
    private void OnDragOver(object sender, DragEventArgs e) => HandleDragOver(e);

    private void OnDrop(object sender, DragEventArgs e) => HandleDrop(e);

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        // 子控件之间移动也会触发隧道 DragLeave，只有指针离开窗口才收起遮罩
        var pos = e.GetPosition(this);
        if (pos.X < 0 || pos.Y < 0 || pos.X > ActualWidth || pos.Y > ActualHeight)
            HideDropOverlay();
    }

    // 窗口失去激活（如拖拽未松手时 Alt+Tab 切走）：立即隐藏遮罩；切回后若仍在拖拽，下一次 DragOver 重新显示
    private void OnDeactivated(object sender, EventArgs e) => HideDropOverlay();

    private void HandleDragOver(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            HideDropOverlay();
            return;
        }
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        DropOverlay.Visibility = Visibility.Visible;
    }

    private void HandleDrop(DragEventArgs e)
    {
        HideDropOverlay();
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
        {
            AddPaths(paths);
            e.Handled = true;
        }
    }

    private void HideDropOverlay() => DropOverlay.Visibility = Visibility.Collapsed;
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ImageUpscaleGui;

// 文件列表的底层一行：名称含扩展名，路径列显示所在目录；执行改名后名称与路径同步更新
public sealed class BatchRenameItem
{
    public string FullPath { get; set; } = "";
    public string Name { get; set; } = "";
    public string Directory { get; set; } = "";
    // 上次预览得到的新名称（「新名称」列排序键，避免排序与序号互相递归）
    public string LastNewName { get; set; } = "";
}

// 列表显示的一行：名称、新名称、路径与校验结果
public sealed class BatchRenameRow
{
    public BatchRenameItem Item { get; init; }
    public string Name { get; init; } = "";
    public string NewName { get; init; } = "";
    public string Directory { get; init; } = "";
    public string Error { get; init; }
    public bool HasError => Error != null;
    public bool Executed { get; init; }
    // 悬浮在任意一列都显示不合格原因；合格时显示单元格本身内容
    public string NameTip => Error ?? Name;
    public string NewNameTip => Error ?? NewName;
    public string PathTip => Error ?? Directory;
}

public partial class BatchRenameWindow : Window
{
    private enum SortColumn
    {
        Name,
        NewName,
        Path,
    }

    private enum StatusKind
    {
        Info,
        Success,
        Error,
    }

    // 撤销记录：只存最近一次执行成功改名的映射
    private sealed class UndoEntry
    {
        public string Directory = "";
        public string OldName = "";
        public string NewName = "";
    }

    private static readonly Brush TabInactiveBrush = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEC));
    private static readonly Brush TabBorderBrush = new SolidColorBrush(Color.FromRgb(0xC6, 0xC6, 0xC6));
    private static readonly Brush TabOffBrush = new SolidColorBrush(Color.FromRgb(0x99, 0x99, 0x99));
    private static readonly Brush StatusInfoBackground = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xE8));
    private static readonly Brush StatusInfoForeground = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33));
    private static readonly Brush StatusSuccessBackground = new SolidColorBrush(Color.FromRgb(0xED, 0xF7, 0xED));
    private static readonly Brush StatusSuccessForeground = new SolidColorBrush(Color.FromRgb(0x1B, 0x5E, 0x20));
    private static readonly Brush StatusErrorBackground = new SolidColorBrush(Color.FromRgb(0xFD, 0xEC, 0xEA));
    private static readonly Brush StatusErrorForeground = new SolidColorBrush(Color.FromRgb(0xB7, 0x1C, 0x1C));

    private readonly List<BatchRenameItem> _items = new();

    // 按完整路径去重（Windows 大小写不敏感）
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);

    // 页签顺序、启用勾选与当前页
    private readonly List<string> _tabOrder = new();
    private readonly Dictionary<string, bool> _tabEnabled = new(StringComparer.Ordinal)
    {
        [BatchRenameEvaluator.TabReplace] = true,
        [BatchRenameEvaluator.TabSeq] = true,
        [BatchRenameEvaluator.TabAdd] = true,
        [BatchRenameEvaluator.TabDelete] = true,
    };
    private readonly Dictionary<string, TextBlock> _tabTitles = new(StringComparer.Ordinal);
    private string _activeTab = BatchRenameEvaluator.TabReplace;

    // 页签拖动
    private string _dragTabId;
    private Border _dragBorder;
    private Point _dragStart;
    private bool _draggingTab;

    // 序号页预设列表
    private readonly List<string> _presets = new();

    // 数值输入：解析失败或中途清空时保留上一个有效值
    private int _seqStart = 1;
    private int _seqStep = 1;
    private int _seqDigits = 3;
    private int _addPos = 1;
    private int _delPos = 1;
    private int _delCount = 1;

    private SortColumn _sortColumn = SortColumn.Name;
    private bool _sortAscending = true;

    private List<BatchRenameRow> _rows = new();
    private bool _suppressRuleEvents = true;
    private bool _executing;

    // 最近一次执行成功改名的行（执行后显示浅绿底）与最近一次执行的撤销记录
    private bool _justExecuted;
    private readonly HashSet<BatchRenameItem> _executedItems = new();
    private List<UndoEntry> _undo;

    public BatchRenameWindow()
    {
        InitializeComponent();
        LoadSettings();
        TabBar.MouseMove += OnTabBarMouseMove;
        TabBar.MouseLeftButtonUp += OnTabBarMouseLeftButtonUp;
        TabBar.LostMouseCapture += OnTabBarLostMouseCapture;
        RenderTabs();
        UpdateActivePanel();
        _suppressRuleEvents = false;
        RefreshView();
        UpdateSortHeaders();
    }

    // ---------- 设置读写 ----------

    private void LoadSettings()
    {
        var s = SettingsStore.Load();
        _tabOrder.Clear();
        _tabOrder.AddRange(BatchRenameEvaluator.NormalizeTabOrder(s.BatchRenameTabOrder).Split(','));
        _tabEnabled[BatchRenameEvaluator.TabReplace] = s.BatchRenameReplaceEnabled;
        _tabEnabled[BatchRenameEvaluator.TabSeq] = s.BatchRenameSeqEnabled;
        _tabEnabled[BatchRenameEvaluator.TabAdd] = s.BatchRenameAddEnabled;
        _tabEnabled[BatchRenameEvaluator.TabDelete] = s.BatchRenameDeleteEnabled;
        _presets.Clear();
        _presets.AddRange(s.BatchRenameSeqPresets);

        ReplaceFindInput.Text = s.BatchRenameReplaceFind;
        ReplaceWithInput.Text = s.BatchRenameReplaceWith;
        ReplaceRegexCheck.IsChecked = s.BatchRenameReplaceRegex;
        ReplaceCaseCheck.IsChecked = s.BatchRenameReplaceCaseSensitive;

        SeqTemplateInput.Text = s.BatchRenameSeqTemplate;
        _seqStart = s.BatchRenameSeqStart;
        _seqStep = s.BatchRenameSeqStep;
        _seqDigits = s.BatchRenameSeqDigits;
        SeqStartInput.Text = _seqStart.ToString();
        SeqStepInput.Text = _seqStep.ToString();
        SeqDigitsInput.Text = _seqDigits.ToString();
        SeqPadCheck.IsChecked = s.BatchRenameSeqPad;

        AddPrefixInput.Text = s.BatchRenameAddPrefix;
        AddSuffixInput.Text = s.BatchRenameAddSuffix;
        AddByPosCheck.IsChecked = s.BatchRenameAddByPos;
        _addPos = s.BatchRenameAddPos;
        AddPosInput.Text = _addPos.ToString();
        AddPosTextInput.Text = s.BatchRenameAddPosText;

        DelKeywordInput.Text = s.BatchRenameDeleteKeyword;
        DelByPosCheck.IsChecked = s.BatchRenameDeleteByPos;
        _delPos = s.BatchRenameDeletePos;
        _delCount = s.BatchRenameDeleteCount;
        DelPosInput.Text = _delPos.ToString();
        DelCountInput.Text = _delCount.ToString();

        ClearAfterCheck.IsChecked = s.BatchRenameClearAfter;
        OverwriteCheck.IsChecked = s.BatchRenameOverwrite;
    }

    protected override void OnClosed(EventArgs e)
    {
        ClosePresetPopup();
        var s = SettingsStore.Load();
        s.BatchRenameTabOrder = string.Join(",", _tabOrder);
        s.BatchRenameReplaceEnabled = _tabEnabled[BatchRenameEvaluator.TabReplace];
        s.BatchRenameSeqEnabled = _tabEnabled[BatchRenameEvaluator.TabSeq];
        s.BatchRenameAddEnabled = _tabEnabled[BatchRenameEvaluator.TabAdd];
        s.BatchRenameDeleteEnabled = _tabEnabled[BatchRenameEvaluator.TabDelete];
        s.BatchRenameReplaceFind = ReplaceFindInput.Text;
        s.BatchRenameReplaceWith = ReplaceWithInput.Text;
        s.BatchRenameReplaceRegex = ReplaceRegexCheck.IsChecked == true;
        s.BatchRenameReplaceCaseSensitive = ReplaceCaseCheck.IsChecked == true;
        s.BatchRenameSeqTemplate = SeqTemplateInput.Text;
        s.BatchRenameSeqStart = _seqStart;
        s.BatchRenameSeqStep = _seqStep;
        s.BatchRenameSeqDigits = _seqDigits;
        s.BatchRenameSeqPad = SeqPadCheck.IsChecked == true;
        s.BatchRenameSeqPresets = new List<string>(_presets);
        s.BatchRenameAddPrefix = AddPrefixInput.Text;
        s.BatchRenameAddSuffix = AddSuffixInput.Text;
        s.BatchRenameAddByPos = AddByPosCheck.IsChecked == true;
        s.BatchRenameAddPos = _addPos;
        s.BatchRenameAddPosText = AddPosTextInput.Text;
        s.BatchRenameDeleteKeyword = DelKeywordInput.Text;
        s.BatchRenameDeleteByPos = DelByPosCheck.IsChecked == true;
        s.BatchRenameDeletePos = _delPos;
        s.BatchRenameDeleteCount = _delCount;
        s.BatchRenameClearAfter = ClearAfterCheck.IsChecked == true;
        s.BatchRenameOverwrite = OverwriteCheck.IsChecked == true;
        SettingsStore.Save(s);
        base.OnClosed(e);
    }

    // ---------- 规则读取 ----------

    private BatchRenameRules BuildRules() => new()
    {
        ReplaceFind = ReplaceFindInput.Text,
        ReplaceWith = ReplaceWithInput.Text,
        ReplaceRegex = ReplaceRegexCheck.IsChecked == true,
        ReplaceCaseSensitive = ReplaceCaseCheck.IsChecked == true,
        SeqTemplate = SeqTemplateInput.Text,
        SeqStart = _seqStart,
        SeqStep = _seqStep,
        SeqDigits = _seqDigits,
        SeqPad = SeqPadCheck.IsChecked == true,
        AddPrefix = AddPrefixInput.Text,
        AddSuffix = AddSuffixInput.Text,
        AddByPos = AddByPosCheck.IsChecked == true,
        AddPos = _addPos,
        AddPosText = AddPosTextInput.Text,
        DelKeyword = DelKeywordInput.Text,
        DelByPos = DelByPosCheck.IsChecked == true,
        DelPos = _delPos,
        DelCount = _delCount,
        ClearAfter = ClearAfterCheck.IsChecked == true,
        Overwrite = OverwriteCheck.IsChecked == true,
    };

    // ---------- 页签 ----------

    private static string TabTitle(string id) => id switch
    {
        BatchRenameEvaluator.TabReplace => "替换",
        BatchRenameEvaluator.TabSeq => "序号",
        BatchRenameEvaluator.TabAdd => "添加",
        _ => "删除",
    };

    private void RenderTabs()
    {
        _tabTitles.Clear();
        TabBar.Children.Clear();
        foreach (var id in _tabOrder)
        {
            var on = _tabEnabled[id];
            var box = new CheckBox
            {
                IsChecked = on,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
                Tag = id,
            };
            box.Click += OnTabEnabledClick;
            var title = new TextBlock
            {
                Text = TabTitle(id),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = on ? Brushes.Black : TabOffBrush,
            };
            _tabTitles[id] = title;
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(box);
            content.Children.Add(title);
            var border = new Border
            {
                Child = content,
                Background = id == _activeTab ? Brushes.White : TabInactiveBrush,
                BorderBrush = TabBorderBrush,
                BorderThickness = new Thickness(1, 1, 1, 0),
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 6, 2, 0),
                Tag = id,
                Cursor = Cursors.Hand,
            };
            border.MouseLeftButtonDown += OnTabMouseLeftButtonDown;
            TabBar.Children.Add(border);
        }
    }

    private void UpdateActivePanel()
    {
        ReplacePanel.Visibility = _activeTab == BatchRenameEvaluator.TabReplace ? Visibility.Visible : Visibility.Collapsed;
        SeqPanel.Visibility = _activeTab == BatchRenameEvaluator.TabSeq ? Visibility.Visible : Visibility.Collapsed;
        AddPanel.Visibility = _activeTab == BatchRenameEvaluator.TabAdd ? Visibility.Visible : Visibility.Collapsed;
        DelPanel.Visibility = _activeTab == BatchRenameEvaluator.TabDelete ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnTabEnabledClick(object sender, RoutedEventArgs e)
    {
        if (_suppressRuleEvents || sender is not CheckBox box || box.Tag is not string id || !_tabEnabled.ContainsKey(id))
            return;
        _tabEnabled[id] = box.IsChecked == true;
        if (_tabTitles.TryGetValue(id, out var title))
            title.Foreground = _tabEnabled[id] ? Brushes.Black : TabOffBrush;
        ResetExecutedMark();
        RefreshView();
    }

    // 页签按下：不在复选框上时准备拖动或切换当前页；真正切换放到松手且未拖动时，避免拖动误切换
    private void OnTabMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_executing || sender is not Border border || border.Tag is not string id)
            return;
        if (FindAncestor<CheckBox>(e.OriginalSource as DependencyObject) != null)
            return;
        _dragTabId = id;
        _dragBorder = border;
        _dragStart = e.GetPosition(TabBar);
        _draggingTab = false;
        TabBar.CaptureMouse();
        e.Handled = true;
    }

    private void OnTabBarMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragTabId == null || _draggingTab || e.LeftButton != MouseButtonState.Pressed)
            return;
        var pos = e.GetPosition(TabBar);
        if (Math.Abs(pos.X - _dragStart.X) > SystemParameters.MinimumHorizontalDragDistance
            || Math.Abs(pos.Y - _dragStart.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            _draggingTab = true;
            _dragBorder.Opacity = 0.4;
        }
    }

    private void OnTabBarMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragTabId == null)
            return;
        var id = _dragTabId;
        var dragged = _draggingTab;
        ResetTabDrag();
        TabBar.ReleaseMouseCapture();
        if (dragged)
        {
            // 按松手位置在所有页签的中心点中找到插入下标，再把页签移到该处
            var x = e.GetPosition(TabBar).X;
            var insertAt = TabBar.Children.Count;
            for (var i = 0; i < TabBar.Children.Count; i++)
            {
                if (TabBar.Children[i] is not FrameworkElement element)
                    continue;
                var left = element.TranslatePoint(new Point(0, 0), TabBar).X;
                if (x < left + element.ActualWidth / 2)
                {
                    insertAt = i;
                    break;
                }
            }
            var from = _tabOrder.IndexOf(id);
            _tabOrder.RemoveAt(from);
            if (insertAt > from)
                insertAt--;
            _tabOrder.Insert(Math.Clamp(insertAt, 0, _tabOrder.Count), id);
            RenderTabs();
            ResetExecutedMark();
            RefreshView();
        }
        else if (_activeTab != id)
        {
            _activeTab = id;
            RenderTabs();
            UpdateActivePanel();
        }
        e.Handled = true;
    }

    private void OnTabBarLostMouseCapture(object sender, MouseEventArgs e) => ResetTabDrag();

    private void ResetTabDrag()
    {
        if (_dragBorder != null)
            _dragBorder.Opacity = 1;
        _dragTabId = null;
        _dragBorder = null;
        _draggingTab = false;
    }

    private static T FindAncestor<T>(DependencyObject node) where T : DependencyObject
    {
        while (node != null)
        {
            if (node is T match)
                return match;
            node = node is Visual || node is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    // ---------- 序号页预设 ----------

    private void OnAddPreset(object sender, RoutedEventArgs e)
    {
        var template = SeqTemplateInput.Text;
        if (template.Length == 0)
            return;
        _presets.RemoveAll(x => x == template);
        _presets.Insert(0, template);
        if (SeqPresetPopup.IsOpen)
            BuildPresetList();
    }

    private void OnTogglePresetPopup(object sender, RoutedEventArgs e)
    {
        if (SeqPresetPopup.IsOpen)
        {
            SeqPresetPopup.IsOpen = false;
            return;
        }
        BuildPresetList();
        SeqPresetPopup.IsOpen = true;
    }

    private void BuildPresetList()
    {
        SeqPresetList.Children.Clear();
        if (_presets.Count == 0)
        {
            SeqPresetList.Children.Add(new TextBlock
            {
                Text = "（无预设）",
                Foreground = TabOffBrush,
                Margin = new Thickness(12, 4, 12, 4),
            });
            return;
        }
        foreach (var preset in _presets)
        {
            var template = preset;
            var button = new Button
            {
                Content = template,
                Style = (Style)FindResource("PresetItemButton"),
                Tag = template,
            };
            button.Click += OnPresetPick;
            button.MouseRightButtonUp += (s, args) =>
            {
                args.Handled = true;
                var menu = new ContextMenu();
                var item = new MenuItem { Header = "删除此预设" };
                item.Click += (s2, e2) => DeletePreset(template);
                menu.Items.Add(item);
                menu.PlacementTarget = button;
                menu.IsOpen = true;
            };
            SeqPresetList.Children.Add(button);
        }
    }

    private void OnPresetPick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string template })
            return;
        SeqTemplateInput.Text = template;
        SeqPresetPopup.IsOpen = false;
        // 模板没变时不会触发 TextChanged，这里统一重置执行标记并刷新
        ResetExecutedMark();
        RefreshView();
    }

    private void DeletePreset(string template)
    {
        _presets.RemoveAll(x => x == template);
        if (SeqPresetPopup.IsOpen)
            BuildPresetList();
    }

    private void ClosePresetPopup()
    {
        if (SeqPresetPopup != null)
            SeqPresetPopup.IsOpen = false;
    }

    // 点窗口别处收起预设下拉（点预设按钮本身时交给点击切换）
    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (SeqPresetPopup != null && SeqPresetPopup.IsOpen && !SeqPresetButton.IsMouseOver)
            SeqPresetPopup.IsOpen = false;
    }

    // ---------- 规则与选项事件 ----------

    private void OnRuleChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressRuleEvents)
            return;
        ResetExecutedMark();
        RefreshView();
    }

    private void OnOptionChanged(object sender, RoutedEventArgs e) => OnRuleChanged(sender, e);

    private void OnSeqStartChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressRuleEvents)
            return;
        if (int.TryParse(SeqStartInput.Text, out var value))
            _seqStart = Math.Max(0, value);
        ResetExecutedMark();
        RefreshView();
    }

    private void OnSeqStartLostFocus(object sender, RoutedEventArgs e) => SeqStartInput.Text = _seqStart.ToString();

    private void OnSeqStepChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressRuleEvents)
            return;
        if (int.TryParse(SeqStepInput.Text, out var value))
            _seqStep = Math.Max(1, value);
        ResetExecutedMark();
        RefreshView();
    }

    private void OnSeqStepLostFocus(object sender, RoutedEventArgs e) => SeqStepInput.Text = _seqStep.ToString();

    private void OnSeqDigitsChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressRuleEvents)
            return;
        if (int.TryParse(SeqDigitsInput.Text, out var value))
            _seqDigits = Math.Clamp(value, 1, 9);
        ResetExecutedMark();
        RefreshView();
    }

    private void OnSeqDigitsLostFocus(object sender, RoutedEventArgs e) => SeqDigitsInput.Text = _seqDigits.ToString();

    private void OnAddPosChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressRuleEvents)
            return;
        if (int.TryParse(AddPosInput.Text, out var value))
            _addPos = Math.Max(0, value);
        ResetExecutedMark();
        RefreshView();
    }

    private void OnAddPosLostFocus(object sender, RoutedEventArgs e) => AddPosInput.Text = _addPos.ToString();

    private void OnDelPosChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressRuleEvents)
            return;
        if (int.TryParse(DelPosInput.Text, out var value))
            _delPos = Math.Max(1, value);
        ResetExecutedMark();
        RefreshView();
    }

    private void OnDelPosLostFocus(object sender, RoutedEventArgs e) => DelPosInput.Text = _delPos.ToString();

    private void OnDelCountChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressRuleEvents)
            return;
        if (int.TryParse(DelCountInput.Text, out var value))
            _delCount = Math.Max(0, value);
        ResetExecutedMark();
        RefreshView();
    }

    private void OnDelCountLostFocus(object sender, RoutedEventArgs e) => DelCountInput.Text = _delCount.ToString();

    // ---------- 文件列表与预览 ----------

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
                var name = Path.GetFileName(file);
                _items.Add(new BatchRenameItem
                {
                    FullPath = file,
                    Name = name,
                    Directory = Path.GetDirectoryName(file) ?? "",
                    LastNewName = name,
                });
                added++;
            }
        }
        ResetExecutedMark();
        RefreshView();
        SetStatus(added > 0 ? $"已添加 {added} 个文件" : "所选文件已在列表中，未重复添加", StatusKind.Info);
    }

    private void RefreshView()
    {
        var sorted = _sortAscending
            ? _items.OrderBy(SortKey(), NaturalStringComparer.Instance).ToList()
            : _items.OrderByDescending(SortKey(), NaturalStringComparer.Instance).ToList();

        var inputs = sorted.Select(x => new BatchRenameInput { Name = x.Name, Directory = x.Directory }).ToList();
        var previews = BatchRenameEvaluator.Compute(inputs, _tabOrder, _tabEnabled, BuildRules());

        var rows = new List<BatchRenameRow>(sorted.Count);
        for (var i = 0; i < sorted.Count; i++)
        {
            var item = sorted[i];
            var preview = previews[i];
            item.LastNewName = preview.NewName;
            rows.Add(new BatchRenameRow
            {
                Item = item,
                Name = item.Name,
                NewName = preview.NewName,
                Directory = item.Directory,
                Error = preview.Error,
                Executed = _justExecuted && _executedItems.Contains(item),
            });
        }
        _rows = rows;
        FileList.ItemsSource = rows;
        EmptyHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateInteraction();
    }

    private Func<BatchRenameItem, string> SortKey() => _sortColumn switch
    {
        SortColumn.NewName => x => x.LastNewName,
        SortColumn.Path => x => x.FullPath,
        _ => x => x.Name,
    };

    private void UpdateInteraction()
    {
        AddButton.IsEnabled = !_executing;
        ClearButton.IsEnabled = !_executing;
        UndoButton.IsEnabled = !_executing && _undo != null;
        ExecuteButton.IsEnabled = !_executing && _items.Count > 0;
        ClearAfterCheck.IsEnabled = !_executing;
        OverwriteCheck.IsEnabled = !_executing;
        TabBar.IsEnabled = !_executing;
        RulePanelsRoot.IsEnabled = !_executing;
        HeaderBar.IsEnabled = !_executing;
    }

    private void ResetExecutedMark()
    {
        _justExecuted = false;
        _executedItems.Clear();
    }

    private void UpdateSortHeaders()
    {
        NameHeader.Content = "名称" + SortMark(SortColumn.Name);
        NewNameHeader.Content = "新名称" + SortMark(SortColumn.NewName);
        PathHeader.Content = "路径" + SortMark(SortColumn.Path);
    }

    private string SortMark(SortColumn column)
        => _sortColumn == column ? (_sortAscending ? " ▲" : " ▼") : "";

    private void SetStatus(string text, StatusKind kind)
    {
        StatusText.Text = text;
        switch (kind)
        {
            case StatusKind.Success:
                StatusBar.Background = StatusSuccessBackground;
                StatusText.Foreground = StatusSuccessForeground;
                break;
            case StatusKind.Error:
                StatusBar.Background = StatusErrorBackground;
                StatusText.Foreground = StatusErrorForeground;
                break;
            default:
                StatusBar.Background = StatusInfoBackground;
                StatusText.Foreground = StatusInfoForeground;
                break;
        }
    }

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
        ResetExecutedMark();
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
        ResetExecutedMark();
        RefreshView();
        SetStatus("已清空文件列表", StatusKind.Info);
    }

    // ---------- 执行与撤销 ----------

    private void OnExecute(object sender, RoutedEventArgs e)
    {
        if (_executing)
            return;
        RefreshView();
        var badCount = _rows.Count(r => r.HasError);
        if (badCount > 0)
        {
            SetStatus($"有 {badCount} 行不合格，整批禁止执行", StatusKind.Error);
            return;
        }
        // 只处理新名称与原名不同的行；全部相同则不改任何文件
        var changes = _rows.Where(r => !string.Equals(r.NewName, r.Name, StringComparison.Ordinal)).ToList();
        if (changes.Count == 0)
        {
            SetStatus("没有文件会被改名（新名称与原名称相同）", StatusKind.Info);
            return;
        }

        var rules = BuildRules();
        var clearAfter = rules.ClearAfter;
        var overwrite = rules.Overwrite;
        var undoEntries = new List<UndoEntry>();
        var executed = new HashSet<BatchRenameItem>();
        var ok = 0;
        var fail = 0;
        var overwritten = 0;

        SetBusy(true);
        try
        {
            foreach (var row in changes)
            {
                var item = row.Item;
                var oldName = item.Name;
                var newName = row.NewName;
                var directory = item.Directory;
                var oldFull = item.FullPath;
                var newFull = Path.Combine(directory, newName);
                var recycled = false;
                try
                {
                    if (string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
                    {
                        // 仅大小写不同：先改同目录临时名，再改目标名
                        MoveCaseOnly(oldFull, newFull, directory);
                    }
                    else
                    {
                        var targetExtended = BatchRenamePath.ToExtended(newFull);
                        if (overwrite && File.Exists(targetExtended))
                        {
                            BatchRenameRecycle.RecycleFile(newFull);
                            recycled = true;
                        }
                        File.Move(BatchRenamePath.ToExtended(oldFull), targetExtended);
                    }
                    _paths.Remove(oldFull);
                    _paths.Add(newFull);
                    item.Name = newName;
                    item.FullPath = newFull;
                    item.LastNewName = newName;
                    executed.Add(item);
                    undoEntries.Add(new UndoEntry { Directory = directory, OldName = oldName, NewName = newName });
                    ok++;
                    if (recycled)
                        overwritten++;
                }
                catch (Exception)
                {
                    // 单个文件失败不影响其余文件继续执行
                    fail++;
                }
            }

            // 再次执行后旧记录作废：只保留本次成功改名的映射
            _undo = undoEntries.Count > 0 ? undoEntries : null;
            if (clearAfter)
            {
                _items.Clear();
                _paths.Clear();
            }
            ResetExecutedMark();
            _justExecuted = true;
            foreach (var item in executed)
                _executedItems.Add(item);
        }
        finally
        {
            SetBusy(false);
        }

        RefreshView();
        var message = $"执行完成：成功 {ok} 个，失败 {fail} 个";
        if (overwritten > 0)
            message += $"；已覆盖 {overwritten} 个（同名文件移入回收站）";
        if (clearAfter)
            message += "；已清空文件列表";
        SetStatus(message, fail > 0 ? StatusKind.Error : StatusKind.Success);
    }

    private void OnUndo(object sender, RoutedEventArgs e)
    {
        if (_executing || _undo == null)
            return;
        var entries = _undo;
        var ok = 0;
        var fail = 0;

        SetBusy(true);
        try
        {
            foreach (var entry in entries)
            {
                var currentFull = Path.Combine(entry.Directory, entry.NewName);
                var targetFull = Path.Combine(entry.Directory, entry.OldName);
                try
                {
                    if (string.Equals(entry.NewName, entry.OldName, StringComparison.OrdinalIgnoreCase))
                        MoveCaseOnly(currentFull, targetFull, entry.Directory);
                    else
                        File.Move(BatchRenamePath.ToExtended(currentFull), BatchRenamePath.ToExtended(targetFull));
                    // 列表中仍存在的对应项同步改回原名；列表已清空则保持为空
                    var item = _items.FirstOrDefault(x =>
                        string.Equals(x.Directory, entry.Directory, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(x.Name, entry.NewName, StringComparison.OrdinalIgnoreCase));
                    if (item != null)
                    {
                        _paths.Remove(item.FullPath);
                        item.Name = entry.OldName;
                        item.FullPath = targetFull;
                        item.LastNewName = entry.OldName;
                        _paths.Add(item.FullPath);
                    }
                    ok++;
                }
                catch (Exception)
                {
                    fail++;
                }
            }
            // 撤销后记录作废，按钮禁用
            _undo = null;
            ResetExecutedMark();
        }
        finally
        {
            SetBusy(false);
        }

        RefreshView();
        if (fail == 0)
            SetStatus($"已撤销上一批重命名（{ok} 个文件），名称恢复为原名", StatusKind.Success);
        else
            SetStatus($"已撤销：成功 {ok} 个，失败 {fail} 个", StatusKind.Error);
    }

    private void SetBusy(bool busy)
    {
        _executing = busy;
        if (busy)
            ClosePresetPopup();
        UpdateInteraction();
    }

    // 仅大小写不同的改名：先改同目录临时名，再改目标名，两步完成
    private static void MoveCaseOnly(string oldFull, string newFull, string directory)
    {
        var tempFull = Path.Combine(directory, "~br_" + Guid.NewGuid().ToString("N") + ".tmp");
        while (File.Exists(BatchRenamePath.ToExtended(tempFull)))
            tempFull = Path.Combine(directory, "~br_" + Guid.NewGuid().ToString("N") + ".tmp");
        var oldExtended = BatchRenamePath.ToExtended(oldFull);
        var tempExtended = BatchRenamePath.ToExtended(tempFull);
        File.Move(oldExtended, tempExtended);
        try
        {
            File.Move(tempExtended, BatchRenamePath.ToExtended(newFull));
        }
        catch
        {
            // 第二步失败时尽量恢复原名，避免留下临时名文件
            try { File.Move(tempExtended, oldExtended); } catch { }
            throw;
        }
    }

    // ---------- 窗口级拖拽 ----------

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
    private void OnDeactivated(object sender, EventArgs e)
    {
        HideDropOverlay();
        ClosePresetPopup();
    }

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

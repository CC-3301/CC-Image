using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using Microsoft.Win32;

namespace ImageUpscaleGui;

// 文件列表的底层一行：名称含扩展名，路径列显示所在目录；执行改名后名称与路径同步更新
public sealed class BatchRenameItem
{
    public string FullPath { get; set; } = "";
    public string Name { get; set; } = "";
    public string Directory { get; set; } = "";
    public bool IsFolder { get; set; }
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

    private static readonly Brush TabInactiveBrush = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEC));
    private static readonly Brush TabBorderBrush = new SolidColorBrush(Color.FromRgb(0xC6, 0xC6, 0xC6));
    private static readonly Brush TabOffBrush = new SolidColorBrush(Color.FromRgb(0x99, 0x99, 0x99));
    private static readonly Brush StatusInfoForeground = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33));
    private static readonly Brush StatusSuccessForeground = new SolidColorBrush(Color.FromRgb(0x1B, 0x5E, 0x20));
    private static readonly Brush StatusErrorForeground = new SolidColorBrush(Color.FromRgb(0xB7, 0x1C, 0x1C));
    private static readonly Brush SortArrowBrush = new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A));

    private readonly List<BatchRenameItem> _items = new();

    // 按完整路径去重（Windows 大小写不敏感）
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);

    // 页签顺序、启用勾选与当前页
    private readonly List<string> _tabOrder = new();
    private readonly Dictionary<string, bool> _tabEnabled = new(StringComparer.Ordinal)
    {
        [BatchRenameEvaluator.TabWhole] = false,
        [BatchRenameEvaluator.TabReplace] = false,
        [BatchRenameEvaluator.TabSeq] = false,
        [BatchRenameEvaluator.TabAdd] = false,
        [BatchRenameEvaluator.TabDelete] = false,
    };
    private readonly Dictionary<string, TextBlock> _tabTitles = new(StringComparer.Ordinal);
    private string _activeTab = BatchRenameEvaluator.TabWhole;

    // 整体页两组单选当前值（空串表示留空）
    private string _wholeName = "";
    private string _wholeExt = "";

    // 页签拖动：按住页签实时跟随指针，越线时相邻页签缓动让位
    private string _dragTabId;
    private Border _dragBorder;
    private Point _dragStart;
    private bool _draggingTab;
    private int _dragFrom;
    private int _dragTo;
    private double _dragGrabOffset;
    private double _dragLayoutLeft;
    private double _dragStep;
    private List<FrameworkElement> _dragTabs;
    private double[] _dragCenters;
    private TranslateTransform _dragTransform;

    // 批量重命名规则的唯一持有对象：界面改动同步进它，关闭时整块落盘
    private BatchRenameRules _rules = new();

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

    private BatchRenamePlan _plan = new();
    private bool _suppressRuleEvents = true;
    private bool _executing;

    // 最近一次执行的撤销记录
    private List<BatchRenameUndoEntry> _undo;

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
        _rules = SettingsStore.Load().BatchRename;
        _tabOrder.Clear();
        _tabOrder.AddRange(_rules.TabOrder.Split(','));
        _tabEnabled[BatchRenameEvaluator.TabWhole] = _rules.WholeEnabled;
        _tabEnabled[BatchRenameEvaluator.TabReplace] = _rules.ReplaceEnabled;
        _tabEnabled[BatchRenameEvaluator.TabSeq] = _rules.SeqEnabled;
        _tabEnabled[BatchRenameEvaluator.TabAdd] = _rules.AddEnabled;
        _tabEnabled[BatchRenameEvaluator.TabDelete] = _rules.DeleteEnabled;
        _presets.Clear();
        _presets.AddRange(_rules.SeqPresets);

        _wholeName = _rules.WholeName;
        _wholeExt = _rules.WholeExt;
        WholeNameUpperRadio.IsChecked = _wholeName == BatchRenameEvaluator.WholeUpper;
        WholeNameLowerRadio.IsChecked = _wholeName == BatchRenameEvaluator.WholeLower;
        WholeNameTitleRadio.IsChecked = _wholeName == BatchRenameEvaluator.WholeTitle;
        WholeExtUpperRadio.IsChecked = _wholeExt == BatchRenameEvaluator.WholeUpper;
        WholeExtLowerRadio.IsChecked = _wholeExt == BatchRenameEvaluator.WholeLower;
        WholeExtCustomRadio.IsChecked = _wholeExt == BatchRenameEvaluator.WholeCustom;
        WholeExtCustomInput.Text = _rules.WholeExtCustom;

        ReplaceFindInput.Text = _rules.ReplaceFind;
        ReplaceWithInput.Text = _rules.ReplaceWith;
        ReplaceRegexCheck.IsChecked = _rules.ReplaceRegex;
        ReplaceCaseCheck.IsChecked = _rules.ReplaceCaseSensitive;

        SeqTemplateInput.Text = _rules.SeqTemplate;
        _seqStart = _rules.SeqStart;
        _seqStep = _rules.SeqStep;
        _seqDigits = _rules.SeqDigits;
        SeqStartInput.Text = _seqStart.ToString();
        SeqStepInput.Text = _seqStep.ToString();
        SeqDigitsInput.Text = _seqDigits.ToString();
        SeqPadCheck.IsChecked = _rules.SeqPad;

        AddPrefixInput.Text = _rules.AddPrefix;
        AddSuffixInput.Text = _rules.AddSuffix;
        AddByPosCheck.IsChecked = _rules.AddByPos;
        _addPos = _rules.AddPos;
        AddPosInput.Text = _addPos.ToString();
        AddPosTextInput.Text = _rules.AddPosText;

        DelKeywordInput.Text = _rules.DelKeyword;
        DelByPosCheck.IsChecked = _rules.DelByPos;
        _delPos = _rules.DelPos;
        _delCount = _rules.DelCount;
        DelPosInput.Text = _delPos.ToString();
        DelCountInput.Text = _delCount.ToString();

        ClearAfterCheck.IsChecked = _rules.ClearAfter;
        OverwriteCheck.IsChecked = _rules.Overwrite;
    }

    protected override void OnClosed(EventArgs e)
    {
        ClosePresetPopup();
        var s = SettingsStore.Load();
        var r = BuildRules();
        r.TabOrder = string.Join(",", _tabOrder);
        r.WholeEnabled = _tabEnabled[BatchRenameEvaluator.TabWhole];
        r.ReplaceEnabled = _tabEnabled[BatchRenameEvaluator.TabReplace];
        r.SeqEnabled = _tabEnabled[BatchRenameEvaluator.TabSeq];
        r.AddEnabled = _tabEnabled[BatchRenameEvaluator.TabAdd];
        r.DeleteEnabled = _tabEnabled[BatchRenameEvaluator.TabDelete];
        r.SeqPresets = new List<string>(_presets);
        s.BatchRename = r;
        SettingsStore.Save(s);
        base.OnClosed(e);
    }

    // ---------- 规则读取 ----------

    // 把控件当前值写回唯一规则对象
    private BatchRenameRules BuildRules()
    {
        _rules.WholeName = _wholeName;
        _rules.WholeExt = _wholeExt;
        _rules.WholeExtCustom = WholeExtCustomInput.Text;
        _rules.ReplaceFind = ReplaceFindInput.Text;
        _rules.ReplaceWith = ReplaceWithInput.Text;
        _rules.ReplaceRegex = ReplaceRegexCheck.IsChecked == true;
        _rules.ReplaceCaseSensitive = ReplaceCaseCheck.IsChecked == true;
        _rules.SeqTemplate = SeqTemplateInput.Text;
        _rules.SeqStart = _seqStart;
        _rules.SeqStep = _seqStep;
        _rules.SeqDigits = _seqDigits;
        _rules.SeqPad = SeqPadCheck.IsChecked == true;
        _rules.AddPrefix = AddPrefixInput.Text;
        _rules.AddSuffix = AddSuffixInput.Text;
        _rules.AddByPos = AddByPosCheck.IsChecked == true;
        _rules.AddPos = _addPos;
        _rules.AddPosText = AddPosTextInput.Text;
        _rules.DelKeyword = DelKeywordInput.Text;
        _rules.DelByPos = DelByPosCheck.IsChecked == true;
        _rules.DelPos = _delPos;
        _rules.DelCount = _delCount;
        _rules.ClearAfter = ClearAfterCheck.IsChecked == true;
        _rules.Overwrite = OverwriteCheck.IsChecked == true;
        return _rules;
    }

    // ---------- 页签 ----------

    private static string TabTitle(string id) => id switch
    {
        BatchRenameEvaluator.TabWhole => "整体",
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
                RenderTransform = new TranslateTransform(),
            };
            border.MouseLeftButtonDown += OnTabMouseLeftButtonDown;
            TabBar.Children.Add(border);
        }
    }

    private void UpdateActivePanel()
    {
        WholePanel.Visibility = _activeTab == BatchRenameEvaluator.TabWhole ? Visibility.Visible : Visibility.Collapsed;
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
        if (_dragTabId == null || e.LeftButton != MouseButtonState.Pressed)
            return;
        var pos = e.GetPosition(TabBar);
        if (!_draggingTab)
        {
            if (Math.Abs(pos.X - _dragStart.X) <= SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(pos.Y - _dragStart.Y) <= SystemParameters.MinimumVerticalDragDistance)
                return;
            BeginTabDrag();
        }
        MoveTabDrag(pos.X);
    }

    private void BeginTabDrag()
    {
        _dragFrom = _tabOrder.IndexOf(_dragTabId);
        if (_dragFrom < 0 || _dragBorder == null)
            return;
        _draggingTab = true;
        _dragTo = _dragFrom;
        _dragTabs = TabBar.Children.OfType<FrameworkElement>().ToList();
        _dragCenters = _dragTabs.Select(t =>
        {
            var slot = LayoutInformation.GetLayoutSlot(t);
            return slot.X + slot.Width / 2;
        }).ToArray();
        _dragLayoutLeft = LayoutInformation.GetLayoutSlot(_dragBorder).Left;
        _dragStep = _dragBorder.ActualWidth + _dragBorder.Margin.Left + _dragBorder.Margin.Right;
        _dragGrabOffset = _dragStart.X - _dragLayoutLeft;
        _dragTransform = (TranslateTransform)_dragBorder.RenderTransform;
        _dragBorder.Opacity = 0.92;
        _dragBorder.Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 3, Direction = 270, Opacity = 0.35 };
        Panel.SetZIndex(_dragBorder, 20);
    }

    private void MoveTabDrag(double pointerX)
    {
        if (_dragTransform == null || _dragBorder == null)
            return;
        var desiredLeft = pointerX - _dragGrabOffset;
        _dragTransform.X = desiredLeft - _dragLayoutLeft;

        var visualCenter = desiredLeft + _dragBorder.ActualWidth / 2;
        var newTo = 0;
        for (var i = 0; i < _dragCenters.Length; i++)
        {
            if (i == _dragFrom)
                continue;
            if (visualCenter > _dragCenters[i])
                newTo++;
        }
        if (newTo == _dragTo)
            return;
        _dragTo = newTo;
        ApplyTabShifts();
    }

    // 相邻页签让位：被拖起页签越过的页签按拖动步长平移，其余回位，统一约 0.2s 缓动
    private void ApplyTabShifts()
    {
        if (_dragTabs == null)
            return;
        for (var i = 0; i < _dragTabs.Count; i++)
        {
            if (i == _dragFrom)
                continue;
            var shift = 0.0;
            if (_dragTo > _dragFrom && i > _dragFrom && i <= _dragTo)
                shift = -_dragStep;
            else if (_dragTo < _dragFrom && i >= _dragTo && i < _dragFrom)
                shift = _dragStep;
            if (_dragTabs[i].RenderTransform is TranslateTransform tr)
            {
                tr.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation
                {
                    To = shift,
                    Duration = TimeSpan.FromMilliseconds(200),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                });
            }
        }
    }

    private void OnTabBarMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragTabId == null)
            return;
        var id = _dragTabId;
        var dragged = _draggingTab;
        var from = _dragFrom;
        var to = _dragTo;
        var oldLeft = dragged && _dragBorder?.RenderTransform is TranslateTransform oldTr
            ? LayoutInformation.GetLayoutSlot(_dragBorder).Left + oldTr.X
            : 0;
        ResetTabDrag();
        TabBar.ReleaseMouseCapture();
        if (dragged)
        {
            if (to != from)
            {
                _tabOrder.RemoveAt(from);
                _tabOrder.Insert(Math.Clamp(to, 0, _tabOrder.Count), id);
            }
            RenderTabs();
            RefreshView();
            // 拖起的页签从松手位置滑入最终槽位
            var newBorder = TabBar.Children.OfType<Border>().FirstOrDefault(b => (string)b.Tag == id);
            if (newBorder?.RenderTransform is TranslateTransform newTr)
            {
                TabBar.UpdateLayout();
                var newLeft = LayoutInformation.GetLayoutSlot(newBorder).Left;
                newTr.X = oldLeft - newLeft;
                newTr.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation
                {
                    To = 0,
                    Duration = TimeSpan.FromMilliseconds(200),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                });
            }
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
        if (_dragTabs != null)
        {
            foreach (var tab in _dragTabs)
            {
                if (tab.RenderTransform is TranslateTransform tr)
                {
                    tr.BeginAnimation(TranslateTransform.XProperty, null);
                    tr.X = 0;
                }
            }
            _dragTabs = null;
            _dragCenters = null;
        }
        if (_dragBorder != null)
        {
            _dragBorder.Opacity = 1;
            _dragBorder.Effect = null;
            Panel.SetZIndex(_dragBorder, 0);
        }
        _dragTransform = null;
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
        if (template.Length == 0 || _presets.Contains(template))
            return;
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
        ApplyPreset(template);
    }

    // 左键在预设项上按下即填入模板并收起浮层
    private void OnPresetListPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject ?? e.Source as DependencyObject;
        if (FindAncestor<Button>(source) is { Tag: string template })
        {
            ApplyPreset(template);
            e.Handled = true;
        }
    }

    private void ApplyPreset(string template)
    {
        SeqTemplateInput.Text = template;
        SeqPresetPopup.IsOpen = false;
        // 模板没变时不会触发 TextChanged，这里统一刷新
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
        if (SeqPresetPopup != null && SeqPresetPopup.IsOpen
            && !SeqPresetButton.IsMouseOver && !SeqPresetPopup.IsMouseOver)
            SeqPresetPopup.IsOpen = false;
    }

    // ---------- 规则与选项事件 ----------

    private void OnRuleChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressRuleEvents)
            return;
        RefreshView();
    }

    private void OnOptionChanged(object sender, RoutedEventArgs e) => OnRuleChanged(sender, e);

    // 整体页：点已选中的单选框取消选择，该组回到留空
    private void OnWholeNameClick(object sender, RoutedEventArgs e)
    {
        if (_suppressRuleEvents || sender is not RadioButton radio || radio.Tag is not string value)
            return;
        if (_wholeName == value)
        {
            _wholeName = "";
            WholeNameUpperRadio.IsChecked = false;
            WholeNameLowerRadio.IsChecked = false;
            WholeNameTitleRadio.IsChecked = false;
        }
        else
        {
            _wholeName = value;
            radio.IsChecked = true;
        }
        RefreshView();
    }

    private void OnWholeExtClick(object sender, RoutedEventArgs e)
    {
        if (_suppressRuleEvents || sender is not RadioButton radio || radio.Tag is not string value)
            return;
        if (_wholeExt == value)
        {
            _wholeExt = "";
            WholeExtUpperRadio.IsChecked = false;
            WholeExtLowerRadio.IsChecked = false;
            WholeExtCustomRadio.IsChecked = false;
        }
        else
        {
            _wholeExt = value;
            radio.IsChecked = true;
        }
        RefreshView();
    }

    // 在自定义扩展名输入框键入内容时自动勾选「扩展名改成」
    private void OnWholeExtCustomChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressRuleEvents)
            return;
        _wholeExt = BatchRenameEvaluator.WholeCustom;
        WholeExtCustomRadio.IsChecked = true;
        RefreshView();
    }

    // 数字输入框右侧三角：按步长 1 加减并夹在取值范围内
    private void OnSpinUp(object sender, RoutedEventArgs e) => Spin((sender as FrameworkElement)?.Tag as string, 1);

    private void OnSpinDown(object sender, RoutedEventArgs e) => Spin((sender as FrameworkElement)?.Tag as string, -1);

    private void Spin(string field, int dir)
    {
        if (_suppressRuleEvents || _executing)
            return;
        switch (field)
        {
            case "seqStart":
                _seqStart = StepInt(_seqStart, dir, 0, int.MaxValue);
                SeqStartInput.Text = _seqStart.ToString();
                break;
            case "seqStep":
                _seqStep = StepInt(_seqStep, dir, 1, int.MaxValue);
                SeqStepInput.Text = _seqStep.ToString();
                break;
            case "seqDigits":
                _seqDigits = StepInt(_seqDigits, dir, 1, 9);
                SeqDigitsInput.Text = _seqDigits.ToString();
                break;
            case "addPos":
                _addPos = StepInt(_addPos, dir, 0, int.MaxValue);
                AddPosInput.Text = _addPos.ToString();
                break;
            case "delPos":
                _delPos = StepInt(_delPos, dir, 1, int.MaxValue);
                DelPosInput.Text = _delPos.ToString();
                break;
            case "delCount":
                _delCount = StepInt(_delCount, dir, 0, int.MaxValue);
                DelCountInput.Text = _delCount.ToString();
                break;
            default:
                return;
        }
        RefreshView();
    }

    private static int StepInt(int value, int dir, int min, int max)
        => (int)Math.Clamp((long)value + dir, min, max);

    private void OnSeqStartChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressRuleEvents)
            return;
        if (int.TryParse(SeqStartInput.Text, out var value))
            _seqStart = Math.Max(0, value);
        RefreshView();
    }

    private void OnSeqStartLostFocus(object sender, RoutedEventArgs e) => SeqStartInput.Text = _seqStart.ToString();

    private void OnSeqStepChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressRuleEvents)
            return;
        if (int.TryParse(SeqStepInput.Text, out var value))
            _seqStep = Math.Max(1, value);
        RefreshView();
    }

    private void OnSeqStepLostFocus(object sender, RoutedEventArgs e) => SeqStepInput.Text = _seqStep.ToString();

    private void OnSeqDigitsChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressRuleEvents)
            return;
        if (int.TryParse(SeqDigitsInput.Text, out var value))
            _seqDigits = Math.Clamp(value, 1, 9);
        RefreshView();
    }

    private void OnSeqDigitsLostFocus(object sender, RoutedEventArgs e) => SeqDigitsInput.Text = _seqDigits.ToString();

    private void OnAddPosChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressRuleEvents)
            return;
        if (int.TryParse(AddPosInput.Text, out var value))
            _addPos = Math.Max(0, value);
        RefreshView();
    }

    private void OnAddPosLostFocus(object sender, RoutedEventArgs e) => AddPosInput.Text = _addPos.ToString();

    private void OnDelPosChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressRuleEvents)
            return;
        if (int.TryParse(DelPosInput.Text, out var value))
            _delPos = Math.Max(1, value);
        RefreshView();
    }

    private void OnDelPosLostFocus(object sender, RoutedEventArgs e) => DelPosInput.Text = _delPos.ToString();

    private void OnDelCountChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressRuleEvents)
            return;
        if (int.TryParse(DelCountInput.Text, out var value))
            _delCount = Math.Max(0, value);
        RefreshView();
    }

    private void OnDelCountLostFocus(object sender, RoutedEventArgs e) => DelCountInput.Text = _delCount.ToString();

    // ---------- 文件列表与预览 ----------

    // 加入文件与文件夹本身（文件夹不展开），按完整路径去重
    private void AddPaths(IEnumerable<string> paths)
    {
        var added = 0;
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            var full = BatchRenamePath.TryFullPath(raw);
            if (full == null)
                continue;
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            // 根目录没有可改的名称，忽略
            if (full.Length == 2 && full[1] == ':')
                continue;
            var name = Path.GetFileName(full);
            if (name.Length == 0)
                continue;
            var directory = Path.GetDirectoryName(full) ?? "";
            var canonical = directory.Length > 0 ? Path.Combine(directory, name) : name;
            var extended = BatchRenamePath.ToExtended(canonical);
            var isFolder = Directory.Exists(extended);
            if (!isFolder && !File.Exists(extended))
                continue;
            if (!_paths.Add(canonical))
                continue;
            _items.Add(new BatchRenameItem
            {
                FullPath = canonical,
                Name = name,
                Directory = directory,
                IsFolder = isFolder,
                LastNewName = name,
            });
            added++;
        }
        RefreshView();
        SetStatus(added > 0 ? $"已添加 {added} 项" : "所选项目已在列表中，未重复添加", StatusKind.Info);
    }

    private void RefreshView()
    {
        var sorted = _sortAscending
            ? _items.OrderBy(SortKey(), NaturalStringComparer.Instance).ToList()
            : _items.OrderByDescending(SortKey(), NaturalStringComparer.Instance).ToList();

        var inputs = sorted.Select(x => new BatchRenameInput
        {
            Name = x.Name,
            Directory = x.Directory,
            IsFolder = x.IsFolder,
        }).ToList();
        _plan = BatchRenameEvaluator.BuildPlan(inputs, _tabOrder, _tabEnabled, BuildRules());

        var rows = new List<BatchRenameRow>(sorted.Count);
        for (var i = 0; i < sorted.Count; i++)
        {
            var item = sorted[i];
            var step = _plan.Steps[i];
            item.LastNewName = step.NewName;
            rows.Add(new BatchRenameRow
            {
                Item = item,
                Name = item.Name,
                NewName = step.NewName,
                Directory = item.Directory,
                Error = step.Error,
            });
        }
        FileList.ItemsSource = rows;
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

    private void UpdateSortHeaders()
    {
        NameHeader.Content = BuildHeaderContent("名称", SortColumn.Name);
        NewNameHeader.Content = BuildHeaderContent("新名称", SortColumn.NewName);
        PathHeader.Content = BuildHeaderContent("路径", SortColumn.Path);
    }

    // 列头文字 + 灰色排序箭头（升序 ▲ / 降序 ▼）
    private object BuildHeaderContent(string label, SortColumn column)
    {
        if (_sortColumn != column)
            return label;
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(new TextBlock
        {
            Text = _sortAscending ? "▲" : "▼",
            Foreground = SortArrowBrush,
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3, 0, 0, 0)
        });
        return panel;
    }

    private void SetStatus(string text, StatusKind kind)
    {
        StatusText.Text = text;
        switch (kind)
        {
            case StatusKind.Success:
                StatusText.Foreground = StatusSuccessForeground;
                StatusDot.Foreground = StatusSuccessForeground;
                break;
            case StatusKind.Error:
                StatusText.Foreground = StatusErrorForeground;
                StatusDot.Foreground = StatusErrorForeground;
                break;
            default:
                StatusText.Foreground = StatusInfoForeground;
                StatusDot.Foreground = StatusSuccessForeground;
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
        RefreshView();
        UpdateSortHeaders();
    }

    private void OnSortByName(object sender, RoutedEventArgs e) => ToggleSort(SortColumn.Name);

    private void OnSortByNewName(object sender, RoutedEventArgs e) => ToggleSort(SortColumn.NewName);

    private void OnSortByPath(object sender, RoutedEventArgs e) => ToggleSort(SortColumn.Path);

    // 「添加」弹出菜单，再按所选调用系统文件选择框或系统文件夹选择框
    private void OnAdd(object sender, RoutedEventArgs e)
    {
        if (AddButton.ContextMenu == null)
            return;
        AddButton.ContextMenu.PlacementTarget = AddButton;
        AddButton.ContextMenu.Placement = PlacementMode.Bottom;
        AddButton.ContextMenu.IsOpen = true;
    }

    private void OnAddFiles(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "添加文件",
            Multiselect = true,
            Filter = "所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) == true)
            AddPaths(dlg.FileNames);
    }

    private void OnAddFolder(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "添加文件夹" };
        if (dlg.ShowDialog(this) == true)
            AddPaths(new[] { dlg.FolderName });
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        _items.Clear();
        _paths.Clear();
        RefreshView();
        SetStatus("已清空文件列表", StatusKind.Info);
    }

    // 选中一行后按 Delete 移出列表；执行中由 _executing 守卫，避免与改名操作交叉
    private void OnFileListKeyDown(object sender, KeyEventArgs e)
    {
        if (_executing || e.Key != Key.Delete || FileList.SelectedItem is not BatchRenameRow row)
            return;
        _items.Remove(row.Item);
        _paths.Remove(row.Item.FullPath);
        RefreshView();
        e.Handled = true;
    }

    // ---------- 执行与撤销 ----------

    private void OnExecute(object sender, RoutedEventArgs e)
    {
        if (_executing)
            return;
        RefreshView();
        var plan = _plan;
        var badCount = plan.Steps.Count(s => s.Error != null);
        if (badCount > 0)
        {
            SetStatus($"有 {badCount} 行不合格，整批禁止执行", StatusKind.Error);
            return;
        }
        // 计划里只处理有改名处置的行；全部不改则不改任何文件
        if (!plan.Steps.Any(s => s.Action != BatchRenameAction.None))
        {
            SetStatus("没有项目会被改名（新名称与原名称相同）", StatusKind.Info);
            return;
        }

        var clearAfter = BuildRules().ClearAfter;
        var result = new BatchRenameExecutionResult();

        SetBusy(true);
        try
        {
            result = BatchRenameExecutor.Execute(plan);
            foreach (var entry in result.UndoEntries)
            {
                // 列表中仍存在的对应项同步改为新名
                var oldFull = Path.Combine(entry.Directory, entry.OldName);
                var newFull = Path.Combine(entry.Directory, entry.NewName);
                _paths.Remove(oldFull);
                _paths.Add(newFull);
                var item = _items.FirstOrDefault(x =>
                    string.Equals(x.Directory, entry.Directory, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(x.Name, entry.OldName, StringComparison.OrdinalIgnoreCase));
                if (item != null)
                {
                    item.Name = entry.NewName;
                    item.FullPath = newFull;
                    item.LastNewName = entry.NewName;
                }
            }
            // 再次执行后旧记录作废：只保留本次成功改名的映射
            _undo = result.UndoEntries.Count > 0 ? result.UndoEntries : null;
            if (clearAfter)
            {
                _items.Clear();
                _paths.Clear();
            }
        }
        finally
        {
            SetBusy(false);
        }

        RefreshView();
        var message = $"执行完成：成功 {result.Succeeded} 个，失败 {result.Failed} 个";
        if (result.Overwritten > 0)
            message += $"；已覆盖 {result.Overwritten} 个（同名文件移入回收站）";
        if (clearAfter)
            message += "；已清空文件列表";
        SetStatus(message, result.Failed > 0 ? StatusKind.Error : StatusKind.Success);
        // 执行完成提示音：全部成功播成功提示音，有失败播警示音
        if (result.Failed == 0)
            SystemSounds.Asterisk.Play();
        else
            SystemSounds.Exclamation.Play();
    }

    private void OnUndo(object sender, RoutedEventArgs e)
    {
        if (_executing || _undo == null)
            return;
        var entries = _undo;
        var result = new BatchRenameUndoResult();

        SetBusy(true);
        try
        {
            result = BatchRenameExecutor.Undo(entries);
            foreach (var entry in result.Reverted)
            {
                // 列表中仍存在的对应项同步改回原名；列表已清空则保持为空
                var targetFull = Path.Combine(entry.Directory, entry.OldName);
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
            }
            // 撤销后记录作废，按钮禁用
            _undo = null;
        }
        finally
        {
            SetBusy(false);
        }

        RefreshView();
        if (result.Failed == 0)
            SetStatus($"已撤销上一批重命名（{result.Succeeded} 项），名称恢复为原名", StatusKind.Success);
        else
            SetStatus($"已撤销：成功 {result.Succeeded} 个，失败 {result.Failed} 个", StatusKind.Error);
    }

    private void SetBusy(bool busy)
    {
        _executing = busy;
        if (busy)
            ClosePresetPopup();
        UpdateInteraction();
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

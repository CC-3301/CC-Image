using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.ComponentModel;
using Microsoft.Win32;

namespace CcImageGui;

// 输入列表的一项：一个文件或一个文件夹（文件夹不展开，内部由引擎递归处理）
public class InputItem
{
    public string Path { get; set; } = "";
    public bool IsFolder { get; set; }
    public string KindLabel => IsFolder ? "文件夹" : "文件";
}

public partial class MainWindow : Window
{
    private string _modelsDir;
    private List<ModelEntry> _models = new();
    // 运行态由 _running 与开始/取消按钮的禁用状态共同守卫（引擎在进程内同步跑，没有可等待的 Process 对象）

    // 滑条 ↔ 输入框同步的重入保护
    private int _quality = 90;

    // 降噪下拉项 ↔ 引擎档位的登记表（自动 = -1），与 DenoiseBox.Items 一一对应
    // （下拉项按模型能力动态增删，缺档位的模型上“序号”不再等于“档位”）
    private readonly List<int> _denoiseLevels = new();

    // 降噪档位记忆（内存态，退出时随 OnClosing 一次性落盘）；
    // 程序化设置 SelectedIndex（恢复记忆/回退默认）由 _suppressDenoiseWrite 拦住，不写回记忆
    private readonly DenoiseMemory _denoiseMemory = new();
    private bool _suppressDenoiseWrite;

    // 降采样滤镜的 token ↔ 标签表已移到 SettingsStore（单一定义来源）——
    // 原先定义在此处、由 SettingsStore 反向引用 MainWindow，依赖方向是颠倒的

    // 添加后缀四态的用户选择（引擎 token：both/folder/file/none）。setting.ini 键 LastAddSuffix，
    // 旧值 1/0 在读取时迁移成 both/none；默认值引用 SettingsStore.DefaultAddSuffixToken（单一定义来源）。
    // 本控件对文件与文件夹输入都生效且**永不灰置**：输入框内容不影响它，程序化设值只剩构造函数里
    // 的记忆值恢复一处，因此没有抑制标志
    private string _addSuffix = SettingsStore.DefaultAddSuffixToken;
    // 删除输入文件开关的用户选择（true = 开）。setting.ini 键 LastDeleteInput。
    // 语义：产物写盘成功后删掉源文件；产物与输入同路径（原地覆盖）时引擎侧跳过删除
    private bool _deleteInput = SettingsStore.DefaultDeleteInput;
    // 序列化重命名开关的用户选择（true = 开）。setting.ini 键 LastSeqRename，缺键/非法值回退「关」。
    // 语义：产物名主干换成按现有文件名自然序发的 001/002/…，源文件名不变
    private bool _sequenceRename = SettingsStore.DefaultSequenceRename;
    // 格式转换：勾选状态与设置窗口各项共用一个设置对象（构造函数读定，退出时整块写回）
    private FormatConvertSettings _convertSettings = new();
    // 任务运行中：禁止改输入列表与拖入，开始与取消互斥
    private bool _running;
    // 引擎调用适配器：窗口只经它调引擎，测试可注入假适配器
    private readonly IEngineAdapter _engine = EngineDllAdapter.Instance;
    // 当前这一批的引擎任务编排；取消请求经它转给引擎
    private EngineRunner _runner;
    // 批量重命名执行中：与开始处理 / 取消 / 输入列表增删改和拖入互斥
    private bool _renaming;
    // 输入是否被锁定：超分 / 转换任务运行中或批量重命名执行中
    private bool InputLocked => _running || _renaming;
    // 拖拽遮罩兜底计时：拖到其它窗口标题栏等非客户区时收不到 DragLeave，定期检查光标是否已离开主窗口
    private readonly DispatcherTimer _dropOverlayGuard = new() { Interval = TimeSpan.FromMilliseconds(80) };
    // 中栏 / 右栏目标宽度（像素）：窗口变窄时按可用宽度临时压缩这两栏显示，变宽后恢复；拖动分隔条时更新
    private double _inputPreferred;
    private double _renamePreferred;

    public MainWindow()
    {
        InitializeComponent();
        _inputPreferred = InputColumn.Width.Value;
        _renamePreferred = RenameColumn.Width.Value;
        _dropOverlayGuard.Tick += OnDropOverlayGuardTick;
        // 标题带版本号（唯一来源 csproj <Version>，发版只改一处）
        var ver = typeof(MainWindow).Assembly.GetName().Version;
        Title = $"CC-Image v{ver?.ToString(3) ?? "?"}";
        // 窗口/任务栏图标（exe 文件图标见 csproj ApplicationIcon，同一资源）
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/assets/app.ico", UriKind.Absolute));
        // 几何恢复必须在显示之前（Loaded 时窗口已渲染，先闪默认位再跳走）；
        // 引擎定位与其余设置恢复仍在 OnLoaded
        // 降采样下拉（与模型无关的固定档位表）
        foreach (var label in SettingsStore.DownFilterLabels)
            DownFilterBox.Items.Add(label);
        // 输出格式下拉（JPG / PNG / WebP / 与输入格式相同）—— 项与 token 同一份表，
        // 不再在 XAML 里写死 ComboBoxItem（否则「界面文案 → 引擎 token」得再拍一次映射）
        foreach (var label in SettingsStore.OutputFormatLabels)
            FormatBox.Items.Add(label);
        // 添加后缀四态（项由 SettingsStore.AddSuffixLabels 单一来源填充；与模型无关，
        // 故记忆值在构造函数这里读就定下来 —— OnLoaded/RestoreSettings 在 models 缺失时会早退，
        // 若只在那里赋值，“关闭时写回”会拿初值把用户存的值抹成默认）
        foreach (var label in SettingsStore.AddSuffixLabels)
            AddSuffixBox.Items.Add(label);
        foreach (var label in SettingsStore.SwitchLabels)
        {
            DeleteInputBox.Items.Add(label); // 删除输入文件开关的项仍走开/关表
            SequenceRenameBox.Items.Add(label);
        }
        var s = SettingsStore.Load();
        // 降采样滤镜的记忆值同样在此读定（理由同上：RestoreSettings 在 models 缺失/
        // 清单为空时早退，只在那里赋值会让 OnClosing 拿初值 Lanczos 把用户存的 Box 抹掉）
        var dfIdx = Array.IndexOf(SettingsStore.DownFilterTokens, s.DownFilter);
        DownFilterBox.SelectedIndex = dfIdx >= 0 ? dfIdx : SettingsStore.DefaultDownFilterIndex;
        _addSuffix = s.AddSuffix;
        // 恢复记忆值（SelectedIndex 触发的 SelectionChanged 写回的就是刚读出的值）
        AddSuffixBox.SelectedIndex = SettingsStore.AddSuffixIndexFrom(_addSuffix);
        // 删除输入文件开关同理（与模型无关 + OnClosing 无条件写回）
        _deleteInput = s.DeleteInput;
        DeleteInputBox.SelectedIndex = SettingsStore.SwitchIndexFrom(_deleteInput);
        // 序列化重命名开关同理
        _sequenceRename = s.SequenceRename;
        SequenceRenameBox.SelectedIndex = SettingsStore.SwitchIndexFrom(_sequenceRename);
        // 输出格式的记忆值在构造函数读定（与 DownFilter / AddSuffix / Denoise 同款）——
        // 本控件在 OnClosing 是无条件写回，而 RestoreSettings 在 models 缺失/清单为空时早退，
        // 只在那里赋值会让「关窗写回」拿 -1（未选中）或初值把用户存的 png/webp/same 抹成 jpg
        FormatBox.SelectedIndex = SettingsStore.OutputFormatIndexFrom(s.OutputExt);
        // 格式转换设置与勾选状态同理在构造函数读定（OnClosing 无条件写回）
        _convertSettings = s.Convert;
        ConvertOnlyCheck.IsChecked = _convertSettings.ConvertOnly;
        ApplyConvertOnlyState();
        // 降噪记忆初值：与后缀开关同理（RestoreSettings 在 models 缺失时早退，
        // 若只在那里读，退出时写回会拿初值把用户存的档位抹成默认）
        _denoiseMemory.LoadFrom(s);
        RestoreWindowBounds(s);
        // 右栏批量重命名面板：共享输入列表读写与改名 / 撤销后的路径回写
        RenamePanel.Attach(GetInputItems, OnRenameApplied, OnUndoApplied, ClearInputsForRename, RemoveInputAt);
        RenamePanel.ExecutingChanged += OnRenameExecutingChanged;
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 引擎为进程内 ci_engine.dll；models 目录由 GUI 定位（单一定义来源），显式传参
        if (!LocateModels(out _modelsDir))
        {
            Log("错误：未找到 models 目录（应与 CC-Image.exe 同目录，开发布局在仓库根）");
            StartButton.IsEnabled = false;
            return;
        }

        _models = _engine.ListModels(_modelsDir);
        if (_models.Count == 0)
        {
            Log("错误：models/manifest.conf 解析失败或为空");
            StartButton.IsEnabled = false;
            return;
        }

        // 显示名 A-Z 排序（不区分大小写），清单顺序不影响展示
        _models.Sort((a, b) => string.Compare(a.Display, b.Display, StringComparison.OrdinalIgnoreCase));
        // 无模型（仅插值缩放）：GUI 固定项，不来自 manifest；置顶显示
        var modelCount = _models.Count;
        _models.Insert(0, new ModelEntry { Id = "none", Display = "无（仅插值缩放）", Scales = new List<int> { 2, 3, 4 }, DenoiseLevels = new List<int> { 0 } });
        foreach (var m in _models)
            ModelBox.Items.Add(m.Display);

        // 恢复上次设置（先选模型触发能力钳制，再恢复其余项）
        var s = SettingsStore.Load();
        var modelIdx = _models.FindIndex(m => m.Id == s.ModelId);
        ModelBox.SelectedIndex = modelIdx >= 0 ? modelIdx : 0;
        RestoreSettings(s);
        // 窗口几何已改在构造函数显示前恢复，此处不再重复

        // 启动完成后日志只此一条；文案不带「引擎」二字，勿再「补齐」
        Log($"就绪，已加载 {modelCount} 个模型");
    }

    // 恢复尺寸模式 / 倍率 / 宽高 / 格式 / 质量（模型选择已完成，OnModelChanged 已跑过）
    private void RestoreSettings(SettingsStore s)
    {
        if (_models.Count == 0 || ModelBox.SelectedIndex < 0)
            return;
        var m = _models[ModelBox.SelectedIndex];

        // 尺寸模式 + 各模式数值
        ModeScale.IsChecked = s.ScaleMode != "width" && s.ScaleMode != "height";
        ModeWidth.IsChecked = s.ScaleMode == "width";
        ModeHeight.IsChecked = s.ScaleMode == "height";
        var scaleIdx = m.Scales.IndexOf(s.Scale);
        ScaleBox.SelectedIndex = scaleIdx >= 0 ? scaleIdx : 0;
        if (s.ScaleWidth > 0) WidthBox.Text = s.ScaleWidth.ToString();
        if (s.ScaleHeight > 0) HeightBox.Text = s.ScaleHeight.ToString();

        // 降采样滤镜已移到构造函数恢复（与「models 是否加载成功」解耦），此处不再重复；
        // 输出格式同理（见构造函数）

        // 质量：真源为输入框（v0.2.4 去滑条），非法存储值回退默认 90
        var q = (s.OutputQuality >= 0 && s.OutputQuality <= 100) ? s.OutputQuality : 90;
        _quality = q;
        QualityInput.Text = q.ToString();

        // 后缀开关的记忆值已在构造函数读过（与模型可用性无关），此处不重复赋值
    }

    // 左分隔条：改中栏宽度（向左拖中栏变宽、左栏变窄；向右拖相反），左栏为星号宽度吸收剩余；
    // 中栏夹在自身最小宽与「左栏不低于最小宽」之间。
    private void OnLeftSplitterDragDelta(object sender, DragDeltaEventArgs e)
    {
        FitColumnsToWidth();
        double max = ActualWidth - 44 - 16 - LeftColumn.MinWidth - RenameColumn.ActualWidth;
        double width = Math.Clamp(InputColumn.Width.Value - e.HorizontalChange,
                                  InputColumn.MinWidth, Math.Max(InputColumn.MinWidth, max));
        _inputPreferred = width;
        InputColumn.Width = new GridLength(width);
    }

    // 右分隔条：只在中栏与右栏之间转移宽度（向左拖右栏变宽、中栏变窄；向右拖相反），
    // 两栏总宽不变所以左栏不动；右栏夹在自身最小宽与「中栏不低于最小宽」之间。
    private void OnRightSplitterDragDelta(object sender, DragDeltaEventArgs e)
    {
        FitColumnsToWidth();
        double total = InputColumn.Width.Value + RenameColumn.Width.Value;
        double max = Math.Max(RenameColumn.MinWidth, total - InputColumn.MinWidth);
        double width = Math.Clamp(RenameColumn.Width.Value - e.HorizontalChange, RenameColumn.MinWidth, max);
        _inputPreferred = total - width;
        _renamePreferred = width;
        InputColumn.Width = new GridLength(_inputPreferred);
        RenameColumn.Width = new GridLength(width);
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        FitColumnsToWidth();
    }

    // 按当前可用宽度排布中栏与右栏：放不下时先把右栏、再把中栏压向各自最小宽（只临时压缩显示，
    // 不改目标宽度，窗口变宽后恢复），避免左栏被挤破或右栏溢出到窗口外。
    private void FitColumnsToWidth()
    {
        // Window.ActualWidth 含窗口边框；减去边框 16 与 RootGrid 外边距 28 得到三栏可用宽度。
        // 不能用 RootGrid.ActualWidth：栏宽总和超出可用宽度时它会等于溢出的期望宽度，看不出溢出。
        double grid = ActualWidth - 44;
        if (grid <= 0)
            return;
        double maxSum = grid - 16 - LeftColumn.MinWidth;
        double mid = _inputPreferred;
        double right = _renamePreferred;
        if (mid + right > maxSum)
        {
            double overflow = mid + right - maxSum;
            double shrinkRight = Math.Min(overflow, Math.Max(0, right - RenameColumn.MinWidth));
            right -= shrinkRight;
            overflow -= shrinkRight;
            mid -= Math.Min(overflow, Math.Max(0, mid - InputColumn.MinWidth));
        }
        InputColumn.Width = new GridLength(mid);
        RenameColumn.Width = new GridLength(right);
    }

    // ---- 恢复窗口几何（逐项校验，与 setting.ini 其余项同款静默回退语义）----
    private void RestoreWindowBounds(SettingsStore s)
    {
        // 尺寸：低于最小尺寸的记录不采用
        if (s.WindowWidth >= MinWidth && s.WindowHeight >= MinHeight)
        {
            Width = s.WindowWidth;
            Height = s.WindowHeight;
        }

        // 位置：与虚拟屏幕有交集且未超出屏幕才采用（拔显示器/改分辨率防丢窗口）；
        // 否则回退为屏幕居中（「回退居中」，原先保持系统默认位）
        bool positionRestored = false;
        if (s.WindowLeft != int.MinValue && s.WindowTop != int.MinValue)
        {
            var vs = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                              SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            var wr = new Rect(s.WindowLeft, s.WindowTop, Math.Max(Width, MinWidth), Math.Max(Height, MinHeight));
            if (wr.Left >= vs.Left && wr.Top >= vs.Top && wr.Right <= vs.Right && wr.Bottom <= vs.Bottom)
            {
                Left = s.WindowLeft;
                Top = s.WindowTop;
                positionRestored = true;
            }
        }
        if (!positionRestored)
            WindowStartupLocation = System.Windows.WindowStartupLocation.CenterScreen;

        // 最大化：恢复尺寸/位置后再置状态（最大化时 Left/Top 不可信，还原态坐标已先行设置）
        if (s.WindowMaximized == 1)
            WindowState = WindowState.Maximized;
    }

    // models 目录由 GUI 定位（单一定义来源），随后显式传 --models-dir 给引擎
    // dist 布局：models 与 CC-Image.exe 同目录；开发布局：从 bin 输出向上回溯至仓库根
    private static bool LocateModels(out string modelsDir)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            var cand = Path.Combine(dir.FullName, "models");
            if (File.Exists(Path.Combine(cand, "manifest.conf")))
            {
                modelsDir = cand;
                return true;
            }
        }
        modelsDir = null;
        return false;
    }

    private void OnModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModelBox.SelectedIndex < 0 || _models.Count == 0)
            return;
        var m = _models[ModelBox.SelectedIndex];

        // 倍率选项随模型原生倍数
        ScaleBox.Items.Clear();
        foreach (var sc in m.Scales)
            ScaleBox.Items.Add($"{sc}.0x");
        ScaleBox.SelectedIndex = 0;

        // 降噪档位（中文文案；能力判据；默认档；默认档修订与记忆）
        // 项与引擎档位同步登记，构造命令行时按登记值取，不能再用序号推档位
        // AUTO 需要 无/低/中/高 四档齐备（引擎侧同样拒绝不连续档位），
        //          故 realcugan-pro 这类只有 无/高 的模型不提供「自动」项
        // 档位齐备 → 默认「自动」；不齐 → 默认最高可用档（pro = 无/高 → 「高」）；
        //          不支持降噪 → 固定「无」（判据不变）
        _suppressDenoiseWrite = true;
        DenoiseBox.Items.Clear();
        _denoiseLevels.Clear();
        foreach (var lvl in m.DenoiseOptions)
        {
            DenoiseBox.Items.Add(SettingsStore.DenoiseLabelOfLevel(lvl));
            _denoiseLevels.Add(lvl);
        }
        DenoiseHint.Visibility = m.SupportsDenoise ? Visibility.Collapsed : Visibility.Visible;
        DenoiseBox.IsEnabled = m.SupportsDenoise;
        // 记忆值只在当前模型的可用集合内才采用；否则回退本模型的默认档，
        // 并把本模型正在用的那个槽规范化为生效值（只改本槽，其余槽原样保留）
        DenoiseBox.SelectedIndex = _denoiseMemory.ResolveSelectedIndex(m, _denoiseLevels);
        _suppressDenoiseWrite = false;
    }

    // 选档写回记忆槽（齐备档位 → 全局槽；不齐档位 → 各自独立槽），退出时随 OnClosing 落盘；
    // OnModelChanged 内部的程序化设置由 _suppressDenoiseWrite 拦掉，否则恢复记忆时的回退默认会改写记忆
    private void OnDenoiseChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDenoiseWrite || _models.Count == 0 || ModelBox.SelectedIndex < 0)
            return;
        _denoiseMemory.CommitSelection(_models[ModelBox.SelectedIndex], _denoiseLevels, DenoiseBox.SelectedIndex);
    }

    // ---- v0.2.4：质量去滑条，真源为 _quality，输入框失焦规整 ----
    private void OnQualityInputChanged(object sender, TextChangedEventArgs e)
    {
        if (int.TryParse(QualityInput.Text, out var q))
            _quality = Math.Clamp(q, 0, 100);
    }

    // 非法输入（非数字/超界残留文本）在失焦时回退为最后有效值
    private void OnQualityInputLostFocus(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(QualityInput.Text, out var q))
        {
            _quality = Math.Clamp(q, 0, 100);
            QualityInput.Text = _quality.ToString(); // 规整（如 "007"→"7"）
        }
        else
        {
            QualityInput.Text = _quality.ToString();
        }
    }

    // ---- 添加后缀（四态下拉）；删除输入文件、序列化重命名（开/关） ----
    // 三者都对文件与文件夹输入同样生效，且在任何输入状态下都可点（不再按输入类型灰置）。
    // 下面的 SelectionChanged 只在用户点击与构造函数恢复记忆值时触发，后者写回的就是刚读出的值，
    // 故不需要抑制标志

    // 「输入是否有效」的单一定义来源（发参前的合法性校验）—— 文件夹 / 空 / 无效路径均无效。
    // 「是不是文件」不再有第二个消费者（开关的灰置跟随已删），故 IsFileInput 内联到此
    private static bool IsValidInput(string input)
        => !string.IsNullOrWhiteSpace(input) && (File.Exists(input) || Directory.Exists(input));

    private void OnAddSuffixChanged(object sender, SelectionChangedEventArgs e)
        => _addSuffix = SettingsStore.AddSuffixTokenAt(AddSuffixBox.SelectedIndex);

    private void OnDeleteInputChanged(object sender, SelectionChangedEventArgs e)
        => _deleteInput = SettingsStore.SwitchEnabledFromIndex(DeleteInputBox.SelectedIndex, SettingsStore.DefaultDeleteInput);

    private void OnSequenceRenameChanged(object sender, SelectionChangedEventArgs e)
        => _sequenceRename = SettingsStore.SwitchEnabledFromIndex(SequenceRenameBox.SelectedIndex, SettingsStore.DefaultSequenceRename);

    // ---- 输入列表：拖入、输入框回车、开始前的手动输入都替换整个列表；「添加 ▾」追加到列表末尾 ----

    // 替换整个列表：任意文件与文件夹都收（不按扩展名过滤），路径归一化规则见 InputListLogic
    private void ReplaceInputList(IEnumerable<string> paths)
    {
        InputList.Items.Clear();
        foreach (var path in InputListLogic.NormalizePaths(paths))
            InputList.Items.Add(new InputItem { Path = path, IsFolder = Directory.Exists(path) });
        RefreshInputListUi();
    }

    // 列表变化后同步：计数、输入框（恰好 1 项时显示该项完整路径，其余为空）、交互状态与右栏预览
    private void RefreshInputListUi()
    {
        InputCountText.Text = $"{InputList.Items.Count} 项";
        InputBox.Text = InputList.Items.Count == 1 && InputList.Items[0] is InputItem only ? only.Path : "";
        UpdateInputInteraction();
        RenamePanel.SyncInputs();
    }

    // 共享输入列表当前项（右栏预览与重命名按此顺序计算）
    private IReadOnlyList<InputItem> GetInputItems() => InputList.Items.Cast<InputItem>().ToList();

    // 重命名 / 撤销成功后把共享列表中的路径在原名与新名之间同步
    private void ApplyRenamePaths(IReadOnlyList<BatchRenameUndoEntry> entries, bool revert)
    {
        foreach (var entry in entries)
        {
            var oldFull = Path.Combine(entry.Directory, entry.OldName);
            var newFull = Path.Combine(entry.Directory, entry.NewName);
            var fromFull = revert ? newFull : oldFull;
            var toFull = revert ? oldFull : newFull;
            var item = InputList.Items.Cast<InputItem>().FirstOrDefault(x =>
                string.Equals(x.Path, fromFull, StringComparison.OrdinalIgnoreCase));
            if (item != null)
                item.Path = toFull;
        }
        InputList.Items.Refresh();
        RefreshInputListUi();
    }

    private void OnRenameApplied(IReadOnlyList<BatchRenameUndoEntry> entries) => ApplyRenamePaths(entries, false);

    private void OnUndoApplied(IReadOnlyList<BatchRenameUndoEntry> entries) => ApplyRenamePaths(entries, true);

    // 「重命名后清空文件列表」：清空共享输入列表与输入框
    private void ClearInputsForRename()
    {
        InputList.Items.Clear();
        RefreshInputListUi();
    }

    // 从右栏预览按 Delete 移除共享输入列表对应项
    private void RemoveInputAt(int index)
    {
        if (InputLocked || index < 0 || index >= InputList.Items.Count)
            return;
        InputList.Items.RemoveAt(index);
        RefreshInputListUi();
    }

    // 批量重命名执行态切换：开始处理 / 取消 / 添加 / 清空 / 输入框 / 删除 / 拖入随之互斥
    private void OnRenameExecutingChanged(bool executing)
    {
        _renaming = executing;
        UpdateInputInteraction();
    }

    // 「添加 ▾」弹出菜单，再按所选调用系统文件选择框或系统文件夹选择框
    private void OnAddMenu(object sender, RoutedEventArgs e)
    {
        if (InputLocked || AddButton.ContextMenu == null)
            return;
        AddButton.ContextMenu.PlacementTarget = AddButton;
        AddButton.ContextMenu.Placement = PlacementMode.Bottom;
        AddButton.ContextMenu.IsOpen = true;
    }

    private void OnAddFiles(object sender, RoutedEventArgs e)
    {
        if (InputLocked)
            return;
        var dlg = new OpenFileDialog
        {
            Title = "添加文件",
            Multiselect = true,
            Filter = "所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) == true)
            AppendInputList(dlg.FileNames);
    }

    private void OnAddFolder(object sender, RoutedEventArgs e)
    {
        if (InputLocked)
            return;
        var dlg = new OpenFolderDialog { Title = "添加文件夹" };
        if (dlg.ShowDialog(this) == true)
            AppendInputList(new[] { dlg.FolderName });
    }

    // 追加到列表末尾：已在列表或本批重复的不加入，右栏状态栏反馈实际加入数量
    private void AppendInputList(IEnumerable<string> paths)
    {
        if (InputLocked)
            return;
        var existing = InputList.Items.Cast<InputItem>().Select(x => x.Path).ToList();
        var added = InputListLogic.AppendUnique(existing, paths);
        foreach (var path in added)
            InputList.Items.Add(new InputItem { Path = path, IsFolder = Directory.Exists(path) });
        RefreshInputListUi();
        RenamePanel.ShowInfo(added.Count > 0 ? $"已添加 {added.Count} 项" : "所选项目已在列表中，未重复添加");
    }

    private void OnClearInputList(object sender, RoutedEventArgs e)
    {
        if (InputLocked)
            return;
        InputList.Items.Clear();
        RefreshInputListUi();
        RenamePanel.ShowInfo("已清空文件列表");
    }

    private void DeleteSelectedInput()
    {
        if (InputList.SelectedItem is not InputItem)
            return;
        InputList.Items.Remove(InputList.SelectedItem);
        RefreshInputListUi();
    }

    private void OnDeleteItemClick(object sender, RoutedEventArgs e)
    {
        if (InputLocked)
            return;
        DeleteSelectedInput();
    }

    // 焦点在列表时按 Delete 删除选中项
    private void OnInputListKeyDown(object sender, KeyEventArgs e)
    {
        if (InputLocked || e.Key != Key.Delete)
            return;
        DeleteSelectedInput();
        e.Handled = true;
    }

    // 右键点在某一项上时先选中它，右键菜单「删除」删的是这一项
    private void OnInputListRightClick(object sender, MouseButtonEventArgs e)
    {
        if (InputLocked)
            return;
        var dep = e.OriginalSource as DependencyObject;
        while (dep != null && dep is not ListBoxItem)
            dep = VisualTreeHelper.GetParent(dep);
        if (dep is ListBoxItem item)
            item.IsSelected = true;
    }

    // 处理或重命名进行中不弹出右键菜单
    private void OnInputListContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        e.Handled = InputLocked;
    }

    // 输入框回车：有效路径替换列表；无效路径不改列表
    private void OnInputBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (InputLocked || e.Key != Key.Enter)
            return;
        if (!IsValidInput(InputBox.Text))
            return;
        ReplaceInputList(new[] { InputBox.Text });
        e.Handled = true;
    }

    // 窗口级隧道拖拽事件：先于输入框、下拉、文本框、日志框等子控件接收，只拦截文件拖放
    private void OnDragOver(object sender, DragEventArgs e) => HandleDragOver(e);

    private void OnDrop(object sender, DragEventArgs e) => HandleDrop(e);

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        // 子控件之间移动也会触发隧道 DragLeave，只有指针离开窗口才收起遮罩
        var pos = e.GetPosition(this);
        if (pos.X < 0 || pos.Y < 0 || pos.X > ActualWidth || pos.Y > ActualHeight)
            HideDropOverlay();
    }

    // 窗口失去激活（如拖拽未松手时 Alt+Tab 切走）：立即隐藏遮罩并收起右栏预设下拉；切回后若仍在拖拽，下一次 DragOver 重新显示
    private void OnDeactivated(object sender, EventArgs e)
    {
        HideDropOverlay();
        RenamePanel.OnHostDeactivated();
    }

    // 点窗口别处收起右栏预设下拉
    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e) => RenamePanel.OnHostPreviewMouseDown();

    private void HandleDragOver(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            HideDropOverlay();
            return;
        }
        if (InputLocked)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            HideDropOverlay();
            return;
        }
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        ShowDropOverlay();
    }

    private void HandleDrop(DragEventArgs e)
    {
        HideDropOverlay();
        if (InputLocked)
            return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            ReplaceInputList(files);
            e.Handled = true;
        }
    }

    private void ShowDropOverlay()
    {
        DropOverlay.Visibility = Visibility.Visible;
        _dropOverlayGuard.Start();
    }

    private void HideDropOverlay()
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        _dropOverlayGuard.Stop();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint pt);

    private void OnDropOverlayGuardTick(object sender, EventArgs e)
    {
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            HideDropOverlay();
            return;
        }
        // OLE 拖拽期间 WPF 的 Mouse.GetPosition 不随光标更新，改读系统光标屏幕坐标，避免误判离开而闪烁
        if (!GetCursorPos(out var cursor))
            return;
        var topLeft = PointToScreen(new Point(0, 0));
        var bottomRight = PointToScreen(new Point(ActualWidth, ActualHeight));
        if (cursor.X < topLeft.X || cursor.Y < topLeft.Y || cursor.X > bottomRight.X || cursor.Y > bottomRight.Y)
            HideDropOverlay();
    }

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        if (InputLocked)
            return;

        // 输入框有内容：有效路径先替换列表再执行；无效路径提示且不执行
        if (!string.IsNullOrWhiteSpace(InputBox.Text))
        {
            if (!IsValidInput(InputBox.Text))
            {
                MessageBox.Show("请先选择有效的输入文件或文件夹", "提示");
                return;
            }
            ReplaceInputList(new[] { InputBox.Text });
        }

        var items = InputList.Items.Cast<InputItem>().ToList();
        if (items.Count == 0)
        {
            MessageBox.Show("请先选择有效的输入文件或文件夹", "提示");
            return;
        }

        var convertOnly = _convertSettings.ConvertOnly;
        var m = convertOnly ? null : _models[ModelBox.SelectedIndex];

        // 参数只依赖界面设置，先为每项构建并经引擎预检；任一项参数不合法都不开始
        var batchArgs = new List<string[]>();
        foreach (var item in items)
        {
            var args = new List<string>();
            var req = BuildArgsRequest(item.Path, convertOnly, m);
            EngineArgs.Build(req, args);
            var argError = EngineArgs.PrecheckMessage(req, _engine.CheckArgs(args.ToArray()));
            if (argError != null)
            {
                MessageBox.Show(argError, "提示");
                return;
            }
            batchArgs.Add(args.ToArray());
        }

        var runItems = new List<EngineRunItem>();
        for (var idx = 0; idx < items.Count; idx++)
        {
            var item = items[idx];
            runItems.Add(new EngineRunItem
            {
                Path = item.Path,
                IsFolder = item.IsFolder,
                Args = batchArgs[idx],
                StartLog = convertOnly
                    ? $"开始：{Path.GetFileName(item.Path)}（格式转换 → {ConvertFormatLabel(_convertSettings.TargetFormat)}）"
                    : $"开始：{Path.GetFileName(item.Path)}（{m.Display}）",
            });
        }

        SetRunningState(true);
        LogBox.Clear();
        Progress.Value = 0;
        ProgressText.Text = "";

        var runner = new EngineRunner(_engine, new EngineRunView(this));
        _runner = runner;
        var result = await runner.RunAsync(runItems);
        _runner = null;

        // 全部成功播放提示音；取消不播放提示音；失败播放警示音
        if (result.AllSucceeded)
            SystemSounds.Asterisk.Play();
        else if (!result.Cancelled)
            SystemSounds.Exclamation.Play();

        SetRunningState(false);

        // 清空输入文件：仅转换模式生效，任务结束（成功/失败停止/取消）后清空输入列表与输入框，不删源文件
        if (convertOnly && _convertSettings.ClearInput)
        {
            InputList.Items.Clear();
            RefreshInputListUi();
        }
    }

    // 按界面设置快照为一个输入项构建参数请求
    private EngineArgsRequest BuildArgsRequest(string input, bool convertOnly, ModelEntry m)
        => new EngineArgsRequest
        {
            Input = input,
            ConvertOnly = convertOnly,
            ModelId = m?.Id,
            ModelsDir = _modelsDir,
            ScaleMode = ModeScale.IsChecked == true ? "ratio" : ModeWidth.IsChecked == true ? "width" : "height",
            ScaleText = ScaleBox.SelectedItem?.ToString(),
            WidthText = WidthBox.Text,
            HeightText = HeightBox.Text,
            DenoiseIndex = DenoiseBox.SelectedIndex,
            DenoiseLevels = _denoiseLevels,
            DownFilterIndex = DownFilterBox.SelectedIndex,
            OutputFormatIndex = FormatBox.SelectedIndex,
            Quality = _quality,
            AddSuffix = _addSuffix,
            DeleteInput = _deleteInput,
            SequenceRename = _sequenceRename,
            Convert = _convertSettings,
        };

    // 运行态切换：超分 / 转换与批量重命名互斥，开始与取消互斥；处理中禁止拖入与改列表
    private void SetRunningState(bool running)
    {
        _running = running;
        UpdateInputInteraction();
    }

    // 任务运行中或重命名执行中：开始处理 / 取消 / 添加 / 清空 / 输入框互斥；任务运行中右栏全部控件灰置
    private void UpdateInputInteraction()
    {
        var busy = InputLocked;
        StartButton.IsEnabled = !busy;
        CancelButton.IsEnabled = _running && !_renaming;
        InputBox.IsEnabled = !busy;
        AddButton.IsEnabled = !busy;
        ClearListButton.IsEnabled = !busy && InputList.Items.Count > 0;
        RenamePanel.IsEnabled = !_running;
    }

    private void ApplyEngineUpdate(EngineLineUpdate update, int itemIndex, int total)
    {
        if (update == null)
            return;
        if (update.ProgressValue.HasValue)
            Progress.Value = update.ProgressValue.Value;
        if (update.ProgressText != null)
            ProgressText.Text = total > 1 ? $"第 {itemIndex}/{total} 项 · {update.ProgressText}" : update.ProgressText;
        if (update.LogLine != null)
            Log(update.LogLine);
    }

    private static string ConvertFormatLabel(string fmt)
        => fmt switch { "png" => "PNG", "webp" => "WebP", _ => "JPG" };

    // 勾选「只转换不超分」：模型、尺寸模式、降噪与输出四组与文件处理栏灰置（转换的文件处理在设置窗口里单独配置）
    private void OnConvertOnlyChanged(object sender, RoutedEventArgs e)
    {
        _convertSettings.ConvertOnly = ConvertOnlyCheck.IsChecked == true;
        ApplyConvertOnlyState();
    }

    private void ApplyConvertOnlyState()
    {
        var enabled = !_convertSettings.ConvertOnly;
        ModelGroup.IsEnabled = enabled;
        SizeModeGroup.IsEnabled = enabled;
        DenoiseOutputGroup.IsEnabled = enabled;
        FileProcessGroup.IsEnabled = enabled;
    }

    // 「设置」：模态窗口；确定才写回，取消/关窗丢弃本次改动
    private void OnConvertSettings(object sender, RoutedEventArgs e)
    {
        var dlg = new FormatConvertSettingsWindow(_convertSettings) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _convertSettings = dlg.Result;
        }
    }

    // 取消：点击后立即灰置防止重复点击，并请求引擎取消（引擎在检查点自查，以退出码 4 结束）
    private void OnCancel(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        _runner?.RequestCancel();
    }

    // 日志为可复制、自动换行的只读文本
    private void Log(string text)
    {
        LogBox.AppendText(text + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    // ---- 退出时保存设置（含窗口几何）----
    private void OnClosing(object sender, CancelEventArgs e)
    {
        // 从已存设置出发：引擎缺失等场景读不到模型项时，旧值不丢（逐项覆盖）
        var s = SettingsStore.Load();
        // 右栏批量重命名的页签、规则、模板与预设
        s.BatchRename = RenamePanel.ExportSettings();

        if (_models.Count > 0 && ModelBox.SelectedIndex >= 0)
        {
            var m = _models[ModelBox.SelectedIndex];
            s.ModelId = m.Id;
            s.ScaleMode = ModeWidth.IsChecked == true ? "width" : ModeHeight.IsChecked == true ? "height" : "ratio";
            // 仅写入合法值；非法值不写（恢复时按默认处理）
            s.Scale = double.TryParse(ScaleBox.SelectedItem?.ToString()?.TrimEnd('x'), out var sc) ? (int)Math.Round(sc) : 0;
            s.ScaleWidth = int.TryParse(WidthBox.Text, out var w) && w > 0 ? w : 0;
            s.ScaleHeight = int.TryParse(HeightBox.Text, out var h) && h > 0 ? h : 0;
            s.OutputExt = SettingsStore.OutputFormatTokenAt(FormatBox.SelectedIndex);
            s.OutputQuality = _quality;
        }

        // 降采样滤镜（与模型无关，引擎缺失时也照样记录）
        s.DownFilter = SettingsStore.DownFilterTokenAt(DownFilterBox.SelectedIndex);

        // 添加后缀四态（同样与模型无关）
        s.AddSuffix = _addSuffix;

        // 删除输入文件开关（同样与模型无关）
        s.DeleteInput = _deleteInput;

        // 序列化重命名开关（同样与模型无关）
        s.SequenceRename = _sequenceRename;

        // 格式转换：勾选状态与设置窗口各项（同样与模型无关）
        s.Convert = _convertSettings;

        // 降噪记忆：全局槽写当前值，独立槽按已加载模型清单生成（没被用户碰过的模型
        // 写其默认档，键因此在 setting.ini 里总是可见）；键名按 ini 语法回读
        // （见 SettingsStore.IsDenoiseModelIdStorable）
        _denoiseMemory.SaveTo(s, _models);

        // 窗口几何 —— 最大化/最小化时记 RestoreBounds（还原态坐标），否则记当前值
        var wb = WindowState == WindowState.Maximized || WindowState == WindowState.Minimized
            ? RestoreBounds
            : new Rect(Left, Top, Width, Height);
        s.WindowLeft = double.IsNaN(wb.Left) ? int.MinValue : (int)Math.Round(wb.Left);
        s.WindowTop = double.IsNaN(wb.Top) ? int.MinValue : (int)Math.Round(wb.Top);
        s.WindowWidth = (int)Math.Round(wb.Width);
        s.WindowHeight = (int)Math.Round(wb.Height);
        s.WindowMaximized = WindowState == WindowState.Maximized ? 1 : 0;

        SettingsStore.Save(s);
    }

    // 引擎任务编排的界面回调实现：Log/BeginItem/SetProgressText 由编排在 UI 线程上调用；
    // ApplyUpdate 来自引擎回调线程，经 Dispatcher 切回 UI 线程
    private sealed class EngineRunView : IEngineRunView
    {
        private readonly MainWindow _window;

        public EngineRunView(MainWindow window) => _window = window;

        public void Log(string line) => _window.Log(line);

        public void ApplyUpdate(EngineLineUpdate update, int itemIndex, int total)
            => _window.Dispatcher.Invoke(() => _window.ApplyEngineUpdate(update, itemIndex, total));

        public void BeginItem(int itemIndex, int total)
        {
            _window.CancelButton.IsEnabled = true;
            _window.Progress.Value = 0;
            _window.ProgressText.Text = total > 1 ? $"第 {itemIndex}/{total} 项" : "";
        }

        public void SetProgressText(string text) => _window.ProgressText.Text = text;
    }
}

// ---- ci_engine.dll 导入面（C API 见 engine/src/engine_api.h）----
// 单文件发布时该 DLL 由打包器收编，启动时自动解压至 %TEMP%\.net 后加载
internal static class EngineApi
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void LineCb(IntPtr lineUtf8, IntPtr user);

    [DllImport("ci_engine", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ci_run_events(int argc,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] argv,
        LineCb outCb, LineCb errCb, LineCb eventCb, IntPtr user);

    [DllImport("ci_engine", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ci_plan_run(int argc,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] argv,
        LineCb outCb, LineCb errCb, LineCb eventCb, IntPtr user);

    [DllImport("ci_engine", CallingConvention = CallingConvention.Cdecl)]
    public static extern void ci_request_cancel();

    [DllImport("ci_engine", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ci_list_models([MarshalAs(UnmanagedType.LPWStr)] string modelsDir, LineCb outCb, IntPtr user);
}

public static class EngineClient
{
    // 模型清单由引擎解析：只读查询面返回每个模型一行 JSON，GUI 只做反序列化
    public static List<ModelEntry> ListModels(string modelsDir)
    {
        var lines = new List<string>();
        var outCb = new EngineApi.LineCb((IntPtr p, IntPtr _) =>
        {
            var s = CleanLine(p);
            if (s.Length > 0) lines.Add(s);
        });

        try
        {
            if (EngineApi.ci_list_models(modelsDir, outCb, IntPtr.Zero) != 0)
                return new List<ModelEntry>();
        }
        catch (DllNotFoundException) { return new List<ModelEntry>(); }
        catch (EntryPointNotFoundException) { return new List<ModelEntry>(); }

        var opts = new JsonSerializerOptions { IncludeFields = true, PropertyNameCaseInsensitive = true };
        var list = new List<ModelEntry>();
        foreach (var line in lines)
        {
            var m = JsonSerializer.Deserialize<ModelEntry>(line, opts);
            if (m != null) list.Add(m);
        }
        return list;
    }

    // ---- 引擎 P/Invoke（进程内调用）：结构化事件 + 原始人读行 ----
    public static int Run(string[] args, Action<EngineEvent> onEvent,
                          Action<string> onStdoutLine, Action<string> onStderrLine)
    {
        // 引擎回调行为 UTF-8 且带结尾换行；去尾后空行不透传。回调委托在同步调用期内由托管栈根持有，无 GC 风险
        var eventCb = new EngineApi.LineCb((IntPtr p, IntPtr _) =>
        {
            var ev = EngineEvent.FromJson(CleanLine(p));
            if (ev != null) onEvent(ev);
        });
        var outCb = new EngineApi.LineCb((IntPtr p, IntPtr _) =>
        {
            var s = CleanLine(p);
            if (s.Length > 0) onStdoutLine(s);
        });
        var errCb = new EngineApi.LineCb((IntPtr p, IntPtr _) =>
        {
            var s = CleanLine(p);
            if (s.Length > 0) onStderrLine(s);
        });

        var argv = new string[args.Length + 1];
        argv[0] = "CC-Image"; // 占位，引擎解析从 argv[1] 开始
        Array.Copy(args, 0, argv, 1, args.Length);

        try
        {
            return EngineApi.ci_run_events(argv.Length, argv, outCb, errCb, eventCb, IntPtr.Zero);
        }
        catch (DllNotFoundException)
        {
            onStderrLine("错误：未找到 ci_engine.dll（应与 CC-Image.exe 同目录分发）");
            return -1;
        }
        catch (EntryPointNotFoundException)
        {
            onStderrLine("错误：ci_engine.dll 版本不匹配（缺少 ci_run_events 导出）");
            return -1;
        }
    }

    // 参数预检：走引擎只读计划面，取首个参数错误的稳定错误码；通过返回 null
    public static string CheckArgs(string[] args)
    {
        string code = null;
        var eventCb = new EngineApi.LineCb((IntPtr p, IntPtr _) =>
        {
            var ev = EngineEvent.FromJson(CleanLine(p));
            if (ev != null && ev.Kind == "error" && code == null && ev.Code.Length > 0) code = ev.Code;
        });

        var argv = new string[args.Length + 1];
        argv[0] = "CC-Image"; // 占位，引擎解析从 argv[1] 开始
        Array.Copy(args, 0, argv, 1, args.Length);

        try
        {
            EngineApi.ci_plan_run(argv.Length, argv, null, null, eventCb, IntPtr.Zero);
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
        return code;
    }

    // 取消当前运行中的任务（引擎在检查点自查；可在任意线程调用）
    public static void RequestCancel()
    {
        try
        {
            EngineApi.ci_request_cancel();
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    private static string CleanLine(IntPtr p)
        => System.Runtime.InteropServices.Marshal.PtrToStringUTF8(p)?.TrimEnd('\r', '\n') ?? "";
}

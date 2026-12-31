using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.ComponentModel;
using Microsoft.Win32;

namespace ImageUpscaleGui;

public class ModelEntry
{
    public string Id = "";
    public string Display = "";
    public string Group = "";
    public string Arch = "";
    public string Dir = "";
    public List<int> Scales = new();
    public Dictionary<int, int> Prepad = new();
    public string InBlob = "";
    public string OutBlob = "";
    public string TileAuto = "";
    public Dictionary<int, string> Denoise = new();

    // 引擎清单给出的可用降噪档位（升序，0=无 1=低 2=中 3=高）与 AUTO 资格；
    // 可用性规则只在引擎，GUI 只读清单
    public List<int> DenoiseLevels = new();
    public bool DenoiseAuto;

    // 支持降噪 = 存在 none 以外的档位（低/中/高任一）
    public bool SupportsDenoise => DenoiseLevels.Any(l => l > 0);

    // 界面下拉的档位顺序（升序，自动 = -1 在首位）
    public IEnumerable<int> DenoiseOptions => DenoiseAuto
        ? new[] { -1 }.Concat(DenoiseLevels)
        : DenoiseLevels;

    // 无记忆/记忆不可用时的默认档（结果必在 DenoiseOptions 内）——
    // 不支持降噪 → 「无」；有 AUTO 资格 → 「自动」；否则 → 最高可用档（realcugan-pro = 无/高 → 「高」）
    public int DefaultDenoiseLevel => !SupportsDenoise ? 0
        : DenoiseAuto ? -1 : DenoiseLevels.Max();

    // 降噪记忆分槽：AUTO 可用的模型（四档齐备）共用全局槽，档位不齐但支持降噪的模型用独立槽，
    // 不支持的没有槽、固定「无」
    public bool HasOwnDenoiseSlot => SupportsDenoise && !DenoiseAuto;
}

// 引擎结构化事件（kind 与字段名同 engine_api.h 的事件 JSON）
public sealed class EngineEvent
{
    public string Kind = "";
    public string Code = "";
    public int Done;
    public int Total;
    public string Input = "";
    public string Output = "";
    public string Path = "";
}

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

    // 工单 13：滑条 ↔ 输入框同步的重入保护
    private int _quality = 90;

    // 工单 41：降噪下拉项 ↔ 引擎档位的登记表（自动 = -1），与 DenoiseBox.Items 一一对应
    // （下拉项按模型能力动态增删，缺档位的模型上“序号”不再等于“档位”）
    private readonly List<int> _denoiseLevels = new();

    // 降噪档位记忆（内存态，退出时随 OnClosing 一次性落盘）；
    // 程序化设置 SelectedIndex（恢复记忆/回退默认）由 _suppressDenoiseWrite 拦住，不写回记忆
    private readonly DenoiseMemory _denoiseMemory = new();
    private bool _suppressDenoiseWrite;

    // 工单 42：降采样滤镜的 token ↔ 标签表已移到 SettingsStore（单一定义来源）——
    // 原先定义在此处、由 SettingsStore 反向引用 MainWindow，依赖方向是颠倒的

    // 添加后缀四态的用户选择（引擎 token：both/folder/file/none）。setting.ini 键 LastAddSuffix，
    // 旧值 1/0 在读取时迁移成 both/none；默认值引用 SettingsStore.DefaultAddSuffixToken（单一定义来源）。
    // 本控件对文件与文件夹输入都生效且**永不灰置**：输入框内容不影响它，程序化设值只剩构造函数里
    // 的记忆值恢复一处，因此没有抑制标志
    private string _addSuffix = SettingsStore.DefaultAddSuffixToken;
    // 工单 69：删除输入文件开关的用户选择（true = 开）。setting.ini 键 LastDeleteInput。
    // 语义：产物写盘成功后删掉源文件；产物与输入同路径（原地覆盖）时引擎侧跳过删除
    private bool _deleteInput = SettingsStore.DefaultDeleteInput;
    // 序列化重命名开关的用户选择（true = 开）。setting.ini 键 LastSeqRename，缺键/非法值回退「关」。
    // 语义：产物名主干换成按现有文件名自然序发的 001/002/…，源文件名不变
    private bool _sequenceRename = SettingsStore.DefaultSequenceRename;
    // 格式转换：勾选状态与设置窗口各项（构造函数读定，退出时无条件写回）
    private bool _convertOnly;
    private FormatConvertSettings _convertSettings = new();
    // 任务运行中：禁止改输入列表与拖入，开始与取消互斥
    private bool _running;
    // 本批已请求取消：覆盖取消请求落在项切换间隙、当前项仍以退出码 0 结束的情况
    private bool _cancelRequested;
    // 批量重命名窗口（非模态，同一时间只开一个，随主窗口关闭）
    private BatchRenameWindow _batchRenameWindow;

    public MainWindow()
    {
        InitializeComponent();
        // 工单 31：标题带版本号（唯一来源 csproj <Version>，发版只改一处）
        var ver = typeof(MainWindow).Assembly.GetName().Version;
        Title = $"ImageUpscale 图像超分工具 v{ver?.ToString(3) ?? "?"}";
        // 工单 32：窗口/任务栏图标（exe 文件图标见 csproj ApplicationIcon，同一资源）
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/assets/app.ico", UriKind.Absolute));
        // 工单 25/37：几何恢复必须在显示之前（Loaded 时窗口已渲染，先闪默认位再跳走）；
        // 引擎定位与其余设置恢复仍在 OnLoaded
        // 工单 42：降采样下拉（与模型无关的固定档位表）
        foreach (var label in SettingsStore.DownFilterLabels)
            DownFilterBox.Items.Add(label);
        // 工单 71：输出格式下拉（JPG / PNG / WebP / 与输入格式相同）—— 项与 token 同一份表，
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
        // 工单 59：降采样滤镜的记忆值同样在此读定（理由同 51：RestoreSettings 在 models 缺失/
        // 清单为空时早退，只在那里赋值会让 OnClosing 拿初值 Lanczos 把用户存的 Box 抹掉）
        var dfIdx = Array.IndexOf(SettingsStore.DownFilterTokens, s.DownFilter);
        DownFilterBox.SelectedIndex = dfIdx >= 0 ? dfIdx : SettingsStore.DefaultDownFilterIndex;
        _addSuffix = s.AddSuffix;
        // 恢复记忆值（SelectedIndex 触发的 SelectionChanged 写回的就是刚读出的值）
        AddSuffixBox.SelectedIndex = SettingsStore.AddSuffixIndexFrom(_addSuffix);
        // 工单 69：删除输入文件开关同理（与模型无关 + OnClosing 无条件写回）
        _deleteInput = s.DeleteInput;
        DeleteInputBox.SelectedIndex = SettingsStore.SwitchIndexFrom(_deleteInput);
        // 序列化重命名开关同理
        _sequenceRename = s.SequenceRename;
        SequenceRenameBox.SelectedIndex = SettingsStore.SwitchIndexFrom(_sequenceRename);
        // 工单 71：输出格式的记忆值在构造函数读定（与 DownFilter / AddSuffix / Denoise 同款，工单 59 口径）——
        // 本控件在 OnClosing 是无条件写回，而 RestoreSettings 在 models 缺失/清单为空时早退，
        // 只在那里赋值会让「关窗写回」拿 -1（未选中）或初值把用户存的 png/webp/same 抹成 jpg
        FormatBox.SelectedIndex = SettingsStore.OutputFormatIndexFrom(s.OutputExt);
        // 格式转换设置与勾选状态同理在构造函数读定（OnClosing 无条件写回）
        _convertOnly = s.ConvertOnly;
        _convertSettings = new FormatConvertSettings
        {
            TargetFormat = s.ConvertTargetFormat,
            ClearInput = s.ConvertClearInput,
            JpgQuality = s.ConvertJpgQuality,
            JpgSubsampling = s.ConvertJpgSubsampling,
            PngKeepAlpha = s.ConvertPngKeepAlpha,
            WebpQuality = s.ConvertWebpQuality,
            WebpLossless = s.ConvertWebpLossless,
            AddSuffix = s.ConvertAddSuffix,
            OnExist = s.ConvertOnExist,
            DeleteInput = s.ConvertDeleteInput,
            SequenceRename = s.ConvertSequenceRename,
        };
        ConvertOnlyCheck.IsChecked = _convertOnly;
        ApplyConvertOnlyState();
        // 降噪记忆初值：与后缀开关同理（RestoreSettings 在 models 缺失时早退，
        // 若只在那里读，退出时写回会拿初值把用户存的档位抹成默认）
        _denoiseMemory.LoadFrom(s);
        RestoreWindowBounds(s);
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 工单 27：引擎为进程内 iu_engine.dll；models 目录由 GUI 定位（单一定义来源），显式传参
        if (!LocateModels(out _modelsDir))
        {
            Log("错误：未找到 models 目录（应与 ImageUpscale.exe 同目录，开发布局在仓库根）");
            StartButton.IsEnabled = false;
            return;
        }

        _models = EngineClient.ListModels(_modelsDir);
        if (_models.Count == 0)
        {
            Log("错误：models/manifest.conf 解析失败或为空");
            StartButton.IsEnabled = false;
            return;
        }

        // 工单 21：显示名 A-Z 排序（不区分大小写），清单顺序不影响展示
        _models.Sort((a, b) => string.Compare(a.Display, b.Display, StringComparison.OrdinalIgnoreCase));
        // 无模型（仅插值缩放）：GUI 固定项，不来自 manifest；置顶显示
        var modelCount = _models.Count;
        _models.Insert(0, new ModelEntry { Id = "none", Display = "无（仅插值缩放）", Scales = new List<int> { 2, 3, 4 }, DenoiseLevels = new List<int> { 0 } });
        foreach (var m in _models)
            ModelBox.Items.Add(m.Display);

        // 工单 14：恢复上次设置（先选模型触发能力钳制，再恢复其余项）
        var s = SettingsStore.Load();
        var modelIdx = _models.FindIndex(m => m.Id == s.ModelId);
        ModelBox.SelectedIndex = modelIdx >= 0 ? modelIdx : 0;
        RestoreSettings(s);
        // 工单 37：窗口几何已改在构造函数显示前恢复，此处不再重复

        // 工单 33：启动完成后日志只此一条；工单 52：文案不带「引擎」二字，勿再「补齐」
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

        // 工单 59：降采样滤镜已移到构造函数恢复（与「models 是否加载成功」解耦），此处不再重复；
        // 工单 71：输出格式同理（见构造函数）

        // 质量：真源为输入框（v0.2.4 去滑条），非法存储值回退默认 90
        var q = (s.OutputQuality >= 0 && s.OutputQuality <= 100) ? s.OutputQuality : 90;
        _quality = q;
        QualityInput.Text = q.ToString();

        // 工单 51：后缀开关的记忆值已在构造函数读过（与模型可用性无关），此处不重复赋值
    }

    // 工单 18：日志区高度上限 = 窗口可用高度的 60%（下限由 XAML MinHeight 保证；
    //「开始」行的下限由 StartRow 的 MinHeight=42 保证，拖到极限不会把按钮挤掉）
    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        LogRow.MaxHeight = Math.Max(80, e.NewSize.Height * 0.6);
    }

    // ---- 工单 25：恢复窗口几何（逐项校验，与 setting.ini 其余项同款静默回退语义）----
    private void RestoreWindowBounds(SettingsStore s)
    {
        // 尺寸：低于最小尺寸的记录不采用
        if (s.WindowWidth >= MinWidth && s.WindowHeight >= MinHeight)
        {
            Width = s.WindowWidth;
            Height = s.WindowHeight;
        }

        // 位置：与虚拟屏幕有交集且未超出屏幕才采用（拔显示器/改分辨率防丢窗口）；
        // 否则回退为屏幕居中（工单 25 的「回退居中」，原先保持系统默认位）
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

    // 工单 27：models 目录由 GUI 定位（单一定义来源），随后显式传 --models-dir 给引擎
    // dist 布局：models 与 ImageUpscale.exe 同目录；开发布局：从 bin 输出向上回溯至仓库根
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

        // 降噪档位（工单 22 中文文案；工单 23 能力判据；工单 24 默认档；工单 49 默认档修订与记忆）
        // 工单 41：项与引擎档位同步登记，构造命令行时按登记值取，不能再用序号推档位
        // 工单 44：AUTO 需要 无/低/中/高 四档齐备（引擎侧同样拒绝不连续档位），
        //          故 realcugan-pro 这类只有 无/高 的模型不提供「自动」项
        // 工单 49：档位齐备 → 默认「自动」；不齐 → 默认最高可用档（pro = 无/高 → 「高」）；
        //          不支持降噪 → 固定「无」（工单 23 判据不变）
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

    // ---- 工单 13 → v0.2.4：质量去滑条，真源为 _quality，输入框失焦规整 ----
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

    // 工单 62：「输入是否有效」的单一定义来源（发参前的合法性校验）—— 文件夹 / 空 / 无效路径均无效。
    // 工单 68 后「是不是文件」不再有第二个消费者（开关的灰置跟随已删），故 IsFileInput 内联到此
    private static bool IsValidInput(string input)
        => !string.IsNullOrWhiteSpace(input) && (File.Exists(input) || Directory.Exists(input));

    private void OnAddSuffixChanged(object sender, SelectionChangedEventArgs e)
        => _addSuffix = SettingsStore.AddSuffixTokenAt(AddSuffixBox.SelectedIndex);

    private void OnDeleteInputChanged(object sender, SelectionChangedEventArgs e)
        => _deleteInput = SettingsStore.SwitchEnabledFromIndex(DeleteInputBox.SelectedIndex, SettingsStore.DefaultDeleteInput);

    private void OnSequenceRenameChanged(object sender, SelectionChangedEventArgs e)
        => _sequenceRename = SettingsStore.SwitchEnabledFromIndex(SequenceRenameBox.SelectedIndex, SettingsStore.DefaultSequenceRename);

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        if (_running)
            return;
        var dlg = new OpenFileDialog
        {
            Filter = "图片 (jpg/jpeg/png/webp)|*.jpg;*.jpeg;*.png;*.webp|所有文件|*.*"
        };
        if (dlg.ShowDialog() == true)
            ReplaceInputList(new[] { dlg.FileName });
    }

    // ---- 输入列表：拖入、输入框回车、浏览、开始前的手动输入都替换整个列表，不追加 ----

    private static readonly string[] ImageExtensions = { ".jpg", ".jpeg", ".png", ".webp" };

    private static bool IsImageFile(string path)
        => ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    // 校验通过的路径统一转为绝对路径；含非法字符等无法解析时返回 null
    private static string ToFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
        {
            return null;
        }
    }

    // 替换整个列表；非图片文件在加入时被过滤，被忽略的文件写一行日志
    private void ReplaceInputList(IEnumerable<string> paths)
    {
        var items = new List<InputItem>();
        var ignored = new List<string>();
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            var trimmed = raw.Trim();
            var path = ToFullPath(trimmed);
            if (path != null && Directory.Exists(path))
                items.Add(new InputItem { Path = path, IsFolder = true });
            else if (path != null && File.Exists(path) && IsImageFile(path))
                items.Add(new InputItem { Path = path, IsFolder = false });
            else
                ignored.Add(Path.GetFileName(path ?? trimmed));
        }

        InputList.Items.Clear();
        foreach (var item in items)
            InputList.Items.Add(item);
        RefreshInputListUi();

        if (ignored.Count > 0)
            Log($"已忽略 {ignored.Count} 个非图片文件：{string.Join("、", ignored)}");
    }

    // 列表变化后同步：计数、清空按钮可用性、输入框（恰好 1 项时显示该项完整路径，其余为空）
    private void RefreshInputListUi()
    {
        InputCountText.Text = $"{InputList.Items.Count} 项";
        ClearListButton.IsEnabled = !_running && InputList.Items.Count > 0;
        InputBox.Text = InputList.Items.Count == 1 && InputList.Items[0] is InputItem only ? only.Path : "";
    }

    private void OnClearInputList(object sender, RoutedEventArgs e)
    {
        if (_running)
            return;
        InputList.Items.Clear();
        RefreshInputListUi();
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
        if (_running)
            return;
        DeleteSelectedInput();
    }

    // 焦点在列表时按 Delete 删除选中项
    private void OnInputListKeyDown(object sender, KeyEventArgs e)
    {
        if (_running || e.Key != Key.Delete)
            return;
        DeleteSelectedInput();
        e.Handled = true;
    }

    // 右键点在某一项上时先选中它，右键菜单「删除」删的是这一项
    private void OnInputListRightClick(object sender, MouseButtonEventArgs e)
    {
        if (_running)
            return;
        var dep = e.OriginalSource as DependencyObject;
        while (dep != null && dep is not ListBoxItem)
            dep = VisualTreeHelper.GetParent(dep);
        if (dep is ListBoxItem item)
            item.IsSelected = true;
    }

    // 处理进行中不弹出右键菜单
    private void OnInputListContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        e.Handled = _running;
    }

    // 输入框回车：有效路径替换列表；无效路径不改列表
    private void OnInputBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (_running || e.Key != Key.Enter)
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

    // 窗口失去激活（如拖拽未松手时 Alt+Tab 切走）：立即隐藏遮罩；切回后若仍在拖拽，下一次 DragOver 重新显示
    private void OnDeactivated(object sender, EventArgs e) => HideDropOverlay();

    private void HandleDragOver(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            HideDropOverlay();
            return;
        }
        if (_running)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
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
        if (_running)
            return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            ReplaceInputList(files);
            e.Handled = true;
        }
    }

    private void HideDropOverlay() => DropOverlay.Visibility = Visibility.Collapsed;

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        if (_running)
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

        var convertOnly = _convertOnly;
        var m = convertOnly ? null : _models[ModelBox.SelectedIndex];

        // 参数只依赖界面设置，先为每项构建并经引擎预检；任一项参数不合法都不开始
        var batchArgs = new List<string[]>();
        foreach (var item in items)
        {
            var args = new List<string>();
            var req = BuildArgsRequest(item.Path, convertOnly, m);
            EngineArgs.Build(req, args);
            var argError = EngineArgs.PrecheckMessage(req, EngineClient.CheckArgs(args.ToArray()));
            if (argError != null)
            {
                MessageBox.Show(argError, "提示");
                return;
            }
            batchArgs.Add(args.ToArray());
        }

        SetRunningState(true);
        _cancelRequested = false;
        LogBox.Clear();
        Progress.Value = 0;
        ProgressText.Text = "";

        var total = items.Count;
        var allSucceeded = true;
        for (var idx = 0; idx < total; idx++)
        {
            var k = idx + 1;
            var item = items[idx];
            if (total > 1)
                Log($"—— 第 {k}/{total} 项 ——");
            if (convertOnly)
                Log($"开始：{Path.GetFileName(item.Path)}（格式转换 → {ConvertFormatLabel(_convertSettings.TargetFormat)}）");
            else
                Log($"开始：{Path.GetFileName(item.Path)}（{m.Display}）");

            // 每项从 0 重新走引擎进度
            CancelButton.IsEnabled = true;
            Progress.Value = 0;
            ProgressText.Text = total > 1 ? $"第 {k}/{total} 项" : "";
            var output = new EngineOutputAdapter();
            output.Begin();
            var index = k;
            var exitCode = await Task.Run(() => EngineClient.Run(
                batchArgs[idx],
                ev => Dispatcher.Invoke(() => ApplyEngineUpdate(output.OnEvent(ev), index, total)),
                line => Dispatcher.Invoke(() => ApplyEngineUpdate(output.OnLine(line), index, total)),
                line => Dispatcher.Invoke(() => ApplyEngineUpdate(output.OnLine(line), index, total))));
            output.End();

            Log($"引擎退出码 {exitCode} —— {EngineExit.Summary(exitCode)}");

            if (exitCode == 0)
            {
                // 取消请求落在项切换间隙：当前项已成功返回，同样停止整批、跳过剩余项
                if (!_cancelRequested)
                    continue;
                exitCode = EngineExit.Cancelled;
            }

            allSucceeded = false;
            var remaining = total - k;
            if (exitCode == EngineExit.Cancelled)
            {
                // 取消：停止整批、跳过剩余项，不计失败
                ProgressText.Text = EngineExit.ProgressTextFor(exitCode);
                Log(remaining > 0
                    ? $"已取消（第 {k}/{total} 项，剩余 {remaining} 项未处理）"
                    : $"已取消（第 {k}/{total} 项）");
                break;
            }

            // 失败即停：退出码非 0 且非 4
            ProgressText.Text = $"第 {k}/{total} 项失败";
            Log(remaining > 0
                ? $"失败：第 {k}/{total} 项 {item.Path} —— {EngineExit.Summary(exitCode)}（已停止，剩余 {remaining} 项未处理）"
                : $"失败：第 {k}/{total} 项 {item.Path} —— {EngineExit.Summary(exitCode)}（已停止）");
            SystemSounds.Exclamation.Play();
            break;
        }

        // 全部成功：进度文字保持最后一项的完成文字，播放提示音；取消不播放提示音
        if (allSucceeded)
            SystemSounds.Asterisk.Play();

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

    // 运行态切换：开始与取消互斥；处理中禁止拖入与改列表，输入框与浏览灰置
    private void SetRunningState(bool running)
    {
        _running = running;
        StartButton.IsEnabled = !running;
        CancelButton.IsEnabled = running;
        InputBox.IsEnabled = !running;
        BrowseButton.IsEnabled = !running;
        ClearListButton.IsEnabled = !running && InputList.Items.Count > 0;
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
        _convertOnly = ConvertOnlyCheck.IsChecked == true;
        ApplyConvertOnlyState();
    }

    private void ApplyConvertOnlyState()
    {
        var enabled = !_convertOnly;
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

    // 「打开」：弹出非模态批量重命名窗口；已打开则激活；主窗口任务运行中也可打开，后台任务照常执行
    private void OnOpenBatchRename(object sender, RoutedEventArgs e)
    {
        if (_batchRenameWindow != null)
        {
            _batchRenameWindow.Activate();
            return;
        }
        var dlg = new BatchRenameWindow { Owner = this };
        dlg.Closed += (_, _) => _batchRenameWindow = null;
        _batchRenameWindow = dlg;
        dlg.Show();
    }

    // 取消：点击后立即灰置防止重复点击，并请求引擎取消（引擎在检查点自查，以退出码 4 结束）
    private void OnCancel(object sender, RoutedEventArgs e)
    {
        _cancelRequested = true;
        CancelButton.IsEnabled = false;
        EngineClient.RequestCancel();
    }

    // 工单 17：日志为可复制、自动换行的只读文本
    private void Log(string text)
    {
        LogBox.AppendText(text + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    // ---- 工单 14 + 25：退出时保存设置（含窗口几何）----
    private void OnClosing(object sender, CancelEventArgs e)
    {
        // 从已存设置出发：引擎缺失等场景读不到模型项时，旧值不丢（逐项覆盖）
        var s = SettingsStore.Load();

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

        // 工单 42：降采样滤镜（与模型无关，引擎缺失时也照样记录）
        s.DownFilter = SettingsStore.DownFilterTokenAt(DownFilterBox.SelectedIndex);

        // 添加后缀四态（同样与模型无关）
        s.AddSuffix = _addSuffix;

        // 工单 69：删除输入文件开关（同样与模型无关）
        s.DeleteInput = _deleteInput;

        // 序列化重命名开关（同样与模型无关）
        s.SequenceRename = _sequenceRename;

        // 格式转换：勾选状态与设置窗口各项（同样与模型无关）
        s.ConvertOnly = _convertOnly;
        s.ConvertTargetFormat = _convertSettings.TargetFormat;
        s.ConvertClearInput = _convertSettings.ClearInput;
        s.ConvertJpgQuality = _convertSettings.JpgQuality;
        s.ConvertJpgSubsampling = _convertSettings.JpgSubsampling;
        s.ConvertPngKeepAlpha = _convertSettings.PngKeepAlpha;
        s.ConvertWebpQuality = _convertSettings.WebpQuality;
        s.ConvertWebpLossless = _convertSettings.WebpLossless;
        s.ConvertAddSuffix = _convertSettings.AddSuffix;
        s.ConvertOnExist = _convertSettings.OnExist;
        s.ConvertDeleteInput = _convertSettings.DeleteInput;
        s.ConvertSequenceRename = _convertSettings.SequenceRename;

        // 降噪记忆：全局槽写当前值，独立槽按已加载模型清单生成（没被用户碰过的模型
        // 写其默认档，键因此在 setting.ini 里总是可见）；键名按 ini 语法回读
        // （见 SettingsStore.IsDenoiseModelIdStorable）
        _denoiseMemory.SaveTo(s, _models);

        // 工单 25：窗口几何 —— 最大化/最小化时记 RestoreBounds（还原态坐标），否则记当前值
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
}

// ---- 工单 27：iu_engine.dll 导入面（C API 见 engine/src/engine_api.h）----
// 单文件发布时该 DLL 由打包器收编，启动时自动解压至 %TEMP%\.net 后加载
internal static class EngineApi
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void LineCb(IntPtr lineUtf8, IntPtr user);

    [DllImport("iu_engine", CallingConvention = CallingConvention.Cdecl)]
    public static extern int iu_run_events(int argc,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] argv,
        LineCb outCb, LineCb errCb, LineCb eventCb, IntPtr user);

    [DllImport("iu_engine", CallingConvention = CallingConvention.Cdecl)]
    public static extern int iu_plan_run(int argc,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] argv,
        LineCb outCb, LineCb errCb, LineCb eventCb, IntPtr user);

    [DllImport("iu_engine", CallingConvention = CallingConvention.Cdecl)]
    public static extern void iu_request_cancel();

    [DllImport("iu_engine", CallingConvention = CallingConvention.Cdecl)]
    public static extern int iu_list_models([MarshalAs(UnmanagedType.LPWStr)] string modelsDir, LineCb outCb, IntPtr user);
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
            if (EngineApi.iu_list_models(modelsDir, outCb, IntPtr.Zero) != 0)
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
            var ev = JsonSerializer.Deserialize<EngineEvent>(CleanLine(p), EventJsonOptions());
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
        argv[0] = "ImageUpscale"; // 占位，引擎解析从 argv[1] 开始
        Array.Copy(args, 0, argv, 1, args.Length);

        try
        {
            return EngineApi.iu_run_events(argv.Length, argv, outCb, errCb, eventCb, IntPtr.Zero);
        }
        catch (DllNotFoundException)
        {
            onStderrLine("错误：未找到 iu_engine.dll（应与 ImageUpscale.exe 同目录分发）");
            return -1;
        }
        catch (EntryPointNotFoundException)
        {
            onStderrLine("错误：iu_engine.dll 版本不匹配（缺少 iu_run_events 导出）");
            return -1;
        }
    }

    // 参数预检：走引擎只读计划面，取首个参数错误的稳定错误码；通过返回 null
    public static string CheckArgs(string[] args)
    {
        string code = null;
        var eventCb = new EngineApi.LineCb((IntPtr p, IntPtr _) =>
        {
            var ev = JsonSerializer.Deserialize<EngineEvent>(CleanLine(p), EventJsonOptions());
            if (ev != null && ev.Kind == "error" && code == null && ev.Code.Length > 0) code = ev.Code;
        });

        var argv = new string[args.Length + 1];
        argv[0] = "ImageUpscale"; // 占位，引擎解析从 argv[1] 开始
        Array.Copy(args, 0, argv, 1, args.Length);

        try
        {
            EngineApi.iu_plan_run(argv.Length, argv, null, null, eventCb, IntPtr.Zero);
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
        return code;
    }

    private static JsonSerializerOptions EventJsonOptions()
        => new() { IncludeFields = true, PropertyNameCaseInsensitive = true };

    // 取消当前运行中的任务（引擎在检查点自查；可在任意线程调用）
    public static void RequestCancel()
    {
        try
        {
            EngineApi.iu_request_cancel();
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    private static string CleanLine(IntPtr p)
        => System.Runtime.InteropServices.Marshal.PtrToStringUTF8(p)?.TrimEnd('\r', '\n') ?? "";
}

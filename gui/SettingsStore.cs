using System.IO;
using System.Text;
using System.Text.Json;

namespace ImageUpscaleGui;

// ---- 工单 14：setting.ini 读写（exe 同目录，Windows ini 风格，对齐 waifu2x-caffe） ----
public class SettingsStore
{
    public string ModelId = "";
    public string ScaleMode = "ratio"; // ratio | width | height
    public int Scale;                  // 倍率模式的倍数值（如 2）；0 = 无记录
    public int ScaleWidth;             // 指定宽值；0 = 无记录
    public int ScaleHeight;
    // 工单 71：输出格式 token（默认 JPG；"same" = 逐文件跟随输入格式）
    public string OutputExt = OutputFormatTokens[DefaultOutputFormatIndex];
    public int OutputQuality = -1;     // -1 = 无记录
    // 工单 42：降采样滤镜 token（lanczos/catmullrom/bicubic/box；界面 Bicubic 的核是 Mitchell-Netravali）；
    // 默认项见 DefaultDownFilterIndex（工单 59）
    public string DownFilter = DownFilterTokens[DefaultDownFilterIndex];
    // 添加后缀四态 token（both/folder/file/none）：段落在输出文件夹名上还是产物文件名上
    public string AddSuffix = DefaultAddSuffixToken;
    // 工单 69：产物写盘成功后是否删除输入文件（true = 开；setting.ini 键 LastDeleteInput）
    public bool DeleteInput = DefaultDeleteInput;
    // 序列化重命名开关（true = 开；setting.ini 键 LastSeqRename）
    public bool SequenceRename = DefaultSequenceRename;
    // 格式转换：勾选状态与设置窗口各项（默认值见格式转换分册）
    public bool ConvertOnly;
    public string ConvertTargetFormat = "jpg"; // jpg | png | webp
    public bool ConvertClearInput;
    public int ConvertJpgQuality = 90;
    public string ConvertJpgSubsampling = "420"; // 420 | 422 | 444
    public bool ConvertPngKeepAlpha = true;
    public int ConvertWebpQuality = 90;
    public bool ConvertWebpLossless;
    // 格式转换的文件处理（与超分「文件处理」栏的 AddSuffix / DeleteInput / SequenceRename 互不共享）
    public string ConvertAddSuffix = DefaultAddSuffixToken;
    public string ConvertOnExist = DefaultOnExistToken; // 输出已存在时：replace | skip | rename
    public bool ConvertDeleteInput;
    public bool ConvertSequenceRename;
    // 批量重命名窗口：页签顺序与启用勾选、各页规则、模板与预设、底部两个开关
    public string BatchRenameTabOrder = DefaultBatchRenameTabOrder;
    public bool BatchRenameReplaceEnabled = true;
    public bool BatchRenameSeqEnabled = true;
    public bool BatchRenameAddEnabled = true;
    public bool BatchRenameDeleteEnabled = true;
    public string BatchRenameReplaceFind = "";
    public string BatchRenameReplaceWith = "";
    public bool BatchRenameReplaceRegex;
    public bool BatchRenameReplaceCaseSensitive;
    public string BatchRenameSeqTemplate = DefaultBatchRenameTemplate;
    public int BatchRenameSeqStart = 1;
    public int BatchRenameSeqStep = 1;
    public int BatchRenameSeqDigits = 3;
    public bool BatchRenameSeqPad;
    public List<string> BatchRenameSeqPresets = new(DefaultBatchRenamePresets);
    public string BatchRenameAddPrefix = "";
    public string BatchRenameAddSuffix = "";
    public bool BatchRenameAddByPos;
    public int BatchRenameAddPos = 1;
    public string BatchRenameAddPosText = "";
    public string BatchRenameDeleteKeyword = "";
    public bool BatchRenameDeleteByPos;
    public int BatchRenameDeletePos = 1;
    public int BatchRenameDeleteCount = 1;
    public bool BatchRenameClearAfter;
    public bool BatchRenameOverwrite;
    // 工单 49：降噪档位记忆 —— Denoise 是档位齐备的模型共用的全局槽（LastDenoise；-1 = 自动）；
    // DenoiseByModel 是档位不齐的模型各自的独立槽（LastDenoise_<modelId>；无键 = 无记录 → 回退默认档）
    public int Denoise = -1;
    public Dictionary<string, int> DenoiseByModel = new();

    // 工单 71：输出格式的 token ↔ 界面标签（**单一定义来源**，照 DownFilterTokens/Labels 模式；
    // 界面项由本表填充，序号 ↔ token 只经下面两个 helper）。"same" = 逐文件跟随输入格式，
    // 产物扩展名保留输入的拼写（.jpeg 就写 .jpeg；编码器归一到 jpg）
    internal static readonly string[] OutputFormatTokens = { "jpg", "png", "webp", "same" };
    internal static readonly string[] OutputFormatLabels = { "JPG", "PNG", "WebP", "与输入格式相同" };

    // 默认输出格式 = 表第 0 项（JPG）—— 字段初值、ini 未命中回退、越界回退三处都指向它
    internal const int DefaultOutputFormatIndex = 0;

    // 下拉当前选中项 → token（未选中/越界回退默认项）
    internal static string OutputFormatTokenAt(int selectedIndex)
        => OutputFormatTokens[selectedIndex >= 0 && selectedIndex < OutputFormatTokens.Length ? selectedIndex : DefaultOutputFormatIndex];

    // ini 的 token → 下拉序号（不在表内 → 默认项）
    internal static int OutputFormatIndexFrom(string token)
    {
        var i = Array.IndexOf(OutputFormatTokens, token);
        return i >= 0 ? i : DefaultOutputFormatIndex;
    }

    // 工单 42：降采样滤镜的 token ↔ 界面标签（**单一定义来源**；界面项与 setting.ini 校验共用）。
    // 注意：界面 Bicubic 的核是 Mitchell-Netravali，界面 Catmull-Rom 的核是 Catmull-Rom
    internal static readonly string[] DownFilterTokens = { "lanczos", "catmullrom", "bicubic", "box" };
    internal static readonly string[] DownFilterLabels = { "Lanczos", "Catmull-Rom", "Bicubic", "Box" };

    // 工单 59：「默认 Lanczos」的**单一定义来源** —— 默认项 = 表第 0 项（与引擎侧以 0 为默认一致）。
    // 字段初值、ini 未命中回退、token 取值的越界回退、界面恢复的越界回退四处都指向它，
    // 「默认项」的字面量只此一处；界面标签的 "Lanczos"（DownFilterLabels[0]）是显示名，另一回事
    internal const int DefaultDownFilterIndex = 0;

    // 下拉当前选中项 → 引擎 token（未选中/越界回退默认项，与引擎侧以 0 为默认一致）
    internal static string DownFilterTokenAt(int selectedIndex)
        => DownFilterTokens[selectedIndex >= 0 && selectedIndex < DownFilterTokens.Length ? selectedIndex : DefaultDownFilterIndex];

    // 添加后缀四态：界面标签 ↔ 引擎 token / setting.ini 值（**单一定义来源**，照 DownFilterTokens/Labels 模式；
    // 界面项由本表填充，序号 ↔ token 只经下面的 helper，调项序不会静默换义）
    internal static readonly string[] AddSuffixTokens = { "both", "folder", "file", "none" };
    internal static readonly string[] AddSuffixLabels = { "开（两者）", "开（文件夹）", "开（文件）", "关" };

    // 「默认开（两者）」的**单一定义来源**：字段初值、下拉未选中/越界回退、ini 缺键/非法值回退都指向它
    internal const int DefaultAddSuffixIndex = 0;
    internal static readonly string DefaultAddSuffixToken = AddSuffixTokens[DefaultAddSuffixIndex];

    // 转换模式「输出已存在时」三态：界面标签 ↔ token / setting.ini 值（**单一定义来源**）
    internal static readonly string[] OnExistTokens = { "replace", "skip", "rename" };
    internal static readonly string[] OnExistLabels = { "替换", "跳过", "重命名" };
    internal const int DefaultOnExistIndex = 0;
    internal static readonly string DefaultOnExistToken = OnExistTokens[DefaultOnExistIndex];

    // 批量重命名的默认取值：页签顺序、序号模板、预设列表
    internal const string DefaultBatchRenameTabOrder = "replace,seq,add,del";
    internal const string DefaultBatchRenameTemplate = "#";
    internal static readonly string[] DefaultBatchRenamePresets = { "#", "#. <SELF>", "#—<SELF>", "#_<SELF>", "pic_#", "file_#" };

    // ini 值 / token → 下拉序号（缺键 / 非法值回退默认「替换」）
    internal static int OnExistIndexFrom(string token)
    {
        var i = Array.IndexOf(OnExistTokens, token);
        return i >= 0 ? i : DefaultOnExistIndex;
    }

    // 下拉选中项 → token（未选中/越界回退默认项）
    internal static string OnExistTokenAt(int selectedIndex)
        => OnExistTokens[selectedIndex >= 0 && selectedIndex < OnExistTokens.Length ? selectedIndex : DefaultOnExistIndex];

    // 删除输入文件开关的项 ↔ 语义（「开/关」字面量只此一处；界面项由本表填充，
    // 序号 ↔ 布尔只经下面两个 helper，调项序不会静默反相）
    internal static readonly string[] SwitchLabels = { "开", "关" };

    // setting.ini 的 LastAddSuffix → token：旧值 1/0 迁移（1 = 开（两者）、0 = 关），
    // 缺键 / 非法值回退开（两者）
    internal static string AddSuffixTokenFrom(string raw)
    {
        var token = raw == "1" ? "both" : raw == "0" ? "none" : raw;
        return Array.IndexOf(AddSuffixTokens, token) >= 0 ? token : DefaultAddSuffixToken;
    }

    // 下拉选中项 → token（未选中/越界回退默认项）
    internal static string AddSuffixTokenAt(int selectedIndex)
        => AddSuffixTokens[selectedIndex >= 0 && selectedIndex < AddSuffixTokens.Length ? selectedIndex : DefaultAddSuffixIndex];

    // ini 值 / token → 下拉序号
    internal static int AddSuffixIndexFrom(string raw)
        => Array.IndexOf(AddSuffixTokens, AddSuffixTokenFrom(raw));

    // 工单 69：「删除输入文件默认关」的单一定义来源（删除不可逆，默认必须关）
    internal const bool DefaultDeleteInput = false;

    // 「序列化重命名默认关」的单一定义来源（字段初值、ini 缺键/非法值回退都指向它）
    internal const bool DefaultSequenceRename = false;

    // 下拉当前选中项 → 开关值：指到表内的项（0 = 开 / 1 = 关）按表判，**未选中/越界才回退
    // 调用方给的 fallback**（即各自的 Default*）—— 回退分支不吞合法项，默认值翻转也不改表内语义。
    // 与 SwitchIndexFrom 在 0 / 1 两态上互为逆。（与 Load 的 ini 校验是两件事：那里只认 "1" / "0"，
    // 这里只处理「界面没选中」）
    internal static bool SwitchEnabledFromIndex(int selectedIndex, bool fallback)
        => selectedIndex >= 0 && selectedIndex < SwitchLabels.Length ? selectedIndex == 0 : fallback;

    internal static int SwitchIndexFrom(bool enabled) => enabled ? 0 : 1;

    // 工单 49：降噪档位表（**单一定义来源**，照 DownFilterTokens/Labels 模式）——下标 = 档位 + 1
    // （0 = 自动 = -1 档 …）；界面标签、setting.ini token、引擎取值三处共用
    internal static readonly string[] DenoiseLabels = { "自动", "无", "低", "中", "高" };
    internal static readonly string[] DenoiseTokens = { "auto", "none", "low", "mid", "high" };

    // 工单 49：档位域由表长派生（下标 = 档位 + 1 → 档位 ∈ [-1, 表长 - 2]）——往表里加档时，
    // ModelEntry 的可用档位枚举与下面的下标边界自动跟上，不必再改字面量
    internal static IEnumerable<int> AllDenoiseLevels => Enumerable.Range(-1, DenoiseTokens.Length);
    internal static int MaxDenoiseLevel => DenoiseTokens.Length - 2;

    // 档位 → 表下标；域外**不静默当「自动」**（值来自另一个集合的查表
    // 先 find 再取值）。调用点传入的都是经 ModelEntry.IsDenoiseLevelAvailable / Load 校验过的档位，
    // 域外即代码错误
    private static int DenoiseIndex(int level) => level >= -1 && level <= MaxDenoiseLevel
        ? level + 1
        : throw new ArgumentOutOfRangeException(nameof(level), level, "降噪档位不在档位表内");

    internal static string DenoiseLabelOfLevel(int level) => DenoiseLabels[DenoiseIndex(level)];
    internal static string DenoiseTokenOfLevel(int level) => DenoiseTokens[DenoiseIndex(level)];

    // token → 档位；非法 token 返回 -2（不是合法档位，调用方据此回退默认档）
    internal static int DenoiseLevelOfToken(string token) => Array.IndexOf(DenoiseTokens, token) - 1;

    // 工单 49：独立槽的键前缀（LastDenoise_<modelId>）。键名按 ini 语法回读（行内第一个 '=' 切分、
    // 键名去首尾空白），故只在 modelId 能原样往返时才建键
    private const string DenoiseModelKeyPrefix = "LastDenoise_";

    // 工单 49：modelId 能否安全当独立槽键名（含 '=' / 换行 / 首尾空白 → 写得出读不回）。
    // Save 时跳过这类模型 → 它们的档位只在本次会话内记忆，下次启动回退默认档
    internal static bool IsDenoiseModelIdStorable(string modelId)
        => !string.IsNullOrEmpty(modelId) && modelId.Trim() == modelId
           && modelId.IndexOf('=') < 0 && modelId.IndexOf('\r') < 0 && modelId.IndexOf('\n') < 0;

    // 工单 25：窗口几何（MinValue/0 = 无记录）
    public int WindowLeft = int.MinValue;
    public int WindowTop = int.MinValue;
    public int WindowWidth;
    public int WindowHeight;
    public int WindowMaximized;        // 1 = 上次关闭时最大化

    private static string SettingsPath => Path.Combine(AppContext.BaseDirectory, "setting.ini");

    public static SettingsStore Load()
    {
        var s = new SettingsStore();
        try
        {
            if (!File.Exists(SettingsPath))
                return s;
            var map = new Dictionary<string, string>();
            foreach (var raw in File.ReadLines(SettingsPath))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("[") || line.StartsWith("#") || line.StartsWith(";"))
                    continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                map[line[..eq].Trim()] = line[(eq + 1)..].Trim();
            }

            // 逐项校验，非法值静默回退默认（grilling Q5 决议）
            s.ModelId = map.TryGetValue("LastModel", out var v) ? v : "";
            s.ScaleMode = map.TryGetValue("LastScaleMode", out v) && v is "ratio" or "width" or "height" ? v : "ratio";
            s.Scale = TryPositiveInt(map, "LastScale");
            s.ScaleWidth = TryPositiveInt(map, "LastScaleWidth");
            s.ScaleHeight = TryPositiveInt(map, "LastScaleHeight");
            s.OutputExt = map.TryGetValue("LastOutputExt", out v) && Array.IndexOf(OutputFormatTokens, v) >= 0 ? v : OutputFormatTokens[DefaultOutputFormatIndex];
            s.OutputQuality = map.TryGetValue("LastOutputQuality", out v) && int.TryParse(v, out var q) ? q : -1;
            s.DownFilter = map.TryGetValue("LastDownFilter", out v) && Array.IndexOf(DownFilterTokens, v) >= 0 ? v : DownFilterTokens[DefaultDownFilterIndex];
            // 添加后缀：旧值 1/0 迁移成 both/none，缺键/非法值静默回退开（两者）
            s.AddSuffix = AddSuffixTokenFrom(map.TryGetValue("LastAddSuffix", out v) ? v : null);
            // 工单 69：只认 "1" 为开，其余（缺键 / 非法值）一律回退默认**关** —— 删除不可逆，
            // 不能像上面那样把任何非 "0" 的值（如 "abc"）当成开（评审 P1）
            s.DeleteInput = map.TryGetValue("LastDeleteInput", out v) ? v == "1" : DefaultDeleteInput;
            // 序列化重命名：同样只认 "1" 为开，缺键 / 非法值回退默认**关**
            s.SequenceRename = map.TryGetValue("LastSeqRename", out v) ? v == "1" : DefaultSequenceRename;
            // 格式转换：开关只认 "1" 为开；目标格式/二次采样系数按合法取值校验；质量 0-100
            s.ConvertOnly = map.TryGetValue("LastConvertOnly", out v) && v == "1";
            s.ConvertTargetFormat = map.TryGetValue("LastConvertTargetFormat", out v) && v is "jpg" or "png" or "webp" ? v : "jpg";
            s.ConvertClearInput = map.TryGetValue("LastConvertClearInput", out v) && v == "1";
            s.ConvertJpgQuality = TryQuality(map, "LastConvertJpgQuality", 90);
            s.ConvertJpgSubsampling = map.TryGetValue("LastConvertJpgSubsampling", out v) && v is "420" or "422" or "444" ? v : "420";
            // 保留透明通道默认开：只有明确写 "0" 才算关
            s.ConvertPngKeepAlpha = !(map.TryGetValue("LastConvertPngKeepAlpha", out v) && v == "0");
            s.ConvertWebpQuality = TryQuality(map, "LastConvertWebpQuality", 90);
            s.ConvertWebpLossless = map.TryGetValue("LastConvertWebpLossless", out v) && v == "1";
            // 格式转换的文件处理：添加后缀同超分口径（缺键/非法值回退开（两者）），两个开关只认 "1" 为开
            s.ConvertAddSuffix = AddSuffixTokenFrom(map.TryGetValue("LastConvertAddSuffix", out v) ? v : null);
            s.ConvertOnExist = map.TryGetValue("LastConvertOnExist", out v) && Array.IndexOf(OnExistTokens, v) >= 0 ? v : DefaultOnExistToken;
            s.ConvertDeleteInput = map.TryGetValue("LastConvertDeleteInput", out v) && v == "1";
            s.ConvertSequenceRename = map.TryGetValue("LastConvertSeqRename", out v) && v == "1";
            // 批量重命名：页签顺序与勾选、四页字段、模板与预设、底部开关；勾选默认开（只有明确写 "0" 才算关）
            s.BatchRenameTabOrder = BatchRenameEvaluator.NormalizeTabOrder(
                map.TryGetValue("LastBatchRenameTabOrder", out v) ? v : DefaultBatchRenameTabOrder);
            s.BatchRenameReplaceEnabled = !(map.TryGetValue("LastBatchRenameReplaceEnabled", out v) && v == "0");
            s.BatchRenameSeqEnabled = !(map.TryGetValue("LastBatchRenameSeqEnabled", out v) && v == "0");
            s.BatchRenameAddEnabled = !(map.TryGetValue("LastBatchRenameAddEnabled", out v) && v == "0");
            s.BatchRenameDeleteEnabled = !(map.TryGetValue("LastBatchRenameDeleteEnabled", out v) && v == "0");
            s.BatchRenameReplaceFind = map.TryGetValue("LastBatchRenameReplaceFind", out v) ? v : "";
            s.BatchRenameReplaceWith = map.TryGetValue("LastBatchRenameReplaceWith", out v) ? v : "";
            s.BatchRenameReplaceRegex = map.TryGetValue("LastBatchRenameReplaceRegex", out v) && v == "1";
            s.BatchRenameReplaceCaseSensitive = map.TryGetValue("LastBatchRenameReplaceCaseSensitive", out v) && v == "1";
            s.BatchRenameSeqTemplate = map.TryGetValue("LastBatchRenameSeqTemplate", out v) ? v : DefaultBatchRenameTemplate;
            s.BatchRenameSeqStart = TryRangedInt(map, "LastBatchRenameSeqStart", 1, 0, int.MaxValue);
            s.BatchRenameSeqStep = TryRangedInt(map, "LastBatchRenameSeqStep", 1, 1, int.MaxValue);
            s.BatchRenameSeqDigits = TryRangedInt(map, "LastBatchRenameSeqDigits", 3, 1, 9);
            s.BatchRenameSeqPad = map.TryGetValue("LastBatchRenameSeqPad", out v) && v == "1";
            s.BatchRenameSeqPresets = BatchRenamePresetsFrom(map.TryGetValue("LastBatchRenameSeqPresets", out v) ? v : null);
            s.BatchRenameAddPrefix = map.TryGetValue("LastBatchRenameAddPrefix", out v) ? v : "";
            s.BatchRenameAddSuffix = map.TryGetValue("LastBatchRenameAddSuffix", out v) ? v : "";
            s.BatchRenameAddByPos = map.TryGetValue("LastBatchRenameAddByPos", out v) && v == "1";
            s.BatchRenameAddPos = TryRangedInt(map, "LastBatchRenameAddPos", 1, 0, int.MaxValue);
            s.BatchRenameAddPosText = map.TryGetValue("LastBatchRenameAddPosText", out v) ? v : "";
            s.BatchRenameDeleteKeyword = map.TryGetValue("LastBatchRenameDeleteKeyword", out v) ? v : "";
            s.BatchRenameDeleteByPos = map.TryGetValue("LastBatchRenameDeleteByPos", out v) && v == "1";
            s.BatchRenameDeletePos = TryRangedInt(map, "LastBatchRenameDeletePos", 1, 1, int.MaxValue);
            s.BatchRenameDeleteCount = TryRangedInt(map, "LastBatchRenameDeleteCount", 1, 0, int.MaxValue);
            s.BatchRenameClearAfter = map.TryGetValue("LastBatchRenameClearAfter", out v) && v == "1";
            s.BatchRenameOverwrite = map.TryGetValue("LastBatchRenameOverwrite", out v) && v == "1";

            // 工单 49：降噪记忆（全局槽缺键/非法值 → 默认「自动」；独立槽的非法条目丢弃 → 该模型回退默认档）
            s.Denoise = map.TryGetValue("LastDenoise", out v) ? DenoiseLevelOfToken(v) : -1;
            if (s.Denoise < -1)
                s.Denoise = -1;
            foreach (var kv in map)
            {
                if (!kv.Key.StartsWith(DenoiseModelKeyPrefix, StringComparison.Ordinal)
                    || kv.Key.Length == DenoiseModelKeyPrefix.Length)
                    continue;
                var lvl = DenoiseLevelOfToken(kv.Value);
                if (lvl >= -1)
                    s.DenoiseByModel[kv.Key[DenoiseModelKeyPrefix.Length..]] = lvl;
            }

            // 工单 25：窗口几何
            s.WindowLeft = map.TryGetValue("LastWindowLeft", out v) && int.TryParse(v, out var nl) ? nl : int.MinValue;
            s.WindowTop = map.TryGetValue("LastWindowTop", out v) && int.TryParse(v, out var nt) ? nt : int.MinValue;
            s.WindowWidth = TryPositiveInt(map, "LastWindowWidth");
            s.WindowHeight = TryPositiveInt(map, "LastWindowHeight");
            s.WindowMaximized = map.TryGetValue("LastWindowMaximized", out v) && v == "1" ? 1 : 0;
        }
        catch
        {
            // 文件损坏/不可读 → 等同首次运行（grilling Q5 决议：静默回退）
        }
        return s;
    }

    private static int TryPositiveInt(Dictionary<string, string> map, string key)
        => map.TryGetValue(key, out var v) && int.TryParse(v, out var n) && n > 0 ? n : 0;

    // 质量参数按 0–100 校验，越界/非法回退默认值
    private static int TryQuality(Dictionary<string, string> map, string key, int fallback)
        => map.TryGetValue(key, out var v) && int.TryParse(v, out var n) && n >= 0 && n <= 100 ? n : fallback;

    // 批量重命名的数值字段：解析失败回退默认值，越界钳到范围内
    private static int TryRangedInt(Dictionary<string, string> map, string key, int fallback, int min, int max)
        => map.TryGetValue(key, out var v) && int.TryParse(v, out var n) ? Math.Clamp(n, min, max) : fallback;

    // 批量重命名的预设列表：JSON 数组；缺键或损坏回退默认六项，合法的空数组保留为空
    private static List<string> BatchRenamePresetsFrom(string value)
    {
        if (value == null)
            return new List<string>(DefaultBatchRenamePresets);
        try
        {
            var list = JsonSerializer.Deserialize<List<string>>(value);
            return list ?? new List<string>(DefaultBatchRenamePresets);
        }
        catch (JsonException)
        {
            return new List<string>(DefaultBatchRenamePresets);
        }
    }

    public static void Save(SettingsStore s)
    {
        try
        {
            var sb = new StringBuilder("[Setting]").AppendLine();
            sb.AppendLine($"LastModel={s.ModelId}");
            sb.AppendLine($"LastScaleMode={s.ScaleMode}");
            sb.AppendLine($"LastScale={s.Scale}");
            sb.AppendLine($"LastScaleWidth={s.ScaleWidth}");
            sb.AppendLine($"LastScaleHeight={s.ScaleHeight}");
            sb.AppendLine($"LastOutputExt={s.OutputExt}");
            sb.AppendLine($"LastOutputQuality={s.OutputQuality}");
            sb.AppendLine($"LastDownFilter={s.DownFilter}");
            sb.AppendLine($"LastAddSuffix={s.AddSuffix}");
            sb.AppendLine($"LastDeleteInput={(s.DeleteInput ? 1 : 0)}");
            sb.AppendLine($"LastSeqRename={(s.SequenceRename ? 1 : 0)}");
            sb.AppendLine($"LastConvertOnly={(s.ConvertOnly ? 1 : 0)}");
            sb.AppendLine($"LastConvertTargetFormat={s.ConvertTargetFormat}");
            sb.AppendLine($"LastConvertClearInput={(s.ConvertClearInput ? 1 : 0)}");
            sb.AppendLine($"LastConvertJpgQuality={s.ConvertJpgQuality}");
            sb.AppendLine($"LastConvertJpgSubsampling={s.ConvertJpgSubsampling}");
            sb.AppendLine($"LastConvertPngKeepAlpha={(s.ConvertPngKeepAlpha ? 1 : 0)}");
            sb.AppendLine($"LastConvertWebpQuality={s.ConvertWebpQuality}");
            sb.AppendLine($"LastConvertWebpLossless={(s.ConvertWebpLossless ? 1 : 0)}");
            sb.AppendLine($"LastConvertAddSuffix={s.ConvertAddSuffix}");
            sb.AppendLine($"LastConvertOnExist={s.ConvertOnExist}");
            sb.AppendLine($"LastConvertDeleteInput={(s.ConvertDeleteInput ? 1 : 0)}");
            sb.AppendLine($"LastConvertSeqRename={(s.ConvertSequenceRename ? 1 : 0)}");
            // 批量重命名：页签与各页规则、模板与预设、底部开关
            sb.AppendLine($"LastBatchRenameTabOrder={s.BatchRenameTabOrder}");
            sb.AppendLine($"LastBatchRenameReplaceEnabled={(s.BatchRenameReplaceEnabled ? 1 : 0)}");
            sb.AppendLine($"LastBatchRenameSeqEnabled={(s.BatchRenameSeqEnabled ? 1 : 0)}");
            sb.AppendLine($"LastBatchRenameAddEnabled={(s.BatchRenameAddEnabled ? 1 : 0)}");
            sb.AppendLine($"LastBatchRenameDeleteEnabled={(s.BatchRenameDeleteEnabled ? 1 : 0)}");
            sb.AppendLine($"LastBatchRenameReplaceFind={s.BatchRenameReplaceFind}");
            sb.AppendLine($"LastBatchRenameReplaceWith={s.BatchRenameReplaceWith}");
            sb.AppendLine($"LastBatchRenameReplaceRegex={(s.BatchRenameReplaceRegex ? 1 : 0)}");
            sb.AppendLine($"LastBatchRenameReplaceCaseSensitive={(s.BatchRenameReplaceCaseSensitive ? 1 : 0)}");
            sb.AppendLine($"LastBatchRenameSeqTemplate={s.BatchRenameSeqTemplate}");
            sb.AppendLine($"LastBatchRenameSeqStart={s.BatchRenameSeqStart}");
            sb.AppendLine($"LastBatchRenameSeqStep={s.BatchRenameSeqStep}");
            sb.AppendLine($"LastBatchRenameSeqDigits={s.BatchRenameSeqDigits}");
            sb.AppendLine($"LastBatchRenameSeqPad={(s.BatchRenameSeqPad ? 1 : 0)}");
            sb.AppendLine($"LastBatchRenameSeqPresets={JsonSerializer.Serialize(s.BatchRenameSeqPresets)}");
            sb.AppendLine($"LastBatchRenameAddPrefix={s.BatchRenameAddPrefix}");
            sb.AppendLine($"LastBatchRenameAddSuffix={s.BatchRenameAddSuffix}");
            sb.AppendLine($"LastBatchRenameAddByPos={(s.BatchRenameAddByPos ? 1 : 0)}");
            sb.AppendLine($"LastBatchRenameAddPos={s.BatchRenameAddPos}");
            sb.AppendLine($"LastBatchRenameAddPosText={s.BatchRenameAddPosText}");
            sb.AppendLine($"LastBatchRenameDeleteKeyword={s.BatchRenameDeleteKeyword}");
            sb.AppendLine($"LastBatchRenameDeleteByPos={(s.BatchRenameDeleteByPos ? 1 : 0)}");
            sb.AppendLine($"LastBatchRenameDeletePos={s.BatchRenameDeletePos}");
            sb.AppendLine($"LastBatchRenameDeleteCount={s.BatchRenameDeleteCount}");
            sb.AppendLine($"LastBatchRenameClearAfter={(s.BatchRenameClearAfter ? 1 : 0)}");
            sb.AppendLine($"LastBatchRenameOverwrite={(s.BatchRenameOverwrite ? 1 : 0)}");
            // 工单 49：降噪记忆（全局槽 + 档位不齐模型各自的独立槽；键序稳定便于 diff/手改）
            sb.AppendLine($"LastDenoise={DenoiseTokenOfLevel(s.Denoise)}");
            foreach (var kv in s.DenoiseByModel.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                sb.AppendLine($"{DenoiseModelKeyPrefix}{kv.Key}={DenoiseTokenOfLevel(kv.Value)}");
            // 工单 25：窗口几何
            sb.AppendLine($"LastWindowLeft={s.WindowLeft}");
            sb.AppendLine($"LastWindowTop={s.WindowTop}");
            sb.AppendLine($"LastWindowWidth={s.WindowWidth}");
            sb.AppendLine($"LastWindowHeight={s.WindowHeight}");
            sb.AppendLine($"LastWindowMaximized={s.WindowMaximized}");
            File.WriteAllText(SettingsPath, sb.ToString(), new UTF8Encoding(false));
        }
        catch
        {
            // 目录只读等场景：静默放弃持久化（grilling Q1 决议）
        }
    }
}

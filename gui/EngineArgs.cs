namespace ImageUpscaleGui;

// 一次任务参数拼装所需的界面设置快照（不含 WPF 控件）
internal sealed class EngineArgsRequest
{
    public string Input = "";
    public bool ConvertOnly;
    public string ModelId = "";
    public string ModelsDir = "";
    public string ScaleMode = "ratio"; // ratio | width | height
    public string ScaleText;           // 倍率下拉项文本；未选中为 null
    public string WidthText = "";
    public string HeightText = "";
    public int DenoiseIndex;
    public IList<int> DenoiseLevels = new List<int>();
    public int DownFilterIndex;
    public int OutputFormatIndex;
    public int Quality;
    public string AddSuffix = SettingsStore.DefaultAddSuffixToken;
    public bool DeleteInput;
    public bool SequenceRename;
    public FormatConvertSettings Convert = new();
}

// 设置 → 引擎参数翻译：argv 顺序与校验规则集中在此，界面层只传快照并展示错误文案。
internal static class EngineArgs
{
    // 成功返回 true；失败返回 false 并把要提示给用户的文案写入 error
    public static bool TryBuild(EngineArgsRequest req, List<string> args, out string error)
    {
        error = null;
        args.Add("-i");
        args.Add(req.Input);
        if (!req.ConvertOnly)
        {
            args.Add("-m");
            args.Add(req.ModelId);
            args.Add("--models-dir");
            args.Add(req.ModelsDir);
        }
        // 文件处理三开关：转换模式用格式转换设置里的独立值，超分用主窗口「文件处理」栏的值
        // 添加后缀四态：段落在输出文件夹名还是产物文件名上（引擎侧 --no-rename 是 none 的同义写法）
        args.Add("--suffix");
        args.Add(req.ConvertOnly ? req.Convert.AddSuffix : req.AddSuffix);
        // 产物写盘成功后删除输入文件（引擎侧在产物与输入同路径时跳过删除）
        if (req.ConvertOnly ? req.Convert.DeleteInput : req.DeleteInput)
            args.Add("--delete-input");
        // 序列化重命名：产物名主干换成按自然序发的编号（引擎侧每目录各自从 001 起）
        if (req.ConvertOnly ? req.Convert.SequenceRename : req.SequenceRename)
            args.Add("--sequence");

        if (req.ConvertOnly)
            AppendConvertArgs(req.Convert, args);
        else if (!AppendUpscaleArgs(req, args, out error))
            return false;
        args.Add("-v"); // 逐文件明细（stderr）
        return true;
    }

    // 超分模式参数（模型、尺寸模式、降噪、降采样滤镜、输出格式与质量）
    private static bool AppendUpscaleArgs(EngineArgsRequest req, List<string> args, out string error)
    {
        error = null;
        if (req.ScaleMode == "ratio")
        {
            if (req.ScaleText == null) { error = "请选择倍率"; return false; }
            args.Add("-s");
            args.Add(req.ScaleText);
        }
        else if (req.ScaleMode == "width")
        {
            if (!int.TryParse(req.WidthText, out var w) || w <= 0) { error = "请输入有效的目标宽度"; return false; }
            args.Add("--width");
            args.Add(w.ToString());
        }
        else
        {
            if (!int.TryParse(req.HeightText, out var h) || h <= 0) { error = "请输入有效的目标高度"; return false; }
            args.Add("--height");
            args.Add(h.ToString());
        }

        // 降噪：自动 → auto；无 → none；低/中/高 → low/mid/high
        var dSel = req.DenoiseIndex;
        var dLvl = (dSel >= 0 && dSel < req.DenoiseLevels.Count) ? req.DenoiseLevels[dSel] : -1;
        args.Add("--denoise");
        args.Add(SettingsStore.DenoiseTokenOfLevel(dLvl));

        // 降采样滤镜（只在缩小路径生效；倍率模式下引擎忽略该参数）
        args.Add("--down-filter");
        args.Add(SettingsStore.DownFilterTokenAt(req.DownFilterIndex));

        // 输出格式取 token（下拉第 4 项「与输入格式相同」= same）
        var fmtToken = SettingsStore.OutputFormatTokenAt(req.OutputFormatIndex);
        args.Add("-f");
        args.Add(fmtToken);
        // 质量参数只对 jpg/webp 生效（PNG 无损忽略它）；「与输入格式相同」时格式逐文件才定，
        // 故照样传 -q —— 落到 PNG 的那几个文件引擎会忽略它
        if (fmtToken != "png")
        {
            args.Add("-q");
            args.Add(req.Quality.ToString());
        }
        return true;
    }

    // 只转换不超分模式参数：目标格式与对应编码设置；不传模型、尺寸模式与降噪
    private static void AppendConvertArgs(FormatConvertSettings convert, List<string> args)
    {
        args.Add("--convert-only");
        args.Add("-f");
        args.Add(convert.TargetFormat);
        // 输出已存在时：替换（默认）/ 跳过 / 重命名
        args.Add("--on-exist");
        args.Add(convert.OnExist);
        if (convert.TargetFormat == "jpg")
        {
            args.Add("-q");
            args.Add(convert.JpgQuality.ToString());
            args.Add("--subsampling");
            args.Add(convert.JpgSubsampling);
        }
        else if (convert.TargetFormat == "png")
        {
            args.Add("--png-alpha");
            args.Add(convert.PngKeepAlpha ? "keep" : "white");
        }
        else if (convert.WebpLossless)
        {
            args.Add("--webp-lossless");
        }
        else
        {
            args.Add("-q");
            args.Add(convert.WebpQuality.ToString());
        }
    }
}

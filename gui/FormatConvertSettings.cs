using System;
using System.Collections.Generic;
using System.Text;

namespace ImageUpscaleGui;

// 格式转换设置：字段、默认值、LastConvert* 键读写与校验在此维护（后缀与输出已存在时的 token 定义共用 SettingsStore）；
// 主窗口「设置」打开的模态窗口点「确定」才把改动写回 Result，取消/关窗丢弃
public class FormatConvertSettings
{
    public bool ConvertOnly = false;    // 只转换不超分模式（主窗口勾选）
    public string TargetFormat = "jpg"; // jpg | png | webp
    public bool ClearInput = false;     // 转换完成后清空输入文件（不删源文件）
    public int JpgQuality = 90;         // 0–100
    public string JpgSubsampling = "420"; // 420 | 422 | 444
    public bool PngKeepAlpha = true;    // 关 = 铺白底
    public int WebpQuality = 90;        // 0–100；无损时忽略
    public bool WebpLossless = false;
    // 文件处理：与主窗口「文件处理」栏（超分）互不共享，只在转换模式生效
    public string AddSuffix = SettingsStore.DefaultAddSuffixToken; // 四态 token，规则同超分
    public string OnExist = SettingsStore.DefaultOnExistToken; // 输出已存在时：replace | skip | rename
    public bool DeleteInput = false;
    public bool SequenceRename = false;

    // 窗口编辑用副本：取消/关窗丢弃改动
    public FormatConvertSettings Clone() => (FormatConvertSettings)MemberwiseClone();

    // 从 setting.ini 键值表载入：缺键/非法值静默回退默认
    public void LoadIni(IReadOnlyDictionary<string, string> map)
    {
        // 开关只认 "1" 为开；目标格式/二次采样系数按合法取值校验；质量 0-100
        ConvertOnly = map.TryGetValue("LastConvertOnly", out var v) && v == "1";
        TargetFormat = map.TryGetValue("LastConvertTargetFormat", out v) && v is "jpg" or "png" or "webp" ? v : "jpg";
        ClearInput = map.TryGetValue("LastConvertClearInput", out v) && v == "1";
        JpgQuality = TryQuality(map, "LastConvertJpgQuality", 90);
        JpgSubsampling = map.TryGetValue("LastConvertJpgSubsampling", out v) && v is "420" or "422" or "444" ? v : "420";
        // 保留透明通道默认开：只有明确写 "0" 才算关
        PngKeepAlpha = !(map.TryGetValue("LastConvertPngKeepAlpha", out v) && v == "0");
        WebpQuality = TryQuality(map, "LastConvertWebpQuality", 90);
        WebpLossless = map.TryGetValue("LastConvertWebpLossless", out v) && v == "1";
        // 文件处理：添加后缀同超分口径（缺键/非法值回退开（两者）），两个开关只认 "1" 为开
        AddSuffix = SettingsStore.AddSuffixTokenFrom(map.TryGetValue("LastConvertAddSuffix", out v) ? v : null);
        OnExist = map.TryGetValue("LastConvertOnExist", out v) && Array.IndexOf(SettingsStore.OnExistTokens, v) >= 0
            ? v
            : SettingsStore.DefaultOnExistToken;
        DeleteInput = map.TryGetValue("LastConvertDeleteInput", out v) && v == "1";
        SequenceRename = map.TryGetValue("LastConvertSeqRename", out v) && v == "1";
    }

    // 以 setting.ini 的 Key=Value 行写出全部字段（键名与顺序只在此处维护）
    public void AppendIni(StringBuilder sb)
    {
        sb.AppendLine($"LastConvertOnly={(ConvertOnly ? 1 : 0)}");
        sb.AppendLine($"LastConvertTargetFormat={TargetFormat}");
        sb.AppendLine($"LastConvertClearInput={(ClearInput ? 1 : 0)}");
        sb.AppendLine($"LastConvertJpgQuality={JpgQuality}");
        sb.AppendLine($"LastConvertJpgSubsampling={JpgSubsampling}");
        sb.AppendLine($"LastConvertPngKeepAlpha={(PngKeepAlpha ? 1 : 0)}");
        sb.AppendLine($"LastConvertWebpQuality={WebpQuality}");
        sb.AppendLine($"LastConvertWebpLossless={(WebpLossless ? 1 : 0)}");
        sb.AppendLine($"LastConvertAddSuffix={AddSuffix}");
        sb.AppendLine($"LastConvertOnExist={OnExist}");
        sb.AppendLine($"LastConvertDeleteInput={(DeleteInput ? 1 : 0)}");
        sb.AppendLine($"LastConvertSeqRename={(SequenceRename ? 1 : 0)}");
    }

    // 质量参数按 0–100 校验，越界/非法回退默认值
    private static int TryQuality(IReadOnlyDictionary<string, string> map, string key, int fallback)
        => map.TryGetValue(key, out var v) && int.TryParse(v, out var n) && n >= 0 && n <= 100 ? n : fallback;
}

namespace ImageUpscaleGui;

// 格式转换设置：主窗口「设置」打开的模态窗口；点「确定」才把改动写回 Result，取消/关窗丢弃
public class FormatConvertSettings
{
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
}

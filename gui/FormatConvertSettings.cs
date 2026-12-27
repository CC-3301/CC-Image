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
}

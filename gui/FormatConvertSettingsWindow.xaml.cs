using System.Windows;
using System.Windows.Controls;

namespace ImageUpscaleGui;

// 格式转换设置：主窗口「设置…」打开的模态窗口；点「确定」才把改动写回 Result，取消/关窗丢弃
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

public partial class FormatConvertSettingsWindow : Window
{
    public FormatConvertSettings Result { get; } = new();

    private int _jpgQuality = 90;
    private int _webpQuality = 90;

    public FormatConvertSettingsWindow(FormatConvertSettings current)
    {
        InitializeComponent();
        Result.TargetFormat = current.TargetFormat;
        Result.ClearInput = current.ClearInput;
        Result.JpgQuality = current.JpgQuality;
        Result.JpgSubsampling = current.JpgSubsampling;
        Result.PngKeepAlpha = current.PngKeepAlpha;
        Result.WebpQuality = current.WebpQuality;
        Result.WebpLossless = current.WebpLossless;
        _jpgQuality = current.JpgQuality;
        _webpQuality = current.WebpQuality;

        TargetFormatBox.Items.Add("JPG");
        TargetFormatBox.Items.Add("PNG");
        TargetFormatBox.Items.Add("WebP");
        JpgSubsamplingBox.Items.Add("4:2:0（默认，文件最小）");
        JpgSubsamplingBox.Items.Add("4:2:2（折中）");
        JpgSubsamplingBox.Items.Add("4:4:4（保留全部色彩细节）");
        PngAlphaBox.Items.Add("开");
        PngAlphaBox.Items.Add("关");
        WebpLosslessBox.Items.Add("关");
        WebpLosslessBox.Items.Add("开");

        TargetFormatBox.SelectedIndex = current.TargetFormat switch { "png" => 1, "webp" => 2, _ => 0 };
        ClearInputCheck.IsChecked = current.ClearInput;
        JpgQualityInput.Text = current.JpgQuality.ToString();
        JpgSubsamplingBox.SelectedIndex = current.JpgSubsampling switch { "444" => 2, "422" => 1, _ => 0 };
        PngAlphaBox.SelectedIndex = current.PngKeepAlpha ? 0 : 1;
        WebpQualityInput.Text = current.WebpQuality.ToString();
        WebpLosslessBox.SelectedIndex = current.WebpLossless ? 1 : 0;
        ApplyState();
    }

    private void OnTargetFormatChanged(object sender, SelectionChangedEventArgs e)
    {
        if (JpgGroup == null || PngGroup == null || WebpGroup == null)
            return;
        ApplyState();
    }

    private void ApplyState()
    {
        var fmt = TargetFormatBox.SelectedIndex switch { 1 => "png", 2 => "webp", _ => "jpg" };
        JpgGroup.Visibility = fmt == "jpg" ? Visibility.Visible : Visibility.Collapsed;
        PngGroup.Visibility = fmt == "png" ? Visibility.Visible : Visibility.Collapsed;
        WebpGroup.Visibility = fmt == "webp" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnJpgQualityChanged(object sender, TextChangedEventArgs e)
    {
        if (int.TryParse(JpgQualityInput.Text, out var q))
            _jpgQuality = Math.Clamp(q, 0, 100);
    }

    private void OnJpgQualityLostFocus(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(JpgQualityInput.Text, out var q))
        {
            _jpgQuality = Math.Clamp(q, 0, 100);
            JpgQualityInput.Text = _jpgQuality.ToString();
        }
        else
        {
            JpgQualityInput.Text = _jpgQuality.ToString();
        }
    }

    private void OnWebpQualityChanged(object sender, TextChangedEventArgs e)
    {
        if (int.TryParse(WebpQualityInput.Text, out var q))
            _webpQuality = Math.Clamp(q, 0, 100);
    }

    private void OnWebpQualityLostFocus(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(WebpQualityInput.Text, out var q))
        {
            _webpQuality = Math.Clamp(q, 0, 100);
            WebpQualityInput.Text = _webpQuality.ToString();
        }
        else
        {
            WebpQualityInput.Text = _webpQuality.ToString();
        }
    }

    // 无损为开时质量输入灰置（无损忽略质量）
    private void OnWebpLosslessChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WebpQualityInput != null)
            WebpQualityInput.IsEnabled = WebpLosslessBox.SelectedIndex != 1;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        Result.TargetFormat = TargetFormatBox.SelectedIndex switch { 1 => "png", 2 => "webp", _ => "jpg" };
        Result.ClearInput = ClearInputCheck.IsChecked == true;
        Result.JpgQuality = _jpgQuality;
        Result.JpgSubsampling = JpgSubsamplingBox.SelectedIndex switch { 2 => "444", 1 => "422", _ => "420" };
        Result.PngKeepAlpha = PngAlphaBox.SelectedIndex != 1;
        Result.WebpQuality = _webpQuality;
        Result.WebpLossless = WebpLosslessBox.SelectedIndex == 1;
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}

using System.Collections.Generic;
using Xunit;

namespace ImageUpscaleGui.Tests;

// 参数拼装：界面设置 → 引擎 argv 顺序与取值；以及降噪档位、下拉 token 的映射规则
public class EngineArgsTests
{
    private static List<string> Build(EngineArgsRequest req)
    {
        var args = new List<string>();
        EngineArgs.Build(req, args);
        return args;
    }

    private static EngineArgsRequest UpscaleRequest() => new()
    {
        Input = @"C:\in\a.png",
        ConvertOnly = false,
        ModelId = "realesrgan-x4plus",
        ModelsDir = @"C:\app\models",
        ScaleMode = "ratio",
        ScaleText = "4x",
        WidthText = "100",
        HeightText = "200",
        DenoiseIndex = 2,
        DenoiseLevels = new List<int> { 0, 1, 2, 3 },
        DownFilterIndex = 2,
        OutputFormatIndex = 0,
        Quality = 92,
        AddSuffix = "folder",
        DeleteInput = true,
        SequenceRename = true,
    };

    [Fact]
    public void 超分参数按固定顺序拼装()
    {
        var args = Build(UpscaleRequest());

        Assert.Equal(new[]
        {
            "-i", @"C:\in\a.png",
            "-m", "realesrgan-x4plus", "--models-dir", @"C:\app\models",
            "--suffix", "folder", "--delete-input", "--sequence",
            "-s", "4x", "--denoise", "mid", "--down-filter", "bicubic",
            "-f", "jpg", "-q", "92", "-v",
        }, args);
    }

    [Fact]
    public void 超分默认不开删除输入与序列化重命名且后缀默认两者()
    {
        var req = UpscaleRequest();
        req.AddSuffix = SettingsStore.DefaultAddSuffixToken;
        req.DeleteInput = false;
        req.SequenceRename = false;

        var args = Build(req);

        Assert.Equal("both", args[args.IndexOf("--suffix") + 1]);
        Assert.DoesNotContain("--delete-input", args);
        Assert.DoesNotContain("--sequence", args);
    }

    [Theory]
    [InlineData("width", "800", null, new[] { "--width", "800" })]
    [InlineData("height", null, "600", new[] { "--height", "600" })]
    [InlineData("height", "800", null, new[] { "--height", "" })]
    [InlineData("ratio", null, null, new[] { "-s", "" })]
    public void 尺寸模式各自传对应参数_未填原样传空串交给引擎判定(
        string mode, string width, string height, string[] expected)
    {
        var req = UpscaleRequest();
        req.ScaleMode = mode;
        req.ScaleText = null;
        req.WidthText = width ?? "";
        req.HeightText = height ?? "";

        var args = Build(req);

        var start = args.IndexOf(expected[0]);
        Assert.True(start >= 0);
        Assert.Equal(expected, args.GetRange(start, 2));
    }

    [Fact]
    public void 降噪未选中或档位表为空时传auto()
    {
        var req = UpscaleRequest();
        req.DenoiseIndex = -1;
        Assert.Equal("auto", Build(req)[Build(req).IndexOf("--denoise") + 1]);

        req = UpscaleRequest();
        req.DenoiseLevels = new List<int>();
        req.DenoiseIndex = 0;
        Assert.Equal("auto", Build(req)[Build(req).IndexOf("--denoise") + 1]);
    }

    [Fact]
    public void 降噪档位按模型可用档位取值并翻译为token()
    {
        var req = UpscaleRequest();
        req.DenoiseLevels = new List<int> { 0, 3, 1 };
        req.DenoiseIndex = 1;
        Assert.Equal("high", Build(req)[Build(req).IndexOf("--denoise") + 1]);

        req.DenoiseIndex = 0;
        Assert.Equal("none", Build(req)[Build(req).IndexOf("--denoise") + 1]);
    }

    [Fact]
    public void 输出格式为png时不传质量参数()
    {
        var req = UpscaleRequest();
        req.OutputFormatIndex = 1;

        var args = Build(req);

        Assert.Equal("png", args[args.IndexOf("-f") + 1]);
        Assert.DoesNotContain("-q", args);
    }

    [Theory]
    [InlineData(2, "webp")]
    [InlineData(3, "same")]
    public void 输出格式为webp或随输入时照传质量参数(int index, string token)
    {
        var req = UpscaleRequest();
        req.OutputFormatIndex = index;

        var args = Build(req);

        Assert.Equal(token, args[args.IndexOf("-f") + 1]);
        Assert.Equal("92", args[args.IndexOf("-q") + 1]);
    }

    [Fact]
    public void 格式转换模式用转换设置的文件处理三项且不传超分参数()
    {
        var req = new EngineArgsRequest
        {
            Input = @"C:\in\a.png",
            ConvertOnly = true,
            ModelId = "ignored",
            ModelsDir = @"C:\ignored",
            ScaleMode = "width",
            ScaleText = "4x",
            WidthText = "800",
            DenoiseIndex = 0,
            DenoiseLevels = new List<int> { 0 },
            Quality = 50,
            AddSuffix = "file",
            DeleteInput = false,
            SequenceRename = false,
            Convert = new FormatConvertSettings
            {
                TargetFormat = "jpg",
                OnExist = "rename",
                JpgQuality = 80,
                JpgSubsampling = "444",
                AddSuffix = "folder",
                DeleteInput = true,
                SequenceRename = false,
            },
        };

        var args = Build(req);

        Assert.Equal(new[]
        {
            "-i", @"C:\in\a.png",
            "--suffix", "folder", "--delete-input",
            "--convert-only", "-f", "jpg", "--on-exist", "rename",
            "-q", "80", "--subsampling", "444", "-v",
        }, args);
    }

    [Fact]
    public void 格式转换到png走透明通道参数且不传质量()
    {
        var req = new EngineArgsRequest
        {
            Input = @"C:\in\a.png",
            ConvertOnly = true,
            Convert = new FormatConvertSettings
            {
                TargetFormat = "png",
                OnExist = "skip",
                PngKeepAlpha = false,
            },
        };

        var args = Build(req);

        Assert.Equal(new[]
        {
            "-i", @"C:\in\a.png",
            "--suffix", "both",
            "--convert-only", "-f", "png", "--on-exist", "skip",
            "--png-alpha", "white", "-v",
        }, args);
    }

    [Fact]
    public void 格式转换到webp按无损开关二选一()
    {
        var lossless = new EngineArgsRequest
        {
            Input = "a.png",
            ConvertOnly = true,
            Convert = new FormatConvertSettings { TargetFormat = "webp", WebpLossless = true },
        };
        var losslessArgs = Build(lossless);
        Assert.Contains("--webp-lossless", losslessArgs);
        Assert.DoesNotContain("-q", losslessArgs);

        var lossy = new EngineArgsRequest
        {
            Input = "a.png",
            ConvertOnly = true,
            Convert = new FormatConvertSettings { TargetFormat = "webp", WebpLossless = false, WebpQuality = 75 },
        };
        var lossyArgs = Build(lossy);
        Assert.DoesNotContain("--webp-lossless", lossyArgs);
        Assert.Equal("75", lossyArgs[lossyArgs.IndexOf("-q") + 1]);
    }

    [Theory]
    [InlineData("width", "invalid_target_size", "请输入有效的目标宽度")]
    [InlineData("height", "invalid_target_size", "请输入有效的目标高度")]
    [InlineData("ratio", "invalid_target_size", "请输入有效的目标宽度")]
    [InlineData("ratio", "unsupported_scale", "请选择倍率")]
    [InlineData("ratio", "unknown_code", null)]
    [InlineData("ratio", null, null)]
    public void 预检错误码翻译为界面文案_其余交运行期报错(
        string scaleMode, string errorCode, string expected)
    {
        var req = new EngineArgsRequest { ScaleMode = scaleMode };

        Assert.Equal(expected, EngineArgs.PrecheckMessage(req, errorCode));
    }

    [Fact]
    public void 降噪档位与token互译()
    {
        Assert.Equal("auto", SettingsStore.DenoiseTokenOfLevel(-1));
        Assert.Equal("none", SettingsStore.DenoiseTokenOfLevel(0));
        Assert.Equal("low", SettingsStore.DenoiseTokenOfLevel(1));
        Assert.Equal("mid", SettingsStore.DenoiseTokenOfLevel(2));
        Assert.Equal("high", SettingsStore.DenoiseTokenOfLevel(3));

        Assert.Equal(-1, SettingsStore.DenoiseLevelOfToken("auto"));
        Assert.Equal(0, SettingsStore.DenoiseLevelOfToken("none"));
        Assert.Equal(3, SettingsStore.DenoiseLevelOfToken("high"));
        Assert.Equal(-2, SettingsStore.DenoiseLevelOfToken("bogus"));
    }

    [Fact]
    public void 下拉序号与token越界回退默认项()
    {
        Assert.Equal("jpg", SettingsStore.OutputFormatTokenAt(-1));
        Assert.Equal("png", SettingsStore.OutputFormatTokenAt(1));
        Assert.Equal("same", SettingsStore.OutputFormatTokenAt(3));
        Assert.Equal("jpg", SettingsStore.OutputFormatTokenAt(9));
        Assert.Equal(2, SettingsStore.OutputFormatIndexFrom("webp"));
        Assert.Equal(0, SettingsStore.OutputFormatIndexFrom("bogus"));

        Assert.Equal("lanczos", SettingsStore.DownFilterTokenAt(-1));
        Assert.Equal("bicubic", SettingsStore.DownFilterTokenAt(2));

        Assert.Equal("both", SettingsStore.AddSuffixTokenFrom("1"));
        Assert.Equal("none", SettingsStore.AddSuffixTokenFrom("0"));
        Assert.Equal("file", SettingsStore.AddSuffixTokenFrom("file"));
        Assert.Equal("both", SettingsStore.AddSuffixTokenFrom("bogus"));
        Assert.Equal(2, SettingsStore.AddSuffixIndexFrom("file"));
        Assert.Equal(0, SettingsStore.AddSuffixIndexFrom("1"));
    }

    [Fact]
    public void 开关下拉项与布尔互译_未选中才用回退值()
    {
        Assert.True(SettingsStore.SwitchEnabledFromIndex(0, false));
        Assert.False(SettingsStore.SwitchEnabledFromIndex(1, true));
        Assert.True(SettingsStore.SwitchEnabledFromIndex(-1, true));
        Assert.False(SettingsStore.SwitchEnabledFromIndex(2, false));
        Assert.Equal(0, SettingsStore.SwitchIndexFrom(true));
        Assert.Equal(1, SettingsStore.SwitchIndexFrom(false));
    }

    [Theory]
    [InlineData("abc", true)]
    [InlineData("", false)]
    [InlineData(" abc", false)]
    [InlineData("a=b", false)]
    [InlineData("a\nb", false)]
    public void 独立降噪槽的模型id只在能原样回读时建键(string modelId, bool expected)
    {
        Assert.Equal(expected, SettingsStore.IsDenoiseModelIdStorable(modelId));
    }
}

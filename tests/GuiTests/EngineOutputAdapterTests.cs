using Xunit;

namespace ImageUpscaleGui.Tests;

// 行协议/事件解析：结构化事件与引擎原始行 → 界面更新；退出码 → 界面文案
public class EngineOutputAdapterTests
{
    [Fact]
    public void 原始行原样进日志()
    {
        var adapter = new EngineOutputAdapter();

        var update = adapter.OnLine("汇总：成功 1 项");

        Assert.Equal("汇总：成功 1 项", update.LogLine);
        Assert.Null(update.ProgressValue);
        Assert.Null(update.ProgressText);
    }

    [Fact]
    public void 进度事件给进度值与进度文字_首两档前显示估算中()
    {
        var adapter = new EngineOutputAdapter();
        adapter.Begin();

        var zero = adapter.OnEvent(new EngineEvent { Kind = "progress", Done = 0, Total = 4 });
        Assert.Equal(0.0, zero.ProgressValue.Value);
        Assert.Null(zero.ProgressText);

        var first = adapter.OnEvent(new EngineEvent { Kind = "progress", Done = 1, Total = 4 });
        Assert.Equal(25.0, first.ProgressValue.Value);
        Assert.Equal("1/4 · 预计剩余 估算中…", first.ProgressText);

        var sameDone = adapter.OnEvent(new EngineEvent { Kind = "progress", Done = 1, Total = 4 });
        Assert.Equal(25.0, sameDone.ProgressValue.Value);
        Assert.Null(sameDone.ProgressText);

        var second = adapter.OnEvent(new EngineEvent { Kind = "progress", Done = 2, Total = 4 });
        Assert.Equal(50.0, second.ProgressValue.Value);
        Assert.StartsWith("2/4 · 预计剩余 ", second.ProgressText);
        Assert.DoesNotContain("估算中", second.ProgressText);
    }

    [Fact]
    public void 单项任务的进度文字用已完成除以总数()
    {
        var adapter = new EngineOutputAdapter();
        adapter.Begin();

        var update = adapter.OnEvent(new EngineEvent { Kind = "progress", Done = 1, Total = 1 });

        Assert.Equal(100.0, update.ProgressValue.Value);
        Assert.Equal("1/1", update.ProgressText);
    }

    [Fact]
    public void 任务完成事件收尾进度条()
    {
        var adapter = new EngineOutputAdapter();

        var update = adapter.OnEvent(new EngineEvent { Kind = "task_done" });

        Assert.Equal(100.0, update.ProgressValue.Value);
        Assert.Equal("完成", update.ProgressText);
        Assert.Null(update.LogLine);
    }

    [Fact]
    public void 逐文件事件按字段翻译为日志()
    {
        var adapter = new EngineOutputAdapter();

        Assert.Equal("✔ 成功：a.png",
            adapter.OnEvent(new EngineEvent { Kind = "file_done", Output = @"C:\out\a.png" }).LogLine);
        Assert.Equal("跳过：b.png",
            adapter.OnEvent(new EngineEvent { Kind = "file_skipped", Output = @"C:\out\b.png" }).LogLine);
        Assert.Equal(@"✘ 失败：C:\in\c.png",
            adapter.OnEvent(new EngineEvent
            {
                Kind = "file_failed", Code = "decode_failed", Path = @"C:\in\c.png",
                Message = @"decode image failed: C:\in\c.png",
            }).LogLine);
    }

    [Theory]
    [InlineData("inference_failed")]
    [InlineData("decode_failed")]
    [InlineData("encode_failed")]
    [InlineData("output_write_failed")]
    public void 已知四类失败码显示失败路径(string code)
    {
        var adapter = new EngineOutputAdapter();

        var update = adapter.OnEvent(new EngineEvent
        {
            Kind = "file_failed", Code = code, Path = @"C:\in\c.png",
            Message = @"cannot write output: C:\in\c.png",
        });

        Assert.Equal(@"✘ 失败：C:\in\c.png", update.LogLine);
        Assert.Null(update.ProgressValue);
    }

    [Theory]
    [InlineData("input_open_failed", @"cannot open input: C:\in\c.png")]
    [InlineData("input_read_failed", @"cannot read input: C:\in\c.png")]
    [InlineData("out_of_memory", @"out of memory: C:\in\c.png")]
    [InlineData("model_load_failed", @"model load failed: C:\in\c.png")]
    [InlineData("resize_failed", @"resize failed: C:\in\c.png")]
    public void 其余失败码原样显示引擎原始错误文本(string code, string message)
    {
        var adapter = new EngineOutputAdapter();

        var update = adapter.OnEvent(new EngineEvent
        {
            Kind = "file_failed", Code = code, Path = @"C:\in\c.png", Message = message,
        });

        Assert.Equal(message, update.LogLine);
        Assert.Null(update.ProgressValue);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("unknown_kind")]
    [InlineData("")]
    public void 错误事件与未知事件不产生界面更新(string kind)
    {
        var adapter = new EngineOutputAdapter();

        Assert.Null(adapter.OnEvent(new EngineEvent { Kind = kind, Code = "unsupported_scale" }));
    }

    [Fact]
    public void 事件JSON行按小写字段解析()
    {
        var progress = EngineEvent.FromJson("{\"kind\":\"progress\",\"done\":3,\"total\":9}");
        Assert.Equal("progress", progress.Kind);
        Assert.Equal(3, progress.Done);
        Assert.Equal(9, progress.Total);

        var error = EngineEvent.FromJson("{\"kind\":\"error\",\"code\":\"unsupported_scale\"}");
        Assert.Equal("error", error.Kind);
        Assert.Equal("unsupported_scale", error.Code);

        var fileDone = EngineEvent.FromJson("{\"kind\":\"file_done\",\"input\":\"in.png\",\"output\":\"out.png\"}");
        Assert.Equal("in.png", fileDone.Input);
        Assert.Equal("out.png", fileDone.Output);

        var fileFailed = EngineEvent.FromJson(
            "{\"kind\":\"file_failed\",\"code\":\"decode_failed\",\"path\":\"in.png\",\"message\":\"decode image failed: in.png\"}");
        Assert.Equal("file_failed", fileFailed.Kind);
        Assert.Equal("decode_failed", fileFailed.Code);
        Assert.Equal("in.png", fileFailed.Path);
        Assert.Equal("decode image failed: in.png", fileFailed.Message);
    }

    [Fact]
    public void 退出码翻译为界面文案()
    {
        Assert.Equal("处理完成", EngineExit.Summary(0));
        Assert.Equal("失败：参数错误", EngineExit.Summary(1));
        Assert.Equal("失败：模型或推理错误", EngineExit.Summary(2));
        Assert.Equal("失败：文件读取/写入错误", EngineExit.Summary(3));
        Assert.Equal("已取消", EngineExit.Summary(4));
        Assert.Equal("失败：引擎异常崩溃（退出码 7）", EngineExit.Summary(7));

        Assert.Equal("已取消", EngineExit.ProgressTextFor(4));
        Assert.Null(EngineExit.ProgressTextFor(0));
        Assert.Null(EngineExit.ProgressTextFor(2));
    }
}

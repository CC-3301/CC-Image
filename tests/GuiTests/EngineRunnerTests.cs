using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace CcImageGui.Tests;

// 引擎任务编排（启动、取消、汇总三条路径）：窗口只经 IEngineAdapter 调引擎，测试用假适配器注入事件流
public class EngineRunnerTests
{
    private static EngineRunItem Item(string name) => new()
    {
        Path = @"C:\in\" + name + ".png",
        Args = new[] { "-i", name },
        StartLog = $"开始：{name}.png（模型A）",
    };

    [Fact]
    public async Task 启动_成功项把事件与行落入界面回调并判定全部成功()
    {
        var engine = new FakeEngineAdapter();
        engine.Scripts.Add((onEvent, onOut, onErr) =>
        {
            onEvent(new EngineEvent { Kind = "progress", Done = 1, Total = 2 });
            onEvent(new EngineEvent { Kind = "file_done", Output = @"C:\out\a.png" });
            onEvent(new EngineEvent { Kind = "task_done" });
            onOut("汇总：成功 1 项");
            return 0;
        });
        var view = new RecordingRunView();
        var runner = new EngineRunner(engine, view);

        var result = await runner.RunAsync(new[] { Item("a") });

        Assert.True(result.AllSucceeded);
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.FailedIndex);
        Assert.Equal(new[] { "-i", "a" }, engine.RunCalls.Single());
        Assert.Equal(new[] { "开始：a.png（模型A）", "引擎退出码 0 —— 处理完成" }, view.Logs);
        Assert.Equal(new[] { 1 }, view.BegunItems);
        Assert.Empty(view.ProgressTexts);
        Assert.Contains(view.Updates, u => u.ProgressValue == 50);
        Assert.Contains(view.Updates, u => u.LogLine == "✔ 成功：a.png");
        Assert.Contains(view.Updates, u => u.ProgressValue == 100 && u.ProgressText == "完成");
        Assert.Contains(view.Updates, u => u.LogLine == "汇总：成功 1 项");
    }

    [Fact]
    public async Task 取消_引擎返回取消退出码时停止整批并记已取消()
    {
        var engine = new FakeEngineAdapter();
        engine.Scripts.Add((onEvent, onOut, onErr) => 4);
        var view = new RecordingRunView();
        var runner = new EngineRunner(engine, view);

        var result = await runner.RunAsync(new[] { Item("a"), Item("b") });

        Assert.False(result.AllSucceeded);
        Assert.True(result.Cancelled);
        Assert.Equal(1, result.CancelledIndex);
        Assert.Single(engine.RunCalls);
        Assert.Equal(new[]
        {
            "—— 第 1/2 项 ——", "开始：a.png（模型A）",
            "引擎退出码 4 —— 已取消",
            "已取消（第 1/2 项，剩余 1 项未处理）",
        }, view.Logs);
        Assert.Equal(new[] { "已取消" }, view.ProgressTexts);
    }

    [Fact]
    public async Task 取消_请求落在当前项运行期间时成功项也按取消停止整批()
    {
        var engine = new FakeEngineAdapter();
        EngineRunner runner = null;
        var view = new RecordingRunView();
        engine.Scripts.Add((onEvent, onOut, onErr) =>
        {
            // 取消请求发生在当前项运行期间，但引擎仍以退出码 0 返回
            runner.RequestCancel();
            return 0;
        });
        runner = new EngineRunner(engine, view);

        var result = await runner.RunAsync(new[] { Item("a"), Item("b") });

        Assert.False(result.AllSucceeded);
        Assert.True(result.Cancelled);
        Assert.Equal(1, result.CancelledIndex);
        Assert.Equal(1, engine.CancelCalls);
        Assert.Single(engine.RunCalls);
        Assert.Contains("已取消（第 1/2 项，剩余 1 项未处理）", view.Logs);
    }

    [Fact]
    public async Task 汇总_中途失败即停并记录失败项与剩余项()
    {
        var engine = new FakeEngineAdapter();
        engine.Scripts.Add((onEvent, onOut, onErr) => 0);
        engine.Scripts.Add((onEvent, onOut, onErr) => 2);
        engine.Scripts.Add((onEvent, onOut, onErr) => 0);
        var view = new RecordingRunView();
        var runner = new EngineRunner(engine, view);

        var result = await runner.RunAsync(new[] { Item("a"), Item("b"), Item("c") });

        Assert.False(result.AllSucceeded);
        Assert.False(result.Cancelled);
        Assert.Equal(2, result.FailedIndex);
        Assert.Equal(2, engine.RunCalls.Count);
        Assert.Equal(new[]
        {
            "—— 第 1/3 项 ——", "开始：a.png（模型A）",
            "引擎退出码 0 —— 处理完成",
            "—— 第 2/3 项 ——", "开始：b.png（模型A）",
            "引擎退出码 2 —— 失败：模型或推理错误",
            "失败：第 2/3 项 C:\\in\\b.png —— 失败：模型或推理错误（已停止，剩余 1 项未处理）",
        }, view.Logs);
        Assert.Equal(new[] { "第 2/3 项失败" }, view.ProgressTexts);
        Assert.Equal(new[] { 1, 2 }, view.BegunItems);
    }

    [Fact]
    public async Task 汇总_最后一项失败时文案不带剩余项()
    {
        var engine = new FakeEngineAdapter();
        engine.Scripts.Add((onEvent, onOut, onErr) => 3);
        var view = new RecordingRunView();
        var runner = new EngineRunner(engine, view);

        var result = await runner.RunAsync(new[] { Item("a") });

        Assert.False(result.AllSucceeded);
        Assert.Equal(1, result.FailedIndex);
        Assert.Equal(new[]
        {
            "开始：a.png（模型A）",
            "引擎退出码 3 —— 失败：文件读取/写入错误",
            "失败：第 1/1 项 C:\\in\\a.png —— 失败：文件读取/写入错误（已停止）",
        }, view.Logs);
        Assert.Equal(new[] { "第 1/1 项失败" }, view.ProgressTexts);
    }

    [Fact]
    public async Task 非图片文件项跳过不调引擎并写日志且进度按项推进()
    {
        var engine = new FakeEngineAdapter();
        engine.Scripts.Add((onEvent, onOut, onErr) => 0);
        var view = new RecordingRunView();
        var runner = new EngineRunner(engine, view);
        var skipped = new EngineRunItem
        {
            Path = @"C:\in\b.txt",
            Args = new[] { "-i", "b.txt" },
            StartLog = "开始：b.txt（模型A）",
        };

        var result = await runner.RunAsync(new[] { Item("a"), skipped });

        Assert.True(result.AllSucceeded);
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.FailedIndex);
        Assert.Single(engine.RunCalls);
        Assert.Equal(new[] { "-i", "a" }, engine.RunCalls[0]);
        Assert.Equal(new[]
        {
            "—— 第 1/2 项 ——", "开始：a.png（模型A）",
            "引擎退出码 0 —— 处理完成",
            "—— 第 2/2 项 ——",
            "已跳过：C:\\in\\b.txt（非图片文件）",
        }, view.Logs);
        Assert.Equal(new[] { 1, 2 }, view.BegunItems);
    }

    [Fact]
    public async Task 非图片文件单一项跳过时只写跳过日志且没有分隔头()
    {
        var engine = new FakeEngineAdapter();
        var view = new RecordingRunView();
        var runner = new EngineRunner(engine, view);
        var skipped = new EngineRunItem
        {
            Path = @"C:\in\b.mp4",
            Args = Array.Empty<string>(),
            StartLog = "开始：b.mp4（模型A）",
        };

        var result = await runner.RunAsync(new[] { skipped });

        Assert.True(result.AllSucceeded);
        Assert.Empty(engine.RunCalls);
        Assert.Equal(new[] { "已跳过：C:\\in\\b.mp4（非图片文件）" }, view.Logs);
        Assert.Equal(new[] { 1 }, view.BegunItems);
    }

    [Fact]
    public async Task 文件夹项即使名称带图片扩展名也照常调引擎()
    {
        var engine = new FakeEngineAdapter();
        engine.Scripts.Add((onEvent, onOut, onErr) => 0);
        var view = new RecordingRunView();
        var runner = new EngineRunner(engine, view);
        var folder = new EngineRunItem
        {
            Path = @"C:\in\cover.jpg",
            IsFolder = true,
            Args = new[] { "-i", "cover.jpg" },
            StartLog = "开始：cover.jpg（模型A）",
        };

        var result = await runner.RunAsync(new[] { folder });

        Assert.True(result.AllSucceeded);
        Assert.Single(engine.RunCalls);
        Assert.Equal(new[]
        {
            "开始：cover.jpg（模型A）",
            "引擎退出码 0 —— 处理完成",
        }, view.Logs);
    }
}

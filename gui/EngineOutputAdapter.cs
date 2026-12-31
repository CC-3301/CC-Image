using System.Diagnostics;
using System.IO;

namespace ImageUpscaleGui;

// 引擎事件/退出码 → 界面状态：事件字段翻译、进度与 ETA 计算、退出码文案集中在此，不引用 WPF 控件。
internal sealed class EngineLineUpdate
{
    public double? ProgressValue; // 非 null 则更新进度条
    public string ProgressText;   // 非 null 则更新进度文字
    public string LogLine;        // 非 null 则追加日志
}

internal sealed class EngineOutputAdapter
{
    private readonly Stopwatch _etaStopwatch = new();
    private int _etaLastDone;

    public void Begin()
    {
        _etaStopwatch.Restart();
        _etaLastDone = 0;
    }

    public void End() => _etaStopwatch.Stop();

    // 结构化事件 → 界面更新（kind 与字段名见 engine_api.h）
    public EngineLineUpdate OnEvent(EngineEvent ev)
    {
        switch (ev.Kind)
        {
            case "progress":
                return OnProgress(ev.Done, ev.Total);
            case "task_done":
                return new EngineLineUpdate { ProgressValue = 100, ProgressText = "完成" };
            case "file_done":
                return new EngineLineUpdate { LogLine = "✔ 成功：" + Path.GetFileName(ev.Output.Trim()) };
            case "file_skipped":
                return new EngineLineUpdate { LogLine = "跳过：" + Path.GetFileName(ev.Output.Trim()) };
            case "file_failed":
                return new EngineLineUpdate { LogLine = FailureLogLine(ev) };
            default:
                // error 事件：失败原因已由 stderr 错误行与退出码汇总呈现
                return null;
        }
    }

    // 逐文件失败：引擎识别过的四类失败码显示「✘ 失败：<路径>」，其余失败码原样显示引擎原始错误文本
    private static string FailureLogLine(EngineEvent ev)
        => ev.Code is "inference_failed" or "decode_failed" or "encode_failed" or "output_write_failed"
            ? "✘ 失败：" + ev.Path
            : ev.Message;

    // 引擎行回调的原始行（警告、明细、汇总）原样进日志
    public EngineLineUpdate OnLine(string line) => new EngineLineUpdate { LogLine = line };

    private EngineLineUpdate OnProgress(int d, int t)
    {
        var update = new EngineLineUpdate { ProgressValue = 100.0 * d / Math.Max(1, t) };
        if (d > _etaLastDone)
        {
            if (t <= 1)
            {
                update.ProgressText = $"{d}/{t}";
            }
            else
            {
                var avgSec = _etaStopwatch.Elapsed.TotalSeconds / d;
                var remain = TimeSpan.FromSeconds(avgSec * (t - d));
                var eta = d >= 2
                    ? $" · 预计剩余 {(remain.TotalHours >= 1 ? remain.ToString(@"h\:mm\:ss") : remain.ToString(@"mm\:ss"))}"
                    : " · 预计剩余 估算中…";
                update.ProgressText = $"{d}/{t}{eta}";
            }
            _etaLastDone = d;
        }
        return update;
    }
}

// 退出码 → 界面状态文案
internal static class EngineExit
{
    public const int Cancelled = 4;

    // 取消时进度文字的显示值；其余退出码返回 null（不改进度文字）
    public static string ProgressTextFor(int exitCode) => exitCode == Cancelled ? "已取消" : null;

    // 异常退出码（如 0xC0000005）翻译为崩溃提示
    public static string Summary(int exitCode) => exitCode switch
    {
        0 => "处理完成",
        1 => "失败：参数错误",
        2 => "失败：模型或推理错误",
        3 => "失败：文件读取/写入错误",
        4 => "已取消",
        _ => $"失败：引擎异常崩溃（退出码 {exitCode}）"
    };
}

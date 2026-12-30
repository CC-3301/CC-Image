using System.Diagnostics;
using System.IO;

namespace ImageUpscaleGui;

// 引擎行/退出码 → 界面状态：行协议解析、进度与 ETA 计算、退出码文案集中在此，不引用 WPF 控件。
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

    public EngineLineUpdate OnStdoutLine(string line)
    {
        if (line.StartsWith("progress "))
        {
            var parts = line.Split(' ');
            if (parts.Length == 2 && int.TryParse(parts[1].Split('/')[0], out var d)
                && int.TryParse(parts[1].Split('/')[1], out var t))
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
            return null;
        }
        if (line == "done")
            return new EngineLineUpdate { ProgressValue = 100, ProgressText = "完成" };
        if (line.EndsWith(" done"))
        {
            // 引擎成功行："<输入路径> -> <输出路径> done"（stdout，UTF-8）
            var body = line[..^5];
            var outPath = body.Split(" -> ")[^1];
            return new EngineLineUpdate { LogLine = "✔ 成功：" + Path.GetFileName(outPath.Trim()) };
        }
        if (line.EndsWith(" skipped (exists)"))
        {
            // 引擎跳过行（输出已存在）："<输入路径> -> <输出路径> skipped (exists)"（stdout，UTF-8）
            var body = line[..^17];
            var outPath = body.Split(" -> ")[^1];
            return new EngineLineUpdate { LogLine = "跳过：" + Path.GetFileName(outPath.Trim()) };
        }
        return new EngineLineUpdate { LogLine = line };
    }

    public EngineLineUpdate OnStderrLine(string line)
    {
        if (line.StartsWith("inference failed: ") || line.StartsWith("decode image failed: ")
            || line.StartsWith("encode image failed: ") || line.StartsWith("cannot write output: "))
            return new EngineLineUpdate { LogLine = "✘ 失败：" + line[(line.IndexOf(':') + 2)..] };
        return new EngineLineUpdate { LogLine = line };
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

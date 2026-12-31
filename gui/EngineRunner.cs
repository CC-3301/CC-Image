using System.Threading.Tasks;

namespace CcImageGui;

// 引擎运行编排的界面回调面：窗口实现并更新控件；ApplyUpdate 在引擎回调线程上调用，窗口自行切回 UI 线程
internal interface IEngineRunView
{
    void Log(string line);
    void ApplyUpdate(EngineLineUpdate update, int itemIndex, int total);
    void BeginItem(int itemIndex, int total);
    void SetProgressText(string text);
}

// 一次运行的一个输入项：输入路径、是否文件夹、拼好的引擎参数、每项开头写入日志的一行
internal sealed class EngineRunItem
{
    public string Path = "";
    public bool IsFolder;
    public string[] Args = Array.Empty<string>();
    public string StartLog = "";
}

// 整批运行的汇总结果
internal sealed class EngineRunResult
{
    public bool AllSucceeded = true;
    public bool Cancelled;
    public int CancelledIndex;
    public int FailedIndex;
}

// 引擎任务编排：逐项调引擎、翻译退出码、把事件流与汇总日志交给界面；不引用 WPF 类型
internal sealed class EngineRunner
{
    private readonly IEngineAdapter _engine;
    private readonly IEngineRunView _view;
    // 本批已请求取消：覆盖取消请求落在项切换间隙、当前项仍以退出码 0 结束的情况
    private bool _cancelRequested;

    public EngineRunner(IEngineAdapter engine, IEngineRunView view)
    {
        _engine = engine;
        _view = view;
    }

    // 取消请求：标记本批并通知引擎在检查点结束
    public void RequestCancel()
    {
        _cancelRequested = true;
        _engine.RequestCancel();
    }

    public async Task<EngineRunResult> RunAsync(IReadOnlyList<EngineRunItem> items)
    {
        _cancelRequested = false;
        var result = new EngineRunResult();
        var total = items.Count;
        for (var idx = 0; idx < total; idx++)
        {
            var k = idx + 1;
            var item = items[idx];
            if (total > 1)
                _view.Log($"—— 第 {k}/{total} 项 ——");
            // 非图片文件项在超分 / 转换时跳过：不调引擎、不写盘、不计失败，进度仍按 N 项推进并计入该项
            if (!item.IsFolder && !InputListLogic.IsImageFile(item.Path))
            {
                _view.Log($"已跳过：{item.Path}（非图片文件）");
                _view.BeginItem(k, total);
                continue;
            }
            _view.Log(item.StartLog);

            // 每项从 0 重新走引擎进度
            _view.BeginItem(k, total);
            var output = new EngineOutputAdapter();
            output.Begin();
            var index = k;
            var exitCode = await Task.Run(() => _engine.Run(
                item.Args,
                ev => _view.ApplyUpdate(output.OnEvent(ev), index, total),
                line => _view.ApplyUpdate(output.OnLine(line), index, total),
                line => _view.ApplyUpdate(output.OnLine(line), index, total)));
            output.End();

            _view.Log($"引擎退出码 {exitCode} —— {EngineExit.Summary(exitCode)}");

            if (exitCode == 0)
            {
                // 取消请求落在项切换间隙：当前项已成功返回，同样停止整批、跳过剩余项
                if (!_cancelRequested)
                    continue;
                exitCode = EngineExit.Cancelled;
            }

            result.AllSucceeded = false;
            var remaining = total - k;
            if (exitCode == EngineExit.Cancelled)
            {
                // 取消：停止整批、跳过剩余项，不计失败
                result.Cancelled = true;
                result.CancelledIndex = k;
                _view.SetProgressText(EngineExit.ProgressTextFor(exitCode));
                _view.Log(remaining > 0
                    ? $"已取消（第 {k}/{total} 项，剩余 {remaining} 项未处理）"
                    : $"已取消（第 {k}/{total} 项）");
                break;
            }

            // 失败即停：退出码非 0 且非 4
            result.FailedIndex = k;
            _view.SetProgressText($"第 {k}/{total} 项失败");
            _view.Log(remaining > 0
                ? $"失败：第 {k}/{total} 项 {item.Path} —— {EngineExit.Summary(exitCode)}（已停止，剩余 {remaining} 项未处理）"
                : $"失败：第 {k}/{total} 项 {item.Path} —— {EngineExit.Summary(exitCode)}（已停止）");
            break;
        }
        return result;
    }
}

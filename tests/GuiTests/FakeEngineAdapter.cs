using System.Collections.Generic;

namespace ImageUpscaleGui.Tests;

// 假引擎适配器：按脚本喂事件/行并返回预设退出码，记录收到的参数与取消请求
internal sealed class FakeEngineAdapter : IEngineAdapter
{
    public delegate int RunScript(Action<EngineEvent> onEvent, Action<string> onStdoutLine, Action<string> onStderrLine);

    public readonly List<string[]> RunCalls = new();
    public readonly List<string[]> CheckArgsCalls = new();
    public readonly List<string> ListedModelsDirs = new();
    public readonly List<RunScript> Scripts = new();
    public readonly List<string> CheckArgsResults = new();
    public List<ModelEntry> Models = new();
    public int CancelCalls;

    public List<ModelEntry> ListModels(string modelsDir)
    {
        ListedModelsDirs.Add(modelsDir);
        return Models;
    }

    public string CheckArgs(string[] args)
    {
        CheckArgsCalls.Add(args);
        var i = CheckArgsCalls.Count - 1;
        return i < CheckArgsResults.Count ? CheckArgsResults[i] : null;
    }

    public int Run(string[] args, Action<EngineEvent> onEvent, Action<string> onStdoutLine, Action<string> onStderrLine)
    {
        RunCalls.Add(args);
        var i = RunCalls.Count - 1;
        return i < Scripts.Count ? Scripts[i](onEvent, onStdoutLine, onStderrLine) : 0;
    }

    public void RequestCancel() => CancelCalls++;
}

// 记录型界面回调：把编排交给界面的日志、进度文字与事件更新逐条记下供断言
internal sealed class RecordingRunView : IEngineRunView
{
    public readonly List<string> Logs = new();
    public readonly List<string> ProgressTexts = new();
    public readonly List<EngineLineUpdate> Updates = new();
    public readonly List<int> BegunItems = new();
    private readonly object _gate = new();

    public void Log(string line)
    {
        lock (_gate) Logs.Add(line);
    }

    public void ApplyUpdate(EngineLineUpdate update, int itemIndex, int total)
    {
        lock (_gate) Updates.Add(update);
    }

    public void BeginItem(int itemIndex, int total)
    {
        lock (_gate) BegunItems.Add(itemIndex);
    }

    public void SetProgressText(string text)
    {
        lock (_gate) ProgressTexts.Add(text);
    }
}

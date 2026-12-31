namespace ImageUpscaleGui;

// 真实引擎适配器：转发到进程内 iu_engine.dll 的静态导入面（EngineClient）
internal sealed class EngineDllAdapter : IEngineAdapter
{
    public static readonly EngineDllAdapter Instance = new();

    public List<ModelEntry> ListModels(string modelsDir) => EngineClient.ListModels(modelsDir);

    public string CheckArgs(string[] args) => EngineClient.CheckArgs(args);

    public int Run(string[] args, Action<EngineEvent> onEvent,
                  Action<string> onStdoutLine, Action<string> onStderrLine)
        => EngineClient.Run(args, onEvent, onStdoutLine, onStderrLine);

    public void RequestCancel() => EngineClient.RequestCancel();
}

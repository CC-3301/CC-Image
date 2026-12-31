namespace ImageUpscaleGui;

// 引擎调用适配器：窗口逻辑只经本接口调引擎；真实实现转发 iu_engine.dll，测试可注入假适配器喂事件流
internal interface IEngineAdapter
{
    List<ModelEntry> ListModels(string modelsDir);
    string CheckArgs(string[] args);
    int Run(string[] args, Action<EngineEvent> onEvent,
            Action<string> onStdoutLine, Action<string> onStderrLine);
    void RequestCancel();
}

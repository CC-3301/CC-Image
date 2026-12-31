using System.Text.Json;

namespace ImageUpscaleGui;

// 引擎结构化事件（kind 与字段名同 engine_api.h 的事件 JSON）
public sealed class EngineEvent
{
    public string Kind = "";
    public string Code = "";
    public int Done;
    public int Total;
    public string Input = "";
    public string Output = "";
    public string Path = "";
    public string Message = "";

    // 事件行与模型清单行共用的反序列化选项：JSON 字段名小写，大小写不敏感
    public static readonly JsonSerializerOptions JsonOptions = new() { IncludeFields = true, PropertyNameCaseInsensitive = true };

    // 事件 JSON 行的唯一解析入口（行尾换行由调用方去掉）
    public static EngineEvent FromJson(string line)
        => JsonSerializer.Deserialize<EngineEvent>(line, JsonOptions);
}

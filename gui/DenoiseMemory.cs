namespace ImageUpscaleGui;

// 降噪档位记忆（内存态）：档位齐备的模型共用全局槽，档位不齐的模型各自写独立槽。
// 分槽规则只写在这里：齐备 → 全局槽；不齐且支持降噪 → 自己的独立槽（无记录则默认档）；不支持降噪 → 无槽。
internal sealed class DenoiseMemory
{
    private int _global = -1;
    private readonly Dictionary<string, int> _byModel = new();

    // 从已存设置恢复初值（退出时随 OnClosing 一次性落盘）
    public void LoadFrom(SettingsStore s)
    {
        _global = s.Denoise;
        _byModel.Clear();
        foreach (var kv in s.DenoiseByModel)
            _byModel[kv.Key] = kv.Value;
    }

    public int Read(ModelEntry m)
    {
        if (m.DenoiseComplete)
            return _global;
        if (m.HasOwnDenoiseSlot && _byModel.TryGetValue(m.Id, out var saved))
            return saved;
        return m.DefaultDenoiseLevel;
    }

    public void Write(ModelEntry m, int level)
    {
        if (m.DenoiseComplete)
            _global = level;
        else if (m.HasOwnDenoiseSlot)
            _byModel[m.Id] = level;
    }

    // 记忆值只在当前模型的可用集合内才采用；否则回退本模型的默认档，
    // 并把本模型正在用的那个槽规范化为生效值（只改本槽，其余槽原样保留）
    public int ResolveSelectedIndex(ModelEntry m, IList<int> availableLevels)
    {
        var remembered = Read(m);
        var index = availableLevels.IndexOf(remembered);
        if (index < 0)
        {
            remembered = m.DefaultDenoiseLevel;
            Write(m, remembered);
            index = availableLevels.IndexOf(remembered);
        }
        return index;
    }

    // 用户选档写回本模型该用的槽（不支持降噪的模型没有槽，不写）
    public void CommitSelection(ModelEntry m, IList<int> availableLevels, int selectedIndex)
    {
        if (selectedIndex < 0 || selectedIndex >= availableLevels.Count)
            return;
        Write(m, availableLevels[selectedIndex]);
    }

    // 落盘快照：全局槽写当前值，独立槽按已加载模型清单生成（没被用户碰过的模型
    // 写其默认档，键因此在 setting.ini 里总是可见）；键名按 ini 语法回读
    public void SaveTo(SettingsStore s, IEnumerable<ModelEntry> models)
    {
        s.Denoise = _global;
        foreach (var m in models)
            if (m.HasOwnDenoiseSlot && SettingsStore.IsDenoiseModelIdStorable(m.Id))
                s.DenoiseByModel[m.Id] = Read(m);
    }
}

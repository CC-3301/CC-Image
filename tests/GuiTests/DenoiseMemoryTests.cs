using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace ImageUpscaleGui.Tests;

// 降噪档位记忆：档位齐备（AUTO）的模型共用全局槽，档位不齐但支持降噪的模型用独立槽，不支持降噪的无槽
public class DenoiseMemoryTests
{
    private static ModelEntry Full(string id = "full") => new()
    {
        Id = id,
        DenoiseLevels = new List<int> { 0, 1, 2, 3 },
        DenoiseAuto = true,
    };

    private static ModelEntry Partial(string id = "partial") => new()
    {
        Id = id,
        DenoiseLevels = new List<int> { 0, 3 },
        DenoiseAuto = false,
    };

    private static ModelEntry NoDenoise(string id = "none") => new()
    {
        Id = id,
        DenoiseLevels = new List<int> { 0 },
        DenoiseAuto = false,
    };

    [Fact]
    public void 模型元数据给出默认档与分槽资格()
    {
        var full = Full();
        Assert.True(full.SupportsDenoise);
        Assert.Equal(-1, full.DefaultDenoiseLevel);
        Assert.False(full.HasOwnDenoiseSlot);
        Assert.Equal(new[] { -1, 0, 1, 2, 3 }, full.DenoiseOptions.ToArray());

        var partial = Partial();
        Assert.True(partial.SupportsDenoise);
        Assert.Equal(3, partial.DefaultDenoiseLevel);
        Assert.True(partial.HasOwnDenoiseSlot);
        Assert.Equal(new[] { 0, 3 }, partial.DenoiseOptions.ToArray());

        var none = NoDenoise();
        Assert.False(none.SupportsDenoise);
        Assert.Equal(0, none.DefaultDenoiseLevel);
        Assert.False(none.HasOwnDenoiseSlot);
        Assert.Equal(new[] { 0 }, none.DenoiseOptions.ToArray());
    }

    [Fact]
    public void 无记录时按模型默认档回退()
    {
        var memory = new DenoiseMemory();

        Assert.Equal(-1, memory.Read(Full()));
        Assert.Equal(3, memory.Read(Partial()));
        Assert.Equal(0, memory.Read(NoDenoise()));
    }

    [Fact]
    public void 写入按分槽规则落位()
    {
        var memory = new DenoiseMemory();
        var full = Full();
        var partial = Partial();
        var other = Partial("partial2");
        var none = NoDenoise();

        memory.Write(full, 2);
        memory.Write(partial, 0);
        memory.Write(none, 1);

        Assert.Equal(2, memory.Read(full));
        Assert.Equal(0, memory.Read(partial));
        Assert.Equal(3, memory.Read(other));
        Assert.Equal(0, memory.Read(none));
    }

    [Fact]
    public void 从已存设置恢复且落盘快照覆盖全局槽与各独立槽()
    {
        var saved = new SettingsStore { Denoise = 1 };
        saved.DenoiseByModel["partial"] = 0;

        var memory = new DenoiseMemory();
        memory.LoadFrom(saved);

        Assert.Equal(1, memory.Read(Full()));
        Assert.Equal(0, memory.Read(Partial()));
        Assert.Equal(0, memory.Read(NoDenoise()));

        memory.Write(Full(), 3);
        var untouched = Partial("partial3");
        var unstorable = Partial("bad=id");

        var target = new SettingsStore();
        memory.SaveTo(target, new[] { Full(), Partial(), NoDenoise(), untouched, unstorable });

        Assert.Equal(3, target.Denoise);
        Assert.Equal(0, target.DenoiseByModel["partial"]);
        Assert.Equal(3, target.DenoiseByModel["partial3"]);
        Assert.False(target.DenoiseByModel.ContainsKey("full"));
        Assert.False(target.DenoiseByModel.ContainsKey("none"));
        Assert.False(target.DenoiseByModel.ContainsKey("bad=id"));
    }

    [Fact]
    public void 记忆档不在可用集合时回退默认档并规范化本模型槽()
    {
        var saved = new SettingsStore { Denoise = 1 };
        saved.DenoiseByModel["partial"] = 1;
        saved.DenoiseByModel["partial2"] = 0;
        var memory = new DenoiseMemory();
        memory.LoadFrom(saved);

        var full = Full();
        var fullIndex = memory.ResolveSelectedIndex(full, new List<int> { -1, 0, 1, 2, 3 });
        Assert.Equal(2, fullIndex);

        // 全局槽里存了不可用的 5：回退默认档「自动」并写回全局槽
        memory.Write(full, 5);
        Assert.Equal(0, memory.ResolveSelectedIndex(full, new List<int> { -1, 0, 1, 2, 3 }));
        Assert.Equal(-1, memory.Read(full));

        // 独立槽里存了不可用的 1：回退本模型默认档 3，只改本槽
        var partial = Partial();
        Assert.Equal(1, memory.ResolveSelectedIndex(partial, new List<int> { 0, 3 }));
        Assert.Equal(3, memory.Read(partial));
        Assert.Equal(0, memory.Read(Partial("partial2")));
    }

    [Fact]
    public void 选档写回本模型该用的槽_越界序号忽略()
    {
        var memory = new DenoiseMemory();
        var full = Full();
        var partial = Partial();
        var levels = new List<int> { 0, 3 };

        memory.CommitSelection(partial, levels, 1);
        Assert.Equal(3, memory.Read(partial));
        memory.CommitSelection(partial, levels, -1);
        memory.CommitSelection(partial, levels, 2);
        Assert.Equal(3, memory.Read(partial));

        memory.CommitSelection(full, new List<int> { -1, 0, 1, 2, 3 }, 4);
        Assert.Equal(3, memory.Read(full));
        Assert.Equal(0, memory.Read(NoDenoise()));
    }
}

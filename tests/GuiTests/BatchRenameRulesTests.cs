using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace ImageUpscaleGui.Tests;

// 批量重命名规则：页签顺序、各类规则叠加（含整体大小写与扩展名）、校验与撞名、设置读写
public class BatchRenameRulesTests
{
    // 不存在的目录：避免磁盘上真实同名文件干扰撞名判定
    private static readonly string GhostDir =
        Path.Combine(Path.GetTempPath(), "iu-gui-tests-" + System.Guid.NewGuid().ToString("N"));

    private static BatchRenameInput Row(string name, string dir = null, bool isFolder = false)
        => new() { Name = name, Directory = dir ?? GhostDir, IsFolder = isFolder };

    private static Dictionary<string, bool> Tabs(params string[] enabled) => new()
    {
        [BatchRenameEvaluator.TabWhole] = enabled.Contains(BatchRenameEvaluator.TabWhole),
        [BatchRenameEvaluator.TabReplace] = enabled.Contains(BatchRenameEvaluator.TabReplace),
        [BatchRenameEvaluator.TabSeq] = enabled.Contains(BatchRenameEvaluator.TabSeq),
        [BatchRenameEvaluator.TabAdd] = enabled.Contains(BatchRenameEvaluator.TabAdd),
        [BatchRenameEvaluator.TabDelete] = enabled.Contains(BatchRenameEvaluator.TabDelete),
    };

    private static BatchRenamePlan Plan(BatchRenameRules rules, Dictionary<string, bool> tabs, params string[] names)
        => BatchRenameEvaluator.BuildPlan(names.Select(n => Row(n)).ToList(),
            BatchRenameEvaluator.DefaultTabOrder, tabs, rules);

    private static BatchRenamePlan PlanWithOrder(
        BatchRenameRules rules, string[] order, Dictionary<string, bool> tabs, params string[] names)
        => BatchRenameEvaluator.BuildPlan(names.Select(n => Row(n)).ToList(), order, tabs, rules);

    [Theory]
    [InlineData("seq, add, seq, bogus", "seq,add,whole,replace,del")]
    [InlineData("", "whole,replace,seq,add,del")]
    [InlineData(null, "whole,replace,seq,add,del")]
    public void 页签顺序只留已知项去重并补齐缺失项(string raw, string expected)
    {
        Assert.Equal(expected, BatchRenameEvaluator.NormalizeTabOrder(raw));
    }

    [Theory]
    [InlineData("a.b.c", "a.b", ".c")]
    [InlineData("a.", "a", ".")]
    [InlineData(".hidden", ".hidden", "")]
    [InlineData("noext", "noext", "")]
    public void 按最后一个点拆主体与扩展名(string name, string stem, string extension)
    {
        BatchRenameEvaluator.SplitName(name, out var actualStem, out var actualExtension);

        Assert.Equal(stem, actualStem);
        Assert.Equal(extension, actualExtension);
    }

    [Fact]
    public void 替换默认忽略大小写且替换文本按字面量()
    {
        var rules = new BatchRenameRules { ReplaceFind = "PHOTO", ReplaceWith = "b$1" };

        var plan = Plan(rules, Tabs(BatchRenameEvaluator.TabReplace), "photo-1.PNG");

        Assert.Equal("b$1-1.PNG", plan.Steps[0].NewName);
        Assert.Null(plan.Steps[0].Error);
        Assert.Equal(BatchRenameAction.Rename, plan.Steps[0].Action);
    }

    [Fact]
    public void 替换区分大小写时只命中同形文本()
    {
        var rules = new BatchRenameRules { ReplaceFind = "Photo", ReplaceWith = "pic", ReplaceCaseSensitive = true };

        var untouched = Plan(rules, Tabs(BatchRenameEvaluator.TabReplace), "photo.png").Steps[0];
        Assert.Equal("photo.png", untouched.NewName);
        Assert.Null(untouched.Error);
        Assert.Equal(BatchRenameAction.None, untouched.Action);

        var hit = Plan(rules, Tabs(BatchRenameEvaluator.TabReplace), "Photo.png").Steps[0];
        Assert.Equal("pic.png", hit.NewName);
        Assert.Equal(BatchRenameAction.Rename, hit.Action);
    }

    [Fact]
    public void 正则替换非法时记正则错误_合法时按正则替换()
    {
        var broken = new BatchRenameRules { ReplaceFind = "(", ReplaceWith = "x", ReplaceRegex = true };
        var brokenStep = Plan(broken, Tabs(BatchRenameEvaluator.TabReplace), "a.png").Steps[0];
        Assert.Equal("正则错误", brokenStep.Error);
        Assert.Equal(BatchRenameAction.None, brokenStep.Action);

        var valid = new BatchRenameRules { ReplaceFind = "a+", ReplaceWith = "x", ReplaceRegex = true };
        Assert.Equal("x12.png", Plan(valid, Tabs(BatchRenameEvaluator.TabReplace), "aaa12.png").Steps[0].NewName);

        var caseSensitive = new BatchRenameRules
        {
            ReplaceFind = "A+", ReplaceWith = "x", ReplaceRegex = true, ReplaceCaseSensitive = true,
        };
        Assert.Equal("aaa.png", Plan(caseSensitive, Tabs(BatchRenameEvaluator.TabReplace), "aaa.png").Steps[0].NewName);
    }

    [Fact]
    public void 序号按起始步长补零并保留原主体()
    {
        var rules = new BatchRenameRules
        {
            SeqTemplate = "#—<SELF>", SeqStart = 1, SeqStep = 2, SeqPad = true, SeqDigits = 3,
        };

        var plan = Plan(rules, Tabs(BatchRenameEvaluator.TabSeq), "photo.png", "cat.png");

        Assert.Equal("001—photo.png", plan.Steps[0].NewName);
        Assert.Equal("003—cat.png", plan.Steps[1].NewName);
    }

    [Fact]
    public void 序号不补零时直接写数值_空模板不改名()
    {
        var rules = new BatchRenameRules { SeqTemplate = "pic_#", SeqStart = 5, SeqStep = 1, SeqPad = false };

        var plan = Plan(rules, Tabs(BatchRenameEvaluator.TabSeq), "a.png", "b.png");
        Assert.Equal("pic_5.png", plan.Steps[0].NewName);
        Assert.Equal("pic_6.png", plan.Steps[1].NewName);

        var emptyTemplate = new BatchRenameRules { SeqTemplate = "" };
        var unchanged = Plan(emptyTemplate, Tabs(BatchRenameEvaluator.TabSeq), "a.png").Steps[0];
        Assert.Equal("a.png", unchanged.NewName);
        Assert.Equal(BatchRenameAction.None, unchanged.Action);
    }

    [Fact]
    public void 添加规则先前后缀再按位插入且位置越界钳到末尾()
    {
        var rules = new BatchRenameRules
        {
            AddPrefix = "pre_", AddSuffix = "_suf", AddByPos = true, AddPos = 2, AddPosText = "X",
        };

        Assert.Equal("prXe_abcd_suf.png",
            Plan(rules, Tabs(BatchRenameEvaluator.TabAdd), "abcd.png").Steps[0].NewName);

        rules.AddPos = 99;
        Assert.Equal("pre_abcd_sufX.png",
            Plan(rules, Tabs(BatchRenameEvaluator.TabAdd), "abcd.png").Steps[0].NewName);
    }

    [Fact]
    public void 删除规则先删关键字再按位置删且数量越界钳到串尾()
    {
        var rules = new BatchRenameRules { DelKeyword = "x", DelByPos = true, DelPos = 2, DelCount = 2 };

        Assert.Equal("145.png", Plan(rules, Tabs(BatchRenameEvaluator.TabDelete), "1x2345.png").Steps[0].NewName);

        var tail = new BatchRenameRules { DelByPos = true, DelPos = 3, DelCount = 99 };
        Assert.Equal("12.png", Plan(tail, Tabs(BatchRenameEvaluator.TabDelete), "12345.png").Steps[0].NewName);
    }

    [Fact]
    public void 页签按给定顺序叠加()
    {
        var rules = new BatchRenameRules
        {
            ReplaceFind = "7", ReplaceWith = "X",
            SeqTemplate = "#_<SELF>", SeqStart = 7, SeqStep = 1, SeqPad = false,
        };
        var both = Tabs(BatchRenameEvaluator.TabReplace, BatchRenameEvaluator.TabSeq);

        var replaceThenSeq = BatchRenameEvaluator.BuildPlan(
            new[] { Row("a.png") },
            new[] { BatchRenameEvaluator.TabReplace, BatchRenameEvaluator.TabSeq },
            both, rules);
        Assert.Equal("7_a.png", replaceThenSeq.Steps[0].NewName);

        var seqThenReplace = BatchRenameEvaluator.BuildPlan(
            new[] { Row("a.png") },
            new[] { BatchRenameEvaluator.TabSeq, BatchRenameEvaluator.TabReplace },
            both, rules);
        Assert.Equal("X_a.png", seqThenReplace.Steps[0].NewName);
    }

    [Fact]
    public void 新名为空含非法字符或保留设备名时不合格()
    {
        var emptied = new BatchRenameRules { DelKeyword = "abc" };
        var emptyStep = Plan(emptied, Tabs(BatchRenameEvaluator.TabDelete), "abc.png").Steps[0];
        Assert.Equal("新名为空", emptyStep.Error);
        Assert.Equal(BatchRenameAction.None, emptyStep.Action);

        var illegal = new BatchRenameRules { AddPrefix = "a*b" };
        var illegalStep = Plan(illegal, Tabs(BatchRenameEvaluator.TabAdd), "x.png").Steps[0];
        Assert.Equal("含非法字符", illegalStep.Error);
        Assert.Equal(BatchRenameAction.None, illegalStep.Action);

        var reserved = Plan(new BatchRenameRules(), Tabs(), "con.png").Steps[0];
        Assert.Equal("含非法字符", reserved.Error);
        Assert.Equal(BatchRenameAction.None, reserved.Action);
    }

    [Fact]
    public void 仅大小写不同的改名走绕道处置()
    {
        var rules = new BatchRenameRules { ReplaceFind = "Photo", ReplaceWith = "photo", ReplaceCaseSensitive = true };

        var step = Plan(rules, Tabs(BatchRenameEvaluator.TabReplace), "Photo.png").Steps[0];

        Assert.Equal("photo.png", step.NewName);
        Assert.Null(step.Error);
        Assert.Equal(BatchRenameAction.RenameCaseOnly, step.Action);
    }

    [Fact]
    public void 同批撞名与目标是列表中另一项原名都判目标已存在()
    {
        var replace = new BatchRenameRules { ReplaceFind = "c", ReplaceWith = "b", ReplaceCaseSensitive = true };
        var collision = Plan(replace, Tabs(BatchRenameEvaluator.TabReplace), "cat.png", "bat.png");
        Assert.Equal("同批撞名", collision.Steps[0].Error);
        Assert.Equal(BatchRenameAction.None, collision.Steps[0].Action);
        Assert.Null(collision.Steps[1].Error);
        Assert.Equal(BatchRenameAction.None, collision.Steps[1].Action);

        var addPrefix = new BatchRenameRules { AddPrefix = "b" };
        var hitsOriginal = Plan(addPrefix, Tabs(BatchRenameEvaluator.TabAdd), "a.png", "ba.png");
        Assert.Equal("ba.png", hitsOriginal.Steps[0].NewName);
        Assert.Equal("目标已存在", hitsOriginal.Steps[0].Error);
        Assert.Equal(BatchRenameAction.None, hitsOriginal.Steps[0].Action);
        Assert.Equal("bba.png", hitsOriginal.Steps[1].NewName);
        Assert.Equal(BatchRenameAction.Rename, hitsOriginal.Steps[1].Action);
    }

    [Fact]
    public void 磁盘上目标已存在时未开覆盖判目标已存在()
    {
        var dir = Directory.CreateTempSubdirectory("iu-gui-tests-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "target.png"), "x");
            var rules = new BatchRenameRules { ReplaceFind = "src", ReplaceWith = "target" };

            var plan = BatchRenameEvaluator.BuildPlan(
                new[] { Row("src.png", dir) },
                BatchRenameEvaluator.DefaultTabOrder,
                Tabs(BatchRenameEvaluator.TabReplace),
                rules);

            Assert.Equal("target.png", plan.Steps[0].NewName);
            Assert.Equal("目标已存在", plan.Steps[0].Error);
            Assert.Equal(BatchRenameAction.None, plan.Steps[0].Action);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void 设置缺键时回退默认值()
    {
        var rules = new BatchRenameRules();
        rules.LoadIni(new Dictionary<string, string>());

        Assert.Equal("whole,replace,seq,add,del", rules.TabOrder);
        Assert.False(rules.WholeEnabled);
        Assert.False(rules.ReplaceEnabled);
        Assert.False(rules.SeqEnabled);
        Assert.False(rules.AddEnabled);
        Assert.False(rules.DeleteEnabled);
        Assert.Equal("", rules.WholeName);
        Assert.Equal("", rules.WholeExt);
        Assert.Equal("", rules.WholeExtCustom);
        Assert.Equal("#", rules.SeqTemplate);
        Assert.Equal(1, rules.SeqStart);
        Assert.Equal(1, rules.SeqStep);
        Assert.Equal(3, rules.SeqDigits);
        Assert.False(rules.SeqPad);
        Assert.Equal(BatchRenameRules.DefaultSeqPresets, rules.SeqPresets);
        Assert.Equal(1, rules.AddPos);
        Assert.Equal(1, rules.DelPos);
        Assert.Equal(1, rules.DelCount);
        Assert.False(rules.ClearAfter);
        Assert.False(rules.Overwrite);
    }

    [Fact]
    public void 设置非法值回退或钳到边界()
    {
        var rules = new BatchRenameRules();
        rules.LoadIni(new Dictionary<string, string>
        {
            ["LastBatchRenameTabOrder"] = "seq,seq,bogus",
            ["LastBatchRenameReplaceEnabled"] = "0",
            ["LastBatchRenameWholeName"] = "bogus",
            ["LastBatchRenameWholeExt"] = "junk",
            ["LastBatchRenameSeqDigits"] = "99",
            ["LastBatchRenameSeqStep"] = "0",
            ["LastBatchRenameSeqStart"] = "-5",
            ["LastBatchRenameDeleteCount"] = "bad",
            ["LastBatchRenameSeqPresets"] = "not json",
        });

        Assert.Equal("seq,whole,replace,add,del", rules.TabOrder);
        Assert.False(rules.ReplaceEnabled);
        Assert.Equal("", rules.WholeName);
        Assert.Equal("", rules.WholeExt);
        Assert.Equal(9, rules.SeqDigits);
        Assert.Equal(1, rules.SeqStep);
        Assert.Equal(0, rules.SeqStart);
        Assert.Equal(1, rules.DelCount);
        Assert.Equal(BatchRenameRules.DefaultSeqPresets, rules.SeqPresets);

        var emptyPresets = new BatchRenameRules();
        emptyPresets.LoadIni(new Dictionary<string, string> { ["LastBatchRenameSeqPresets"] = "[]" });
        Assert.Empty(emptyPresets.SeqPresets);
    }

    [Fact]
    public void 设置写出后可原样读回()
    {
        var original = new BatchRenameRules
        {
            TabOrder = "seq,add,whole,replace,del",
            WholeEnabled = true,
            ReplaceEnabled = false,
            SeqEnabled = false,
            AddEnabled = true,
            DeleteEnabled = false,
            WholeName = "title",
            WholeExt = "custom",
            WholeExtCustom = "JPG",
            ReplaceFind = "old",
            ReplaceWith = "new",
            ReplaceRegex = true,
            ReplaceCaseSensitive = true,
            SeqTemplate = "#_<SELF>",
            SeqStart = 5,
            SeqStep = 3,
            SeqDigits = 4,
            SeqPad = true,
            SeqPresets = new List<string> { "x", "y" },
            AddPrefix = "pre_",
            AddSuffix = "_suf",
            AddByPos = true,
            AddPos = 2,
            AddPosText = "mid",
            DelKeyword = "kw",
            DelByPos = true,
            DelPos = 3,
            DelCount = 2,
            ClearAfter = true,
            Overwrite = true,
        };
        var sb = new StringBuilder();
        original.AppendIni(sb);

        var map = new Dictionary<string, string>();
        foreach (var line in sb.ToString().Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            var eq = trimmed.IndexOf('=');
            if (eq > 0) map[trimmed.Substring(0, eq)] = trimmed.Substring(eq + 1);
        }

        var loaded = new BatchRenameRules();
        loaded.LoadIni(map);

        Assert.Equal(original.TabOrder, loaded.TabOrder);
        Assert.True(loaded.WholeEnabled);
        Assert.False(loaded.ReplaceEnabled);
        Assert.Equal("title", loaded.WholeName);
        Assert.Equal("custom", loaded.WholeExt);
        Assert.Equal("JPG", loaded.WholeExtCustom);
        Assert.False(loaded.SeqEnabled);
        Assert.True(loaded.AddEnabled);
        Assert.False(loaded.DeleteEnabled);
        Assert.Equal(original.ReplaceFind, loaded.ReplaceFind);
        Assert.Equal(original.ReplaceWith, loaded.ReplaceWith);
        Assert.True(loaded.ReplaceRegex);
        Assert.True(loaded.ReplaceCaseSensitive);
        Assert.Equal(original.SeqTemplate, loaded.SeqTemplate);
        Assert.Equal(5, loaded.SeqStart);
        Assert.Equal(3, loaded.SeqStep);
        Assert.Equal(4, loaded.SeqDigits);
        Assert.True(loaded.SeqPad);
        Assert.Equal(original.SeqPresets, loaded.SeqPresets);
        Assert.Equal(original.AddPrefix, loaded.AddPrefix);
        Assert.Equal(original.AddSuffix, loaded.AddSuffix);
        Assert.True(loaded.AddByPos);
        Assert.Equal(2, loaded.AddPos);
        Assert.Equal(original.AddPosText, loaded.AddPosText);
        Assert.Equal(original.DelKeyword, loaded.DelKeyword);
        Assert.True(loaded.DelByPos);
        Assert.Equal(3, loaded.DelPos);
        Assert.Equal(2, loaded.DelCount);
        Assert.True(loaded.ClearAfter);
        Assert.True(loaded.Overwrite);
    }

    [Fact]
    public void 默认页签顺序整体在首位且全部不勾选()
    {
        Assert.Equal("whole,replace,seq,add,del", BatchRenameRules.DefaultTabOrder);
        var rules = new BatchRenameRules();
        Assert.False(rules.WholeEnabled);
        Assert.False(rules.ReplaceEnabled);
        Assert.False(rules.SeqEnabled);
        Assert.False(rules.AddEnabled);
        Assert.False(rules.DeleteEnabled);
    }

    [Fact]
    public void 整体文件名规则按大写小写与单词首字母大写转换()
    {
        var upper = new BatchRenameRules { WholeName = BatchRenameEvaluator.WholeUpper };
        Assert.Equal("MIXED CASE.JPG",
            Plan(upper, Tabs(BatchRenameEvaluator.TabWhole), "Mixed Case.JPG").Steps[0].NewName);

        var lower = new BatchRenameRules { WholeName = BatchRenameEvaluator.WholeLower };
        Assert.Equal("mixed case.JPG",
            Plan(lower, Tabs(BatchRenameEvaluator.TabWhole), "Mixed Case.JPG").Steps[0].NewName);

        var title = new BatchRenameRules { WholeName = BatchRenameEvaluator.WholeTitle };
        Assert.Equal("Hello World-Foo_Bar2.abc",
            Plan(title, Tabs(BatchRenameEvaluator.TabWhole), "hello WORLD-foo_bar2.abc").Steps[0].NewName);
        Assert.Equal("中文Abc 测试Def.txt",
            Plan(title, Tabs(BatchRenameEvaluator.TabWhole), "中文abc 测试DEF.txt").Steps[0].NewName);
    }

    [Fact]
    public void 整体扩展名规则按大写小写与自定义扩展名转换()
    {
        var upper = new BatchRenameRules { WholeExt = BatchRenameEvaluator.WholeUpper };
        var tabWhole = Tabs(BatchRenameEvaluator.TabWhole);
        Assert.Equal("photo.HEIC", Plan(upper, tabWhole, "photo.heic").Steps[0].NewName);
        Assert.Equal("README", Plan(upper, tabWhole, "README").Steps[0].NewName);
        // 整体未勾选时扩展名规则不生效
        Assert.Equal("photo.heic", Plan(upper, Tabs(BatchRenameEvaluator.TabReplace), "photo.heic").Steps[0].NewName);

        var lower = new BatchRenameRules { WholeExt = BatchRenameEvaluator.WholeLower };
        Assert.Equal("photo.png", Plan(lower, tabWhole, "photo.PNG").Steps[0].NewName);

        var custom = new BatchRenameRules
        {
            WholeExt = BatchRenameEvaluator.WholeCustom,
            WholeExtCustom = "  ..mp4 ",
        };
        Assert.Equal("clip.mp4", Plan(custom, tabWhole, "clip.mov").Steps[0].NewName);
        var noExt = Plan(custom, tabWhole, "README");
        Assert.Equal("README.mp4", noExt.Steps[0].NewName);
        Assert.Null(noExt.Steps[0].Error);

        var blank = new BatchRenameRules
        {
            WholeExt = BatchRenameEvaluator.WholeCustom,
            WholeExtCustom = " ... ",
        };
        var unchanged = Plan(blank, tabWhole, "clip.mov");
        Assert.Equal("clip.mov", unchanged.Steps[0].NewName);
        Assert.Equal(BatchRenameAction.None, unchanged.Steps[0].Action);

        var illegal = new BatchRenameRules
        {
            WholeExt = BatchRenameEvaluator.WholeCustom,
            WholeExtCustom = "jp/g",
        };
        Assert.Equal("含非法字符", Plan(illegal, tabWhole, "clip.mov").Steps[0].Error);
    }

    [Fact]
    public void 整体页规则按页签顺序与其它规则叠加()
    {
        var rules = new BatchRenameRules
        {
            WholeName = BatchRenameEvaluator.WholeUpper,
            AddPrefix = "pre_",
        };
        var tabs = Tabs(BatchRenameEvaluator.TabWhole, BatchRenameEvaluator.TabAdd);
        var wholeFirst = PlanWithOrder(rules, new[]
        {
            BatchRenameEvaluator.TabWhole, BatchRenameEvaluator.TabAdd, BatchRenameEvaluator.TabReplace,
            BatchRenameEvaluator.TabSeq, BatchRenameEvaluator.TabDelete,
        }, tabs, "abc.txt");
        Assert.Equal("pre_ABC.txt", wholeFirst.Steps[0].NewName);

        var addFirst = PlanWithOrder(rules, new[]
        {
            BatchRenameEvaluator.TabAdd, BatchRenameEvaluator.TabWhole, BatchRenameEvaluator.TabReplace,
            BatchRenameEvaluator.TabSeq, BatchRenameEvaluator.TabDelete,
        }, tabs, "abc.txt");
        Assert.Equal("PRE_ABC.txt", addFirst.Steps[0].NewName);

        var disabled = Plan(rules, Tabs(BatchRenameEvaluator.TabAdd), "abc.txt");
        Assert.Equal("pre_abc.txt", disabled.Steps[0].NewName);
    }

    [Fact]
    public void 文件夹名称整体当主体且不应用扩展名规则()
    {
        var rules = new BatchRenameRules
        {
            WholeName = BatchRenameEvaluator.WholeLower,
            WholeExt = BatchRenameEvaluator.WholeCustom,
            WholeExtCustom = "jpg",
        };
        var plan = BatchRenameEvaluator.BuildPlan(
            new List<BatchRenameInput> { Row("My.Folder", isFolder: true), Row("My.Photo") },
            BatchRenameEvaluator.DefaultTabOrder,
            Tabs(BatchRenameEvaluator.TabWhole),
            rules);

        Assert.Equal("my.folder", plan.Steps[0].NewName);
        Assert.True(plan.Steps[0].IsFolder);
        Assert.Equal("my.jpg", plan.Steps[1].NewName);
        Assert.False(plan.Steps[1].IsFolder);
    }

    [Fact]
    public void 文件夹改名走目录改名并可撤销()
    {
        var root = Path.Combine(Path.GetTempPath(), "iu-br-folder-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "old_folder"));
        try
        {
            var rules = new BatchRenameRules { AddSuffix = "_x" };
            var plan = BatchRenameEvaluator.BuildPlan(
                new List<BatchRenameInput> { Row("old_folder", root, isFolder: true) },
                BatchRenameEvaluator.DefaultTabOrder,
                Tabs(BatchRenameEvaluator.TabAdd),
                rules);
            Assert.Null(plan.Steps[0].Error);
            Assert.Equal(BatchRenameAction.Rename, plan.Steps[0].Action);

            var exec = BatchRenameExecutor.Execute(plan);
            Assert.Equal(1, exec.Succeeded);
            Assert.Equal(0, exec.Failed);
            Assert.True(Directory.Exists(Path.Combine(root, "old_folder_x")));
            Assert.False(Directory.Exists(Path.Combine(root, "old_folder")));

            var undo = BatchRenameExecutor.Undo(exec.UndoEntries);
            Assert.Equal(1, undo.Succeeded);
            Assert.True(Directory.Exists(Path.Combine(root, "old_folder")));
            Assert.False(Directory.Exists(Path.Combine(root, "old_folder_x")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void 文件夹仅大小写改名走绕道并可撤销()
    {
        var root = Path.Combine(Path.GetTempPath(), "iu-br-folder-case-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "CaseDir"));
        try
        {
            var rules = new BatchRenameRules { WholeName = BatchRenameEvaluator.WholeLower };
            var plan = BatchRenameEvaluator.BuildPlan(
                new List<BatchRenameInput> { Row("CaseDir", root, isFolder: true) },
                BatchRenameEvaluator.DefaultTabOrder,
                Tabs(BatchRenameEvaluator.TabWhole),
                rules);
            Assert.Equal(BatchRenameAction.RenameCaseOnly, plan.Steps[0].Action);

            var exec = BatchRenameExecutor.Execute(plan);
            Assert.Equal(1, exec.Succeeded);
            Assert.Equal("casedir", Directory.GetDirectories(root).Select(Path.GetFileName).Single());

            var undo = BatchRenameExecutor.Undo(exec.UndoEntries);
            Assert.Equal(1, undo.Succeeded);
            Assert.Equal("CaseDir", Directory.GetDirectories(root).Select(Path.GetFileName).Single());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ImageUpscaleGui;

// 批量重命名窗口的规则与持久化：字段、默认值、setting.ini 读写与校验只在此处维护
public sealed class BatchRenameRules
{
    // 默认取值（仅此处维护）
    internal const string DefaultTabOrder = BatchRenameEvaluator.TabWhole + "," + BatchRenameEvaluator.TabReplace
        + "," + BatchRenameEvaluator.TabSeq + "," + BatchRenameEvaluator.TabAdd + "," + BatchRenameEvaluator.TabDelete;
    internal const string DefaultSeqTemplate = "#";
    internal static readonly string[] DefaultSeqPresets = { "#", "#. <SELF>", "#—<SELF>", "#_<SELF>", "pic_#", "file_#" };

    // 页签顺序、启用勾选与序号预设列表（跨重启记忆）；页签默认全部不勾选
    public string TabOrder = DefaultTabOrder;
    public bool WholeEnabled;
    public bool ReplaceEnabled;
    public bool SeqEnabled;
    public bool AddEnabled;
    public bool DeleteEnabled;
    public List<string> SeqPresets = new(DefaultSeqPresets);

    // 整体页：文件名与扩展名各一组单选，空串表示留空
    public string WholeName = "";
    public string WholeExt = "";
    public string WholeExtCustom = "";

    public string ReplaceFind = "";
    public string ReplaceWith = "";
    public bool ReplaceRegex;
    public bool ReplaceCaseSensitive;

    public string SeqTemplate = DefaultSeqTemplate;
    public int SeqStart = 1;
    public int SeqStep = 1;
    public int SeqDigits = 3;
    public bool SeqPad;

    public string AddPrefix = "";
    public string AddSuffix = "";
    public bool AddByPos;
    public int AddPos = 1;
    public string AddPosText = "";

    public string DelKeyword = "";
    public bool DelByPos;
    public int DelPos = 1;
    public int DelCount = 1;

    public bool ClearAfter;
    public bool Overwrite;

    // 从 setting.ini 键值表载入：缺键/非法值静默回退默认，越界数值钳到边界
    public void LoadIni(IReadOnlyDictionary<string, string> map)
    {
        TabOrder = BatchRenameEvaluator.NormalizeTabOrder(
            map.TryGetValue("LastBatchRenameTabOrder", out var v) ? v : DefaultTabOrder);
        // 勾选默认关：只有明确写 "1" 才算开
        WholeEnabled = map.TryGetValue("LastBatchRenameWholeEnabled", out v) && v == "1";
        ReplaceEnabled = map.TryGetValue("LastBatchRenameReplaceEnabled", out v) && v == "1";
        SeqEnabled = map.TryGetValue("LastBatchRenameSeqEnabled", out v) && v == "1";
        AddEnabled = map.TryGetValue("LastBatchRenameAddEnabled", out v) && v == "1";
        DeleteEnabled = map.TryGetValue("LastBatchRenameDeleteEnabled", out v) && v == "1";
        WholeName = map.TryGetValue("LastBatchRenameWholeName", out v) && IsWholeName(v) ? v : "";
        WholeExt = map.TryGetValue("LastBatchRenameWholeExt", out v) && IsWholeExt(v) ? v : "";
        WholeExtCustom = map.TryGetValue("LastBatchRenameWholeExtCustom", out v) ? v : "";
        ReplaceFind = map.TryGetValue("LastBatchRenameReplaceFind", out v) ? v : "";
        ReplaceWith = map.TryGetValue("LastBatchRenameReplaceWith", out v) ? v : "";
        ReplaceRegex = map.TryGetValue("LastBatchRenameReplaceRegex", out v) && v == "1";
        ReplaceCaseSensitive = map.TryGetValue("LastBatchRenameReplaceCaseSensitive", out v) && v == "1";
        SeqTemplate = map.TryGetValue("LastBatchRenameSeqTemplate", out v) ? v : DefaultSeqTemplate;
        SeqStart = TryRangedInt(map, "LastBatchRenameSeqStart", 1, 0, int.MaxValue);
        SeqStep = TryRangedInt(map, "LastBatchRenameSeqStep", 1, 1, int.MaxValue);
        SeqDigits = TryRangedInt(map, "LastBatchRenameSeqDigits", 3, 1, 9);
        SeqPad = map.TryGetValue("LastBatchRenameSeqPad", out v) && v == "1";
        SeqPresets = PresetsFrom(map.TryGetValue("LastBatchRenameSeqPresets", out v) ? v : null);
        AddPrefix = map.TryGetValue("LastBatchRenameAddPrefix", out v) ? v : "";
        AddSuffix = map.TryGetValue("LastBatchRenameAddSuffix", out v) ? v : "";
        AddByPos = map.TryGetValue("LastBatchRenameAddByPos", out v) && v == "1";
        AddPos = TryRangedInt(map, "LastBatchRenameAddPos", 1, 0, int.MaxValue);
        AddPosText = map.TryGetValue("LastBatchRenameAddPosText", out v) ? v : "";
        DelKeyword = map.TryGetValue("LastBatchRenameDeleteKeyword", out v) ? v : "";
        DelByPos = map.TryGetValue("LastBatchRenameDeleteByPos", out v) && v == "1";
        DelPos = TryRangedInt(map, "LastBatchRenameDeletePos", 1, 1, int.MaxValue);
        DelCount = TryRangedInt(map, "LastBatchRenameDeleteCount", 1, 0, int.MaxValue);
        ClearAfter = map.TryGetValue("LastBatchRenameClearAfter", out v) && v == "1";
        Overwrite = map.TryGetValue("LastBatchRenameOverwrite", out v) && v == "1";
    }

    // 以 setting.ini 的 Key=Value 行写出全部字段（键名与顺序只在此处维护）
    public void AppendIni(StringBuilder sb)
    {
        sb.AppendLine($"LastBatchRenameTabOrder={TabOrder}");
        sb.AppendLine($"LastBatchRenameWholeEnabled={(WholeEnabled ? 1 : 0)}");
        sb.AppendLine($"LastBatchRenameReplaceEnabled={(ReplaceEnabled ? 1 : 0)}");
        sb.AppendLine($"LastBatchRenameSeqEnabled={(SeqEnabled ? 1 : 0)}");
        sb.AppendLine($"LastBatchRenameAddEnabled={(AddEnabled ? 1 : 0)}");
        sb.AppendLine($"LastBatchRenameDeleteEnabled={(DeleteEnabled ? 1 : 0)}");
        sb.AppendLine($"LastBatchRenameWholeName={WholeName}");
        sb.AppendLine($"LastBatchRenameWholeExt={WholeExt}");
        sb.AppendLine($"LastBatchRenameWholeExtCustom={WholeExtCustom}");
        sb.AppendLine($"LastBatchRenameReplaceFind={ReplaceFind}");
        sb.AppendLine($"LastBatchRenameReplaceWith={ReplaceWith}");
        sb.AppendLine($"LastBatchRenameReplaceRegex={(ReplaceRegex ? 1 : 0)}");
        sb.AppendLine($"LastBatchRenameReplaceCaseSensitive={(ReplaceCaseSensitive ? 1 : 0)}");
        sb.AppendLine($"LastBatchRenameSeqTemplate={SeqTemplate}");
        sb.AppendLine($"LastBatchRenameSeqStart={SeqStart}");
        sb.AppendLine($"LastBatchRenameSeqStep={SeqStep}");
        sb.AppendLine($"LastBatchRenameSeqDigits={SeqDigits}");
        sb.AppendLine($"LastBatchRenameSeqPad={(SeqPad ? 1 : 0)}");
        sb.AppendLine($"LastBatchRenameSeqPresets={JsonSerializer.Serialize(SeqPresets)}");
        sb.AppendLine($"LastBatchRenameAddPrefix={AddPrefix}");
        sb.AppendLine($"LastBatchRenameAddSuffix={AddSuffix}");
        sb.AppendLine($"LastBatchRenameAddByPos={(AddByPos ? 1 : 0)}");
        sb.AppendLine($"LastBatchRenameAddPos={AddPos}");
        sb.AppendLine($"LastBatchRenameAddPosText={AddPosText}");
        sb.AppendLine($"LastBatchRenameDeleteKeyword={DelKeyword}");
        sb.AppendLine($"LastBatchRenameDeleteByPos={(DelByPos ? 1 : 0)}");
        sb.AppendLine($"LastBatchRenameDeletePos={DelPos}");
        sb.AppendLine($"LastBatchRenameDeleteCount={DelCount}");
        sb.AppendLine($"LastBatchRenameClearAfter={(ClearAfter ? 1 : 0)}");
        sb.AppendLine($"LastBatchRenameOverwrite={(Overwrite ? 1 : 0)}");
    }

    // 整体页单选取值白名单：非法值回退留空
    private static bool IsWholeName(string value)
        => value is BatchRenameEvaluator.WholeUpper or BatchRenameEvaluator.WholeLower or BatchRenameEvaluator.WholeTitle;

    private static bool IsWholeExt(string value)
        => value is BatchRenameEvaluator.WholeUpper or BatchRenameEvaluator.WholeLower or BatchRenameEvaluator.WholeCustom;

    // 数值字段：解析失败回退默认值，越界钳到范围内
    private static int TryRangedInt(IReadOnlyDictionary<string, string> map, string key, int fallback, int min, int max)
        => map.TryGetValue(key, out var v) && int.TryParse(v, out var n) ? Math.Clamp(n, min, max) : fallback;

    // 预设列表：JSON 数组；缺键或损坏回退默认六项，合法的空数组保留为空
    private static List<string> PresetsFrom(string value)
    {
        if (value == null)
            return new List<string>(DefaultSeqPresets);
        try
        {
            var list = JsonSerializer.Deserialize<List<string>>(value);
            return list ?? new List<string>(DefaultSeqPresets);
        }
        catch (JsonException)
        {
            return new List<string>(DefaultSeqPresets);
        }
    }
}

// 参与计算的一行：名称与所在目录
public sealed class BatchRenameInput
{
    public string Name;
    public string Directory;
    // 文件夹名称整体作为主体，不拆扩展名
    public bool IsFolder;
}

// 批量重命名的规则叠加与校验：产出逐行处置的重命名计划，不碰界面
internal static class BatchRenameEvaluator
{
    internal const string TabWhole = "whole";
    internal const string TabReplace = "replace";
    internal const string TabSeq = "seq";
    internal const string TabAdd = "add";
    internal const string TabDelete = "del";
    internal static readonly string[] DefaultTabOrder = { TabWhole, TabReplace, TabSeq, TabAdd, TabDelete };

    // 整体页单选取值
    internal const string WholeUpper = "upper";
    internal const string WholeLower = "lower";
    internal const string WholeTitle = "title";
    internal const string WholeCustom = "custom";

    private static readonly Regex WordRun = new("[A-Za-z0-9]+", RegexOptions.CultureInvariant);

    private static readonly Regex ReservedDeviceName =
        new("^(con|prn|aux|nul|com[1-9]|lpt[1-9])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly char[] IllegalChars = { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };

    // 页签顺序规范化：只留已知页签、去重，缺失的按默认顺序补到末尾
    internal static string NormalizeTabOrder(string raw)
    {
        var order = new List<string>();
        if (!string.IsNullOrEmpty(raw))
        {
            foreach (var token in raw.Split(','))
            {
                var id = token.Trim();
                if (Array.IndexOf(DefaultTabOrder, id) >= 0 && !order.Contains(id))
                    order.Add(id);
            }
        }
        foreach (var id in DefaultTabOrder)
        {
            if (!order.Contains(id))
                order.Add(id);
        }
        return string.Join(",", order);
    }

    // 按最后一个 '.' 拆文件名主体与扩展名；点在开头或没有点时整名都是主体
    internal static void SplitName(string name, out string stem, out string extension)
    {
        var dot = name.LastIndexOf('.');
        if (dot > 0)
        {
            stem = name.Substring(0, dot);
            extension = name.Substring(dot);
        }
        else
        {
            stem = name;
            extension = "";
        }
    }

    // 按页签当前顺序叠加已勾选页签的规则，生成重命名计划（与 rows 同序）
    internal static BatchRenamePlan BuildPlan(
        IReadOnlyList<BatchRenameInput> rows,
        IReadOnlyList<string> tabOrder,
        IReadOnlyDictionary<string, bool> tabEnabled,
        BatchRenameRules rules)
    {
        var order = new List<string>();
        foreach (var id in tabOrder)
        {
            if (tabEnabled.TryGetValue(id, out var on) && on)
                order.Add(id);
        }

        Regex regex = null;
        var regexError = false;
        if (order.Contains(TabReplace) && rules.ReplaceFind.Length > 0 && rules.ReplaceRegex)
        {
            try
            {
                var options = rules.ReplaceCaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase;
                regex = new Regex(rules.ReplaceFind, options);
            }
            catch (ArgumentException)
            {
                regexError = true;
            }
        }

        var plan = new BatchRenamePlan();
        for (var i = 0; i < rows.Count; i++)
        {
            var isFolder = rows[i].IsFolder;
            string stem;
            string extension;
            if (isFolder)
            {
                stem = rows[i].Name;
                extension = "";
            }
            else
            {
                SplitName(rows[i].Name, out stem, out extension);
            }
            var errors = new List<string>();
            foreach (var tab in order)
            {
                switch (tab)
                {
                    case TabWhole:
                        ApplyWholeName(ref stem, rules);
                        break;
                    case TabReplace:
                        ApplyReplace(ref stem, rules, regex, regexError, errors);
                        break;
                    case TabSeq:
                        ApplySequence(ref stem, rules, i);
                        break;
                    case TabAdd:
                        ApplyAdd(ref stem, rules);
                        break;
                    case TabDelete:
                        ApplyDelete(ref stem, rules);
                        break;
                }
            }
            if (!isFolder && order.Contains(TabWhole))
                ApplyWholeExt(ref extension, rules);
            var newName = stem + extension;
            if (errors.Count == 0)
            {
                if (stem.Length == 0)
                    errors.Add("新名为空");
                else if (IsIllegalName(newName))
                    errors.Add("含非法字符");
            }
            var step = new BatchRenamePlanStep
            {
                Directory = rows[i].Directory,
                OldName = rows[i].Name,
                NewName = newName,
                IsFolder = isFolder,
                Error = errors.Count > 0 ? string.Join("；", errors) : null,
            };
            // 合格且新名与原名不同才安排改名处置；仅大小写不同走绕道
            if (step.Error == null && !string.Equals(newName, rows[i].Name, StringComparison.Ordinal))
                step.Action = string.Equals(newName, rows[i].Name, StringComparison.OrdinalIgnoreCase)
                    ? BatchRenameAction.RenameCaseOnly
                    : BatchRenameAction.Rename;
            plan.Steps.Add(step);
        }

        CheckTargets(plan, rules);
        return plan;
    }

    // 同批撞名、列表中另一项原名、磁盘上目标已存在；覆盖开关只放开磁盘上不在本次列表中的同名文件
    private static void CheckTargets(BatchRenamePlan plan, BatchRenameRules rules)
    {
        var steps = plan.Steps;
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var originals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < steps.Count; i++)
        {
            originals.Add(PathKey(steps[i].Directory, steps[i].OldName));
            var key = PathKey(steps[i].Directory, steps[i].NewName);
            counts[key] = counts.TryGetValue(key, out var c) ? c + 1 : 1;
        }

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (step.Error != null)
                continue;
            if (string.Equals(step.NewName, step.OldName, StringComparison.Ordinal))
                continue;
            var key = PathKey(step.Directory, step.NewName);
            if (counts[key] > 1)
            {
                Fail(step, "同批撞名");
                continue;
            }
            var ownKey = PathKey(step.Directory, step.OldName);
            if (string.Equals(key, ownKey, StringComparison.OrdinalIgnoreCase))
                continue; // 仅大小写不同的自身改名，目标即自身
            if (originals.Contains(key))
            {
                Fail(step, "目标已存在");
                continue;
            }
            var targetFull = Path.Combine(step.Directory, step.NewName);
            var targetExtended = BatchRenamePath.ToExtended(targetFull);
            if (Directory.Exists(targetExtended))
            {
                Fail(step, "目标已存在");
                continue;
            }
            if (File.Exists(targetExtended))
            {
                if (!rules.Overwrite)
                    Fail(step, "目标已存在");
                else if (!BatchRenameRecycle.CanRecycle(targetFull))
                    Fail(step, "无法移入回收站");
                else
                    step.Action = BatchRenameAction.Overwrite;
            }
        }
    }

    // 该行不合格：记录原因并取消改名处置
    private static void Fail(BatchRenamePlanStep step, string error)
    {
        step.Error = error;
        step.Action = BatchRenameAction.None;
    }

    private static string PathKey(string directory, string name)
    {
        try
        {
            return Path.Combine(directory, name);
        }
        catch (ArgumentException)
        {
            return directory + "\\" + name;
        }
    }

    private static bool IsIllegalName(string fullName)
    {
        if (fullName.IndexOfAny(IllegalChars) >= 0)
            return true;
        if (fullName.EndsWith(" ", StringComparison.Ordinal) || fullName.EndsWith(".", StringComparison.Ordinal))
            return true;
        var dot = fullName.IndexOf('.');
        var baseName = dot >= 0 ? fullName.Substring(0, dot) : fullName;
        return ReservedDeviceName.IsMatch(baseName);
    }

    private static void ApplyWholeName(ref string stem, BatchRenameRules rules)
    {
        switch (rules.WholeName)
        {
            case WholeUpper:
                stem = stem.ToUpperInvariant();
                break;
            case WholeLower:
                stem = stem.ToLowerInvariant();
                break;
            case WholeTitle:
                stem = WordRun.Replace(stem,
                    m => m.Value.Substring(0, 1).ToUpperInvariant() + m.Value.Substring(1).ToLowerInvariant());
                break;
        }
    }

    // 扩展名规则：大写 / 小写只改扩展名文字，自定义去首尾空白与前导点后非空才替换
    private static void ApplyWholeExt(ref string extension, BatchRenameRules rules)
    {
        switch (rules.WholeExt)
        {
            case WholeUpper:
                if (extension.Length > 0)
                    extension = extension.ToUpperInvariant();
                break;
            case WholeLower:
                if (extension.Length > 0)
                    extension = extension.ToLowerInvariant();
                break;
            case WholeCustom:
                var custom = rules.WholeExtCustom.Trim().TrimStart('.');
                if (custom.Length > 0)
                    extension = "." + custom;
                break;
        }
    }

    private static void ApplyReplace(ref string stem, BatchRenameRules rules, Regex regex, bool regexError, List<string> errors)
    {
        if (rules.ReplaceFind.Length == 0)
            return;
        if (rules.ReplaceRegex)
        {
            if (regexError)
            {
                if (!errors.Contains("正则错误"))
                    errors.Add("正则错误");
                return;
            }
            stem = regex.Replace(stem, rules.ReplaceWith);
            return;
        }
        if (rules.ReplaceCaseSensitive)
        {
            stem = stem.Replace(rules.ReplaceFind, rules.ReplaceWith, StringComparison.Ordinal);
            return;
        }
        // 普通文本忽略大小写：按转义后的文本匹配，替换文本按字面量处理
        var pattern = Regex.Escape(rules.ReplaceFind);
        var replacement = rules.ReplaceWith;
        stem = Regex.Replace(stem, pattern, _ => replacement, RegexOptions.IgnoreCase);
    }

    private static void ApplySequence(ref string stem, BatchRenameRules rules, int index)
    {
        var template = rules.SeqTemplate;
        if (template.Length == 0)
            return;
        var number = rules.SeqStart + index * rules.SeqStep;
        var token = number.ToString();
        if (rules.SeqPad)
            token = token.PadLeft(rules.SeqDigits, '0');
        stem = template.Replace("#", token).Replace("<SELF>", stem);
    }

    private static void ApplyAdd(ref string stem, BatchRenameRules rules)
    {
        stem = rules.AddPrefix + stem + rules.AddSuffix;
        if (!rules.AddByPos)
            return;
        var index = Math.Clamp(rules.AddPos, 0, stem.Length);
        stem = stem.Substring(0, index) + rules.AddPosText + stem.Substring(index);
    }

    private static void ApplyDelete(ref string stem, BatchRenameRules rules)
    {
        if (rules.DelKeyword.Length > 0)
            stem = stem.Replace(rules.DelKeyword, "", StringComparison.Ordinal);
        if (!rules.DelByPos)
            return;
        var start = Math.Clamp(rules.DelPos - 1, 0, stem.Length);
        var count = Math.Clamp(rules.DelCount, 0, stem.Length - start);
        stem = stem.Remove(start, count);
    }
}

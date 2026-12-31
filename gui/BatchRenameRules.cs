using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace ImageUpscaleGui;

// 批量重命名各页规则：字段与窗口控件一一对应；页签顺序与启用勾选由窗口另行维护
public sealed class BatchRenameRules
{
    public string ReplaceFind = "";
    public string ReplaceWith = "";
    public bool ReplaceRegex;
    public bool ReplaceCaseSensitive;

    public string SeqTemplate = "#";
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
}

// 参与计算的一行：名称与所在目录
public sealed class BatchRenameInput
{
    public string Name;
    public string Directory;
}

// 预览结果：新名称与错误原因（Error 为 null 表示合格）
public sealed class BatchRenamePreview
{
    public string NewName;
    public string Error;
}

// 批量重命名的规则叠加与校验：只算名称，不碰界面与磁盘写入
internal static class BatchRenameEvaluator
{
    internal const string TabReplace = "replace";
    internal const string TabSeq = "seq";
    internal const string TabAdd = "add";
    internal const string TabDelete = "del";
    internal static readonly string[] DefaultTabOrder = { TabReplace, TabSeq, TabAdd, TabDelete };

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

    // 按页签当前顺序叠加已勾选页签的规则，返回每行新名称与不合格原因（与 rows 同序）
    internal static List<BatchRenamePreview> Compute(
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

        var result = new List<BatchRenamePreview>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            SplitName(rows[i].Name, out var stem, out var extension);
            var errors = new List<string>();
            foreach (var tab in order)
            {
                switch (tab)
                {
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
            var newName = stem + extension;
            if (errors.Count == 0)
            {
                if (stem.Length == 0)
                    errors.Add("新名为空");
                else if (IsIllegalName(newName))
                    errors.Add("含非法字符");
            }
            result.Add(new BatchRenamePreview
            {
                NewName = newName,
                Error = errors.Count > 0 ? string.Join("；", errors) : null,
            });
        }

        CheckTargets(rows, result, rules);
        return result;
    }

    // 同批撞名、列表中另一项原名、磁盘上目标已存在；覆盖开关只放开磁盘上不在本次列表中的同名文件
    private static void CheckTargets(IReadOnlyList<BatchRenameInput> rows, List<BatchRenamePreview> result, BatchRenameRules rules)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var originals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rows.Count; i++)
        {
            originals.Add(PathKey(rows[i].Directory, rows[i].Name));
            var key = PathKey(rows[i].Directory, result[i].NewName);
            counts[key] = counts.TryGetValue(key, out var c) ? c + 1 : 1;
        }

        for (var i = 0; i < rows.Count; i++)
        {
            var preview = result[i];
            if (preview.Error != null)
                continue;
            if (string.Equals(preview.NewName, rows[i].Name, StringComparison.Ordinal))
                continue;
            var key = PathKey(rows[i].Directory, preview.NewName);
            if (counts[key] > 1)
            {
                preview.Error = "同批撞名";
                continue;
            }
            var ownKey = PathKey(rows[i].Directory, rows[i].Name);
            if (string.Equals(key, ownKey, StringComparison.OrdinalIgnoreCase))
                continue; // 仅大小写不同的自身改名，目标即自身
            if (originals.Contains(key))
            {
                preview.Error = "目标已存在";
                continue;
            }
            var targetFull = Path.Combine(rows[i].Directory, preview.NewName);
            var targetExtended = BatchRenamePath.ToExtended(targetFull);
            if (Directory.Exists(targetExtended))
            {
                preview.Error = "目标已存在";
                continue;
            }
            if (File.Exists(targetExtended))
            {
                if (!rules.Overwrite)
                    preview.Error = "目标已存在";
                else if (!BatchRenameRecycle.CanRecycle(targetFull))
                    preview.Error = "无法移入回收站";
            }
        }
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

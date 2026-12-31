using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CcImageGui;

// 共享输入列表的纯逻辑：图片扩展名判据、路径归一化（复用 BatchRenamePath.TryFullPath）与追加去重
public static class InputListLogic
{
    // 图片文件扩展名（非图片文件项在超分 / 转换时跳过，不区分大小写）
    public static readonly string[] ImageExtensions = { ".jpg", ".jpeg", ".png", ".webp" };

    public static bool IsImageFile(string path)
        => ImageExtensions.Contains(Path.GetExtension(path ?? ""), StringComparer.OrdinalIgnoreCase);

    // 归一化输入路径：去首尾空白与目录结尾分隔符，只保留磁盘上存在的文件与文件夹（不按扩展名过滤）
    public static List<string> NormalizePaths(IEnumerable<string> paths)
    {
        var result = new List<string>();
        foreach (var raw in paths ?? Array.Empty<string>())
        {
            var full = Normalize(raw);
            if (full != null)
                result.Add(full);
        }
        return result;
    }

    // 追加到已有列表末尾：已在列表或本批重复的路径不加入，返回实际新增的路径（保持输入顺序）
    public static List<string> AppendUnique(IEnumerable<string> existing, IEnumerable<string> paths)
    {
        var seen = new HashSet<string>(existing ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var added = new List<string>();
        foreach (var raw in paths ?? Array.Empty<string>())
        {
            var full = Normalize(raw);
            if (full != null && seen.Add(full))
                added.Add(full);
        }
        return added;
    }

    private static string Normalize(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var full = BatchRenamePath.TryFullPath(raw);
        if (full == null)
            return null;
        full = Path.TrimEndingDirectorySeparator(full);
        // 根目录没有可改的名称，忽略
        if (full == Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full) ?? ""))
            return null;
        return File.Exists(full) || Directory.Exists(full) ? full : null;
    }
}

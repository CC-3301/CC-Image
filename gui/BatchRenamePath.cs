using System;
using System.IO;

namespace ImageUpscaleGui;

// 批量重命名的路径归一化与扩展前缀：统一走 System.IO，超长路径加 \\?\ 前缀；界面显示与去重保留普通完整路径
internal static class BatchRenamePath
{
    private const string ExtendedPrefix = @"\\?\";
    private const string UncExtendedPrefix = @"\\?\UNC\";

    // 调用 System.IO 前转成带 \\?\ 前缀的路径（UNC 写作 \\?\UNC\服务器\共享）
    public static string ToExtended(string fullPath)
    {
        if (fullPath.StartsWith(ExtendedPrefix, StringComparison.Ordinal))
            return fullPath;
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
            return UncExtendedPrefix + fullPath.Substring(2);
        return ExtendedPrefix + fullPath;
    }

    // 去掉 \\?\ 前缀，得到界面显示与去重用的普通路径
    public static string StripExtended(string path)
    {
        if (path.StartsWith(UncExtendedPrefix, StringComparison.OrdinalIgnoreCase))
            return @"\\" + path.Substring(UncExtendedPrefix.Length);
        if (path.StartsWith(ExtendedPrefix, StringComparison.Ordinal))
            return path.Substring(ExtendedPrefix.Length);
        return path;
    }

    // 无法解析成完整路径时返回 null；结果去掉 \\?\ 扩展前缀，只保留普通完整路径
    public static string TryFullPath(string path)
    {
        try
        {
            return StripExtended(Path.GetFullPath(StripExtended(path.Trim())));
        }
        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
        {
            return null;
        }
    }

    // 路径栏输入归一化：去首尾空白与引号、反斜杠统一、D: 补成 D:\；无法解析时返回 null
    public static string NormalizeInputPath(string input)
    {
        var p = input.Trim().Trim('"');
        if (p.Length == 0)
            return null;
        p = p.Replace('/', '\\');
        if (p.Length == 2 && char.IsLetter(p[0]) && p[1] == ':')
            p += "\\";
        return TryFullPath(p);
    }

    // 上一级目录；已是根目录时返回 null
    public static string GetParentDirectory(string directory)
    {
        var parent = Path.GetDirectoryName(directory);
        return string.IsNullOrEmpty(parent) ? null : parent;
    }

}

using System;
using System.Collections.Generic;
using System.IO;

namespace ImageUpscaleGui;

// 批量重命名的路径与文件收集：统一走 System.IO，超长路径加 \\?\ 前缀；界面显示与去重保留普通完整路径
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

    // 无法解析成完整路径时返回 null
    public static string TryFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path.Trim());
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
        if (p.StartsWith(ExtendedPrefix, StringComparison.Ordinal))
            p = StripExtended(p);
        return TryFullPath(p);
    }

    // 上一级目录；已是根目录时返回 null
    public static string GetParentDirectory(string directory)
    {
        var parent = Path.GetDirectoryName(directory);
        return string.IsNullOrEmpty(parent) ? null : parent;
    }

    // 拖入或选择得到的路径：文件直接返回；文件夹递归收集其下全部文件（含子目录，不跟随重解析点目录）；不存在的路径忽略
    public static IEnumerable<string> CollectFiles(string path)
    {
        var full = TryFullPath(path);
        if (full == null)
            yield break;

        var extended = ToExtended(full);
        if (Directory.Exists(extended))
        {
            foreach (var file in CollectDirectoryFiles(extended))
                yield return file;
        }
        else if (File.Exists(extended))
        {
            yield return full;
        }
    }

    private static IEnumerable<string> CollectDirectoryFiles(string extendedDirectory)
    {
        var pending = new Stack<string>();
        pending.Push(extendedDirectory);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(directory);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var entry in entries)
            {
                var plain = StripExtended(entry);
                var extended = ToExtended(plain);
                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(extended);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    continue;
                }
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    // 不跟随重解析点目录，避免符号链接成环
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        continue;
                    pending.Push(extended);
                }
                else
                {
                    yield return plain;
                }
            }
        }
    }
}

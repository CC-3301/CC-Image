using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;

namespace ImageUpscaleGui;

// 批量重命名「用新名称覆盖文件」：判断目标能否移入回收站、把目标文件移入回收站
internal static class BatchRenameRecycle
{
    private const string ExplorerPolicyPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string BitBucketVolumePath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\";

    // 被覆盖的目标须能移入回收站：本地固定磁盘，且该驱动器回收站未关闭；判断不了的按不可覆盖处理
    internal static bool CanRecycle(string fullPath)
    {
        try
        {
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':')
                return false; // UNC 等无盘符路径不能入回收站
            if (new DriveInfo(root).DriveType != DriveType.Fixed)
                return false; // 映射网络驱动器、可移动盘、光驱均不可
            if (ReadDword(Registry.CurrentUser, ExplorerPolicyPath, "NoRecycleFiles") == 1)
                return false;
            if (ReadDword(Registry.LocalMachine, ExplorerPolicyPath, "NoRecycleFiles") == 1)
                return false;
            var volume = FindVolumeName(root);
            if (volume == null)
                return false;
            if (ReadDword(Registry.CurrentUser, BitBucketVolumePath + volume, "NukeOnDelete") == 1)
                return false;
            if (ReadDword(Registry.LocalMachine, BitBucketVolumePath + volume, "NukeOnDelete") == 1)
                return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException
            || ex is ArgumentException || ex is System.Security.SecurityException || ex is NotSupportedException)
        {
            return false;
        }
    }

    // 移入回收站；失败时抛异常，由调用方记为该文件失败
    internal static void RecycleFile(string fullPath)
    {
        FileSystem.DeleteFile(fullPath, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
    }

    // 盘符根目录 → 卷名 {GUID}（用于查该卷的回收站设置）
    private static string FindVolumeName(string root)
    {
        var buffer = new StringBuilder(128);
        if (!GetVolumeNameForVolumeMountPointW(root, buffer, buffer.Capacity))
            return null;
        var name = buffer.ToString(); // \\?\Volume{...}\
        const string prefix = @"\\?\Volume";
        if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && name.Length > prefix.Length + 1)
            return name.Substring(prefix.Length).TrimEnd('\\');
        return null;
    }

    private static int ReadDword(RegistryKey hive, string subKey, string valueName)
    {
        using var key = hive.OpenSubKey(subKey);
        var value = key?.GetValue(valueName);
        if (value is int i)
            return i;
        if (value is long l)
            return (int)l;
        return 0;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string volumeMountPoint, StringBuilder volumeName, int bufferLength);
}

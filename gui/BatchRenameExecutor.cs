using System;
using System.Collections.Generic;
using System.IO;

namespace ImageUpscaleGui;

// 撤销记录：只存最近一次执行成功改名的映射
public sealed class BatchRenameUndoEntry
{
    public string Directory = "";
    public string OldName = "";
    public string NewName = "";
    public bool IsFolder;
}

// 按计划执行改名的结果：UndoEntries 即本次成功改名的映射，另含成功、失败与已覆盖计数
public sealed class BatchRenameExecutionResult
{
    public readonly List<BatchRenameUndoEntry> UndoEntries = new();
    public int Succeeded;
    public int Failed;
    public int Overwritten;
}

// 按撤销记录改回原名的结果：Reverted 为已改回原名的条目，另含成功与失败计数
public sealed class BatchRenameUndoResult
{
    public readonly List<BatchRenameUndoEntry> Reverted = new();
    public int Succeeded;
    public int Failed;
}

// 批量重命名的执行与撤销：按重命名计划落盘与改回原名，不引用 WPF 类型
internal static class BatchRenameExecutor
{
    // 按计划逐行处置；单个文件失败不影响其余文件，失败计数并继续
    internal static BatchRenameExecutionResult Execute(BatchRenamePlan plan)
    {
        var result = new BatchRenameExecutionResult();
        foreach (var step in plan.Steps)
        {
            if (step.Action == BatchRenameAction.None)
                continue;
            var oldFull = Path.Combine(step.Directory, step.OldName);
            var newFull = Path.Combine(step.Directory, step.NewName);
            try
            {
                if (step.Action == BatchRenameAction.RenameCaseOnly)
                {
                    // 仅大小写不同：先改同目录临时名，再改目标名
                    MoveCaseOnly(oldFull, newFull, step.Directory, step.IsFolder);
                }
                else
                {
                    if (step.Action == BatchRenameAction.Overwrite)
                    {
                        BatchRenameRecycle.RecycleFile(newFull);
                        // 移入回收站成功即计入已覆盖；随后改名失败仍记该文件失败
                        result.Overwritten++;
                    }
                    MoveItem(oldFull, newFull, step.IsFolder);
                }
                result.UndoEntries.Add(new BatchRenameUndoEntry
                {
                    Directory = step.Directory,
                    OldName = step.OldName,
                    NewName = step.NewName,
                    IsFolder = step.IsFolder,
                });
                result.Succeeded++;
            }
            catch (Exception)
            {
                // 单个文件失败不影响其余文件继续执行
                result.Failed++;
            }
        }
        return result;
    }

    // 按撤销记录把新名改回原名；单个文件失败不影响其余文件，失败计数并继续
    internal static BatchRenameUndoResult Undo(IReadOnlyList<BatchRenameUndoEntry> entries)
    {
        var result = new BatchRenameUndoResult();
        foreach (var entry in entries)
        {
            var currentFull = Path.Combine(entry.Directory, entry.NewName);
            var targetFull = Path.Combine(entry.Directory, entry.OldName);
            try
            {
                if (string.Equals(entry.NewName, entry.OldName, StringComparison.OrdinalIgnoreCase))
                    MoveCaseOnly(currentFull, targetFull, entry.Directory, entry.IsFolder);
                else
                    MoveItem(currentFull, targetFull, entry.IsFolder);
                result.Reverted.Add(entry);
                result.Succeeded++;
            }
            catch (Exception)
            {
                result.Failed++;
            }
        }
        return result;
    }

    // 仅大小写不同的改名：先改同目录临时名，再改目标名，两步完成
    private static void MoveCaseOnly(string oldFull, string newFull, string directory, bool isFolder)
    {
        var tempFull = Path.Combine(directory, "~br_" + Guid.NewGuid().ToString("N") + ".tmp");
        while (Exists(tempFull))
            tempFull = Path.Combine(directory, "~br_" + Guid.NewGuid().ToString("N") + ".tmp");
        var oldExtended = BatchRenamePath.ToExtended(oldFull);
        var tempExtended = BatchRenamePath.ToExtended(tempFull);
        Move(oldExtended, tempExtended, isFolder);
        try
        {
            Move(tempExtended, BatchRenamePath.ToExtended(newFull), isFolder);
        }
        catch
        {
            // 第二步失败时尽量恢复原名，避免留下临时名
            try { Move(tempExtended, oldExtended, isFolder); } catch { }
            throw;
        }
    }

    // 文件与文件夹分别走 File.Move / Directory.Move；路径已带扩展前缀
    private static void MoveItem(string oldFull, string newFull, bool isFolder)
        => Move(BatchRenamePath.ToExtended(oldFull), BatchRenamePath.ToExtended(newFull), isFolder);

    private static void Move(string oldExtended, string newExtended, bool isFolder)
    {
        if (isFolder)
            Directory.Move(oldExtended, newExtended);
        else
            File.Move(oldExtended, newExtended);
    }

    private static bool Exists(string fullPath)
    {
        var extended = BatchRenamePath.ToExtended(fullPath);
        return File.Exists(extended) || Directory.Exists(extended);
    }
}

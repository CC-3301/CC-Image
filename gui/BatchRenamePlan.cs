using System.Collections.Generic;

namespace ImageUpscaleGui;

// 重命名计划里一行的处置：不改、直接改名、仅大小写不同的绕道改名、先移入回收站再改名
public enum BatchRenameAction
{
    None,
    Rename,
    RenameCaseOnly,
    Overwrite,
}

// 重命名计划的一行：预览显示与执行落盘共用同一份判断结果（Error 为 null 表示合格）
public sealed class BatchRenamePlanStep
{
    public string Directory = "";
    public string OldName = "";
    public string NewName = "";
    // 该行是文件夹（执行时走目录改名）
    public bool IsFolder;
    public string Error;
    public BatchRenameAction Action;
}

// 重命名计划：按文件列表顺序记录逐行处置与不合格原因
public sealed class BatchRenamePlan
{
    public List<BatchRenamePlanStep> Steps = new();
}

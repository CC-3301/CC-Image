using System;
using System.IO;
using Xunit;

namespace CcImageGui.Tests;

// 共享输入列表的纯逻辑：图片扩展名判据、路径归一化（任意文件类型都收）与追加去重
public class InputListLogicTests
{
    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ci-input-list-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Theory]
    [InlineData(@"C:\a\01.png", true)]
    [InlineData(@"C:\a\01.JPG", true)]
    [InlineData(@"C:\a\01.jpeg", true)]
    [InlineData(@"C:\a\01.WebP", true)]
    [InlineData(@"C:\a\note.txt", false)]
    [InlineData(@"C:\a\clip.mp4", false)]
    [InlineData(@"C:\a\noext", false)]
    public void 图片文件按扩展名判断(string path, bool expected)
        => Assert.Equal(expected, InputListLogic.IsImageFile(path));

    [Fact]
    public void 归一化_任意类型文件与文件夹都收且去掉目录结尾分隔符()
    {
        var dir = NewTempDir();
        try
        {
            var txt = Path.Combine(dir, "note.txt");
            File.WriteAllText(txt, "x");
            var sub = Path.Combine(dir, "sub");
            Directory.CreateDirectory(sub);

            var result = InputListLogic.NormalizePaths(new[]
            {
                txt,
                sub + Path.DirectorySeparatorChar,
                "  ",
                Path.Combine(dir, "missing.png"),
            });

            Assert.Equal(new[] { txt, sub }, result);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void 根目录被忽略_既不进入列表也不参与追加()
    {
        var root = Path.GetPathRoot(Path.GetTempPath());

        Assert.Empty(InputListLogic.NormalizePaths(new[] { root }));
        Assert.Empty(InputListLogic.AppendUnique(Array.Empty<string>(), new[] { root }));
    }

    [Fact]
    public void 追加去重_已在列表与批内重复都不加入()
    {
        var dir = NewTempDir();
        try
        {
            var a = Path.Combine(dir, "a.txt");
            var b = Path.Combine(dir, "b.mp4");
            var c = Path.Combine(dir, "c.png");
            File.WriteAllText(a, "x");
            File.WriteAllText(b, "x");
            File.WriteAllText(c, "x");

            var added = InputListLogic.AppendUnique(
                new[] { a.ToUpperInvariant() },
                new[] { a, b, c, Path.Combine(dir, "b.mp4") });

            Assert.Equal(new[] { b, c }, added);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

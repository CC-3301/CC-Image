using System.Linq;
using Xunit;

namespace ImageUpscaleGui.Tests;

// 自然排序：数字按数值、字母不分大小写、中文按拼音
public class NaturalStringComparerTests
{
    private static int Cmp(string a, string b) => NaturalStringComparer.Instance.Compare(a, b);

    [Fact]
    public void 数字段按数值大小比较()
    {
        Assert.True(Cmp("img2", "img10") < 0);
        Assert.True(Cmp("img10", "img2") > 0);
        Assert.Equal(0, Cmp("img2", "img2"));
    }

    [Fact]
    public void 前导零按数值相等处理_前导零少的排前()
    {
        Assert.True(Cmp("img1", "img001") < 0);
        Assert.True(Cmp("img001", "img1") > 0);
        Assert.True(Cmp("img02", "img2") > 0);
    }

    [Fact]
    public void 字母不分大小写()
    {
        Assert.Equal(0, Cmp("photo", "PHOTO"));
        Assert.True(Cmp("album", "Photo") < 0);
    }

    [Fact]
    public void 中文按拼音排序()
    {
        Assert.True(Cmp("阿", "波") < 0);
        Assert.True(Cmp("波", "阿") > 0);
    }

    [Fact]
    public void 空值排在非空之前()
    {
        Assert.Equal(-1, Cmp(null, "a"));
        Assert.Equal(1, Cmp("a", null));
    }

    [Fact]
    public void 列表按自然序排好()
    {
        var names = new[] { "图10.png", "图2.png", "图1.png", "图20.png" };

        var sorted = names.OrderBy(n => n, NaturalStringComparer.Instance).ToArray();

        Assert.Equal(new[] { "图1.png", "图2.png", "图10.png", "图20.png" }, sorted);
    }
}

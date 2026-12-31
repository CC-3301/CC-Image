using System;
using System.Collections.Generic;
using System.Globalization;

namespace ImageUpscaleGui;

// 自然排序比较器：数字按大小、字母不分大小写、中文按拼音（zh-CN 文化）
internal sealed class NaturalStringComparer : IComparer<string>
{
    public static readonly NaturalStringComparer Instance = new();

    private static readonly CompareInfo ZhCn = CultureInfo.GetCultureInfo("zh-CN").CompareInfo;

    public int Compare(string a, string b)
    {
        if (ReferenceEquals(a, b))
            return 0;
        if (a == null)
            return -1;
        if (b == null)
            return 1;

        var i = 0;
        var j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
            {
                var si = i;
                var sj = j;
                while (i < a.Length && char.IsDigit(a[i]))
                    i++;
                while (j < b.Length && char.IsDigit(b[j]))
                    j++;
                var r = CompareNumber(a.AsSpan(si, i - si), b.AsSpan(sj, j - sj));
                if (r != 0)
                    return r;
            }
            else
            {
                var si = i;
                var sj = j;
                while (i < a.Length && !char.IsDigit(a[i]))
                    i++;
                while (j < b.Length && !char.IsDigit(b[j]))
                    j++;
                var r = ZhCn.Compare(a.Substring(si, i - si), b.Substring(sj, j - sj), CompareOptions.IgnoreCase);
                if (r != 0)
                    return r;
            }
        }
        if (i < a.Length)
            return 1;
        if (j < b.Length)
            return -1;
        return 0;
    }

    // 数字段按数值比较：去前导零后先比长度再逐位比；数值相同时前导零少的排前
    private static int CompareNumber(ReadOnlySpan<char> x, ReadOnlySpan<char> y)
    {
        var xs = x.TrimStart('0');
        var ys = y.TrimStart('0');
        if (xs.Length != ys.Length)
            return xs.Length.CompareTo(ys.Length);
        for (var k = 0; k < xs.Length; k++)
        {
            if (xs[k] != ys[k])
                return xs[k].CompareTo(ys[k]);
        }
        return x.Length.CompareTo(y.Length);
    }
}

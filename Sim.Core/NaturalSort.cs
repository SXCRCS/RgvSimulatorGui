using System;
using System.Collections.Generic;
using System.Text;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>自然排序比较器：数字段按数值比较（如 1F &lt; 2F &lt; 10F、1-2-1 &lt; 1-10-1、DB2.20 &lt; DB2.100）</summary>
    internal sealed class NaturalComparer : IComparer<string>
    {
        public static readonly NaturalComparer Instance = new();

        private NaturalComparer()
        {
        }

        public int Compare(string x, string y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }
            if (x == null)
            {
                return -1;
            }
            if (y == null)
            {
                return 1;
            }

            int ix = 0, iy = 0;
            int lx = x.Length, ly = y.Length;
            while (ix < lx && iy < ly)
            {
                char cx = x[ix];
                char cy = y[iy];
                bool dx = IsAsciiDigit(cx);
                bool dy = IsAsciiDigit(cy);

                if (dx && dy)
                {
                    int sx = ix, sy = iy;
                    while (ix < lx && IsAsciiDigit(x[ix])) ix++;
                    while (iy < ly && IsAsciiDigit(y[iy])) iy++;

                    int nzX = sx;
                    while (nzX < ix && x[nzX] == '0') nzX++;
                    int nzY = sy;
                    while (nzY < iy && y[nzY] == '0') nzY++;

                    int sigLenX = ix - nzX;
                    int sigLenY = iy - nzY;
                    if (sigLenX != sigLenY)
                    {
                        return sigLenX.CompareTo(sigLenY);
                    }
                    for (int k = 0; k < sigLenX; k++)
                    {
                        int cmp = x[nzX + k].CompareTo(y[nzY + k]);
                        if (cmp != 0)
                        {
                            return cmp;
                        }
                    }
                    int rawLenX = ix - sx;
                    int rawLenY = iy - sy;
                    if (rawLenX != rawLenY)
                    {
                        return rawLenX.CompareTo(rawLenY);
                    }
                    continue;
                }

                if (dx != dy)
                {
                    return cx.CompareTo(cy);
                }

                char ux = char.ToUpperInvariant(cx);
                char uy = char.ToUpperInvariant(cy);
                if (ux != uy)
                {
                    return ux.CompareTo(uy);
                }
                ix++;
                iy++;
            }

            if (ix != lx || iy != ly)
            {
                return (lx - ix).CompareTo(ly - iy);
            }
            return string.CompareOrdinal(x, y);
        }

        private static bool IsAsciiDigit(char c) => (uint)(c - '0') <= 9;
    }

    /// <summary>表格 SortMemberPath 与状态优先级使用的统一自然排序工具</summary>
    internal static class NaturalSort
    {
        /// <summary>把字符串转成可按字典序直接比较的自然排序键（数字段左补零）</summary>
        public static string Key(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return "";
            }
            string s = text.Trim();
            if (s is "—" or "-" or "?")
            {
                return "";
            }
            var sb = new StringBuilder(s.Length + 16);
            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if ((uint)(c - '0') <= 9)
                {
                    int start = i;
                    while (i < s.Length && (uint)(s[i] - '0') <= 9) i++;
                    int nz = start;
                    while (nz < i && s[nz] == '0') nz++;
                    int sigLen = i - nz;
                    if (sigLen == 0)
                    {
                        sb.Append('0', 16);
                    }
                    else if (sigLen <= 16)
                    {
                        sb.Append('0', 16 - sigLen);
                        sb.Append(s, nz, sigLen);
                    }
                    else
                    {
                        sb.Append('~');
                        sb.Append(sigLen.ToString("D4"));
                        sb.Append(s, nz, sigLen);
                    }
                }
                else
                {
                    sb.Append(char.ToUpperInvariant(c));
                    i++;
                }
            }
            return sb.ToString();
        }

        /// <summary>业务状态排序权重：故障 &lt; 运行 &lt; 等待 &lt; 完成 &lt; 空闲</summary>
        public static int StateOrder(string stateKind) => stateKind switch
        {
            "fault" => 0,
            "run" => 1,
            "wait" => 2,
            "done" => 3,
            _ => 4
        };

        /// <summary>连接状态排序权重：异常/失联 &lt; 连接中 &lt; 已连 &lt; 离线</summary>
        public static int LinkOrder(string linkKind) => linkKind switch
        {
            "fault" => 0,
            "wait" => 1,
            "ok" => 2,
            _ => 3
        };
    }
}

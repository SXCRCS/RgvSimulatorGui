using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace Kean.Tools.RgvSimulatorGui.Protocol
{
    /// <summary>
    /// 一帧报文按字段表解开后的值：字段名 → 值。
    /// 值的类型：整数类（u8 u16 i16 u32 i32 bit）为 long，f32 为 double，ascii 为 string，bytes 为 byte[]，带 count 的数组为 long[] / double[]。
    /// </summary>
    internal sealed class Fields : Dictionary<string, object>
    {
        public Fields() : base(StringComparer.Ordinal)
        {
        }

        public long Int(string name) => TryGetValue(name, out var value) ? ToLong(value) : 0;

        public bool Bit(string name) => Int(name) != 0;

        public double Real(string name) => TryGetValue(name, out var value) && value != null ? Convert.ToDouble(value) : 0;

        public string Text(string name) => TryGetValue(name, out var value) ? value as string ?? "" : "";

        /// <summary>编码时把各种来源的值统一成整数：bool → 1/0，其余按数字转</summary>
        public static long ToLong(object value) => value switch
        {
            null => 0,
            bool b => b ? 1 : 0,
            long l => l,
            int i => i,
            uint u => u,
            ushort s => s,
            short s => s,
            byte b => b,
            float f => (long)f,
            double d => (long)d,
            _ => Convert.ToInt64(value)
        };

        /// <summary>两个字段值是否相同（数组按元素比）</summary>
        public static bool Same(object a, object b)
        {
            if (a is string || b is string)
            {
                return Equals(a, b);
            }
            if (a is IEnumerable ea && b is IEnumerable eb)
            {
                return ea.Cast<object>().SequenceEqual(eb.Cast<object>());
            }
            return Equals(a, b);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Kean.Tools.RgvSimulatorGui.Pages
{
    /// <summary>输送线设备表：按参数生成、从 Excel 粘贴的文本解析、导出成 CSV</summary>
    internal static class ConveyorTable
    {
        /// <param name="Offset">第一台在 DB 里的字节偏移，每台占 10 字节</param>
        /// <param name="WriteDb">写区 DB 号，读区是它 +1</param>
        public sealed record Defaults(string Server, int Offset, int WriteDb)
        {
            public string ReadTag(int index) => $"DB{WriteDb + 1}.{Offset + index * 10},b,10";

            public string WriteTag(int index) => $"DB{WriteDb}.{Offset + index * 10},b,10";
        }

        /// <param name="Duplicates">设备号重复、跳过的行</param>
        /// <param name="Shared">和前面的设备共用节点的台数（允许，比如扫描器读写同一个标签）</param>
        public sealed record Parsed(List<ConveyorSpec> Specs, List<int> Duplicates, int Shared);

        /// <summary>按设备号顺序生成并首尾相接（下一节在表里可以改）</summary>
        public static List<ConveyorSpec> Generate(Defaults defaults, int startId, int count) => Enumerable.Range(0, count)
            .Select(i => new ConveyorSpec(startId + i, new OpcAddress(defaults.Server, defaults.ReadTag(i), defaults.WriteTag(i)), i + 1 < count ? startId + i + 1 : 0))
            .ToList();

        /// <summary>每行：设备号[ 连接名, 读标签, 写标签, 下一节]，后几列可省；没给下一节的按行的顺序串起来</summary>
        public static Parsed Parse(string text, Defaults defaults)
        {
            var specs = new List<ConveyorSpec>();
            var duplicates = new List<int>();
            var nodes = new HashSet<string>();
            int shared = 0;
            foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                // Excel 复制出来是 Tab 分隔；标签本身带逗号（DB2.0,b,10），所以有 Tab 时只按 Tab 拆
                var cells = line.Split(line.Contains('\t') ? new[] { '\t' } : new[] { ',', ';' }).Select(c => c.Trim().Trim('"')).ToArray();
                if (!int.TryParse(cells[0], out int id))
                {
                    continue;   // 表头 / 空行
                }
                if (specs.Any(s => s.DeviceId == id))
                {
                    duplicates.Add(id);
                    continue;
                }
                var address = new OpcAddress(Cell(1, defaults.Server), Cell(2, defaults.ReadTag(specs.Count)), Cell(3, defaults.WriteTag(specs.Count)));
                int.TryParse(Cell(4, "0"), out int next);
                specs.Add(new ConveyorSpec(id, address, next));

                bool newRead = nodes.Add(address.ReadNodeId);
                bool newWrite = address.WriteNodeId == address.ReadNodeId || nodes.Add(address.WriteNodeId);
                if (!newRead || !newWrite)
                {
                    shared++;
                }

                string Cell(int index, string fallback) => index < cells.Length && cells[index].Length > 0 ? cells[index] : fallback;
            }
            for (int i = 0; i + 1 < specs.Count; i++)
            {
                if (specs[i].Next == 0)
                {
                    specs[i] = specs[i] with { Next = specs[i + 1].DeviceId };
                }
            }
            return new Parsed(specs, duplicates, shared);
        }

        public static string ToCsv(IEnumerable<ConveyorSpec> specs)
        {
            var text = new StringBuilder("设备号,连接名,读标签,写标签" + Environment.NewLine);
            foreach (var spec in specs)
            {
                // 标签里本身有逗号（DB2.0,b,10），按 CSV 规则加引号，Excel 打开才不会拆成多列
                text.AppendLine($"{spec.DeviceId},{Quote(spec.Address.Server)},{Quote(spec.Address.ReadTag)},{Quote(spec.Address.WriteTag)}");
            }
            return text.ToString();

            static string Quote(string value) => value.IndexOfAny(new[] { ',', '"', '\n' }) >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
        }
    }
}

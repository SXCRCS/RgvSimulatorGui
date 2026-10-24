using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kean.Tools.RgvSimulatorGui.Protocol
{
    /// <summary>字段表加载或校验不通过：Message 里每行一条错误，都带文件名和行号</summary>
    internal sealed class ProtocolException(string message) : Exception(message);

    /// <summary>
    /// 字段表里的一个字段（格式见设计文档第 4 节）。
    /// at：Modbus 是块内寄存器下标，字节报文是字节偏移；bit：Modbus 是寄存器里的位号 0–15，字节报文是 at 那个字节里的位号 0–7。
    /// </summary>
    internal sealed class ProtocolField
    {
        public string Name;
        public int At;
        public string Type;
        public int Bit;
        public int Len;          // ascii / bytes 的字节数
        public int Count = 1;    // 数组元素个数（只用于数值类型）
        public string As;        // 行为类认的名字（厂家变体字段名不同时用），缺省同 Name
        public Dictionary<long, long> Map;   // 值映射：报文值 → 行为类的值
        public string Note;
        public bool Trace = true;            // false：报文追踪不记它的变化（心跳、生命计数一直在跳）
        public int Line;                     // 在字段表文件里的行号（报错用）

        public string Key => As ?? Name;

        public bool IsBit => Type == "bit";

        /// <summary>单个元素的字节数</summary>
        public int ElementBytes(bool modbus) => Type switch
        {
            "u8" => 1,
            "u16" or "i16" => 2,
            "u32" or "i32" or "f32" => 4,
            "bit" => modbus ? 2 : 1,
            "ascii" or "bytes" => Len,
            _ => 0
        };

        public int Bytes(bool modbus) => ElementBytes(modbus) * Count;
    }

    /// <summary>一个方向的报文：块的位置（Modbus 地址/个数，OPC 节点/字节数）+ 字段列表 + 编解码</summary>
    internal sealed class FrameLayout
    {
        private readonly ProtocolTable _table;
        private readonly Dictionary<string, ProtocolField> _byKey = new(StringComparer.Ordinal);

        public FrameLayout(ProtocolTable table, string section, IReadOnlyList<ProtocolField> fields)
        {
            _table = table;
            Section = section;
            Fields = fields;
            foreach (var field in fields)
            {
                _byKey.TryAdd(field.Key, field);
            }
        }

        /// <summary>commandFields / feedbackFields（报错用）</summary>
        public string Section { get; }

        public int Address { get; init; }   // Modbus 起始地址（寄存器）
        public int Count { get; init; }     // Modbus 寄存器个数
        public string Node { get; init; }   // OPC 节点模板，{server} 按设备替换
        public int Length { get; init; }    // OPC 字节数
        public int Line { get; init; }      // command / feedback 段在文件里的行号
        public int FieldsLine { get; init; }

        public IReadOnlyList<ProtocolField> Fields { get; }

        private bool Modbus => _table.IsModbus;

        /// <summary>整帧字节数（Modbus 为寄存器数 × 2）</summary>
        public int FrameBytes => Modbus ? Count * 2 : Length;

        public ProtocolField Find(string key) => _byKey.TryGetValue(key, out var field) ? field : null;

        public int ByteAt(ProtocolField field) => Modbus ? field.At * 2 : field.At;

        /// <summary>
        /// 解码一帧。raw=true：键用字段名、不做 map（报文追踪用）；raw=false：键用 as 名、按 map 换值（行为类用）。
        /// 帧比字段表短时，落在帧外的字段不出现。
        /// </summary>
        public Fields Decode(ReadOnlySpan<byte> frame, bool raw = false)
        {
            var result = new Fields();
            foreach (var field in Fields)
            {
                int at = ByteAt(field);
                if (at + field.Bytes(Modbus) > frame.Length)
                {
                    continue;
                }
                object value;
                if (field.Count > 1)
                {
                    int size = field.ElementBytes(Modbus);
                    if (field.Type == "f32")
                    {
                        var reals = new double[field.Count];
                        for (int i = 0; i < reals.Length; i++)
                        {
                            reals[i] = ReadReal(frame, at + i * size);
                        }
                        value = reals;
                    }
                    else
                    {
                        var items = new long[field.Count];
                        for (int i = 0; i < items.Length; i++)
                        {
                            items[i] = ReadInt(field, frame, at + i * size);
                        }
                        value = items;
                    }
                }
                else
                {
                    value = field.Type switch
                    {
                        "f32" => ReadReal(frame, at),
                        "ascii" => Ascii(frame.Slice(at, field.Len)),
                        "bytes" => frame.Slice(at, field.Len).ToArray(),
                        _ => ReadInt(field, frame, at)
                    };
                }
                if (!raw && field.Map != null && value is long number && field.Map.TryGetValue(number, out var mapped))
                {
                    value = mapped;
                }
                result[raw ? field.Name : field.Key] = value;
            }
            return result;
        }

        /// <summary>Modbus：寄存器值直接解码</summary>
        public Fields Decode(ushort[] registers, bool raw = false) => Decode(ProtocolTable.ToBytes(registers), raw);

        /// <summary>按字段编一整帧；values 的键用 as 名（缺省同字段名），没给的字段、没列出的位置都为 0</summary>
        public byte[] Encode(Fields values)
        {
            var frame = new byte[FrameBytes];
            EncodeInto(frame, values);
            return frame;
        }

        /// <summary>
        /// 把给出的字段写进已有的帧（没给的字段保持原值）。
        /// 先写非 bit 字段，再写 bit 字段：bit 只改自己那一位，所以和覆盖同一字节/寄存器的整数字段可以并存。
        /// </summary>
        public void EncodeInto(byte[] frame, Fields values)
        {
            foreach (var pair in values)
            {
                if (Find(pair.Key) == null)
                {
                    throw new ProtocolException($"{_table.Name}.{Section} 没有字段 {pair.Key}");
                }
            }
            foreach (var field in Fields.Where(f => !f.IsBit).Concat(Fields.Where(f => f.IsBit)))
            {
                if (!values.TryGetValue(field.Key, out var value))
                {
                    continue;
                }
                int at = ByteAt(field);
                if (at + field.Bytes(Modbus) > frame.Length)
                {
                    throw new ProtocolException($"{_table.Name}.{Section} 字段 {field.Name} 超出帧长 {frame.Length}");
                }
                if (field.Count > 1)
                {
                    var items = ((System.Collections.IEnumerable)value).Cast<object>().ToArray();
                    int size = field.ElementBytes(Modbus);
                    for (int i = 0; i < field.Count; i++)
                    {
                        WriteNumber(field, frame, at + i * size, i < items.Length ? items[i] : 0L);
                    }
                    continue;
                }
                switch (field.Type)
                {
                    case "ascii":
                        {
                            // yzc ascii：不足长度补 0x00，超长截断；给的是 byte[] 就按原始字节写
                            var bytes = value as byte[] ?? Encoding.ASCII.GetBytes(value as string ?? "");
                            frame.AsSpan(at, field.Len).Clear();
                            bytes.AsSpan(0, Math.Min(bytes.Length, field.Len)).CopyTo(frame.AsSpan(at));
                            break;
                        }
                    case "bytes":
                        {
                            var bytes = value as byte[] ?? Array.Empty<byte>();
                            frame.AsSpan(at, field.Len).Clear();
                            bytes.AsSpan(0, Math.Min(bytes.Length, field.Len)).CopyTo(frame.AsSpan(at));
                            break;
                        }
                    case "bit":
                        {
                            bool on = Protocol.Fields.ToLong(Unmap(field, value)) != 0;
                            if (Modbus)
                            {
                                ushort word = ReadU16(frame, at);
                                word = (ushort)(on ? word | 1 << field.Bit : word & ~(1 << field.Bit));
                                WriteU16(frame, at, word);
                            }
                            else
                            {
                                frame[at] = (byte)(on ? frame[at] | 1 << field.Bit : frame[at] & ~(1 << field.Bit));
                            }
                            break;
                        }
                    default:
                        WriteNumber(field, frame, at, value);
                        break;
                }
            }
        }

        private static object Unmap(ProtocolField field, object value)
        {
            if (field.Map == null)
            {
                return value;
            }
            long v = Protocol.Fields.ToLong(value);
            foreach (var pair in field.Map)
            {
                if (pair.Value == v)
                {
                    return pair.Key;
                }
            }
            return v;
        }

        private void WriteNumber(ProtocolField field, byte[] frame, int at, object value)
        {
            if (field.Type == "f32")
            {
                float f = Convert.ToSingle(value);
                WriteU32(frame, at, (uint)BitConverter.SingleToInt32Bits(f));
                return;
            }
            long v = Protocol.Fields.ToLong(Unmap(field, value));
            switch (field.Type)
            {
                case "u8": frame[at] = (byte)v; break;
                case "u16":
                case "i16": WriteU16(frame, at, (ushort)v); break;
                case "u32":
                case "i32": WriteU32(frame, at, (uint)v); break;
            }
        }

        private long ReadInt(ProtocolField field, ReadOnlySpan<byte> frame, int at) => field.Type switch
        {
            "u8" => frame[at],
            "u16" => ReadU16(frame, at),
            "i16" => (short)ReadU16(frame, at),
            "u32" => ReadU32(frame, at),
            "i32" => (int)ReadU32(frame, at),
            "bit" => Modbus ? ReadU16(frame, at) >> field.Bit & 1 : frame[at] >> field.Bit & 1,
            _ => 0
        };

        private double ReadReal(ReadOnlySpan<byte> frame, int at) => BitConverter.Int32BitsToSingle((int)ReadU32(frame, at));

        private ushort ReadU16(ReadOnlySpan<byte> frame, int at) =>
            _table.BigEndian ? BinaryPrimitives.ReadUInt16BigEndian(frame[at..]) : BinaryPrimitives.ReadUInt16LittleEndian(frame[at..]);

        private void WriteU16(byte[] frame, int at, ushort value)
        {
            if (_table.BigEndian)
            {
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(at), value);
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(at), value);
            }
        }

        private uint ReadU32(ReadOnlySpan<byte> frame, int at)
        {
            if (Modbus)
            {
                // yzc Modbus 的 32 位数占两个寄存器，先后顺序看 wordOrder（智世：低 16 位在前）
                uint first = ReadU16(frame, at), second = ReadU16(frame, at + 2);
                return _table.LowWordFirst ? first | second << 16 : first << 16 | second;
            }
            return _table.BigEndian ? BinaryPrimitives.ReadUInt32BigEndian(frame[at..]) : BinaryPrimitives.ReadUInt32LittleEndian(frame[at..]);
        }

        private void WriteU32(byte[] frame, int at, uint value)
        {
            if (Modbus)
            {
                ushort low = (ushort)(value & 0xFFFF), high = (ushort)(value >> 16);
                WriteU16(frame, at, _table.LowWordFirst ? low : high);
                WriteU16(frame, at + 2, _table.LowWordFirst ? high : low);
                return;
            }
            if (_table.BigEndian)
            {
                BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(at), value);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(at), value);
            }
        }

        private static string Ascii(ReadOnlySpan<byte> bytes)
        {
            // yzc ascii 解码遇 0x00 截断
            int end = bytes.IndexOf((byte)0);
            return Encoding.ASCII.GetString(end >= 0 ? bytes[..end] : bytes);
        }
    }

    /// <summary>
    /// 一份协议字段表（config/protocols/*.json）：下发、反馈两块报文。格式见设计文档第 4 节。
    /// 加载时校验越界、非 bit 字段重叠、同一位重复、行为类要用的字段缺失；任一项不通过抛 <see cref="ProtocolException"/>，指出文件和行号。
    /// </summary>
    internal sealed class ProtocolTable
    {
        private static readonly HashSet<string> Types = new(StringComparer.Ordinal) { "u8", "u16", "i16", "u32", "i32", "f32", "bit", "ascii", "bytes" };
        private static readonly HashSet<string> FieldKeys = new(StringComparer.Ordinal) { "name", "at", "type", "bit", "len", "count", "as", "map", "note", "trace" };

        public string Name { get; private set; }
        public string File { get; private set; }
        public string Transport { get; private set; }
        public bool IsModbus => Transport == "modbus";

        /// <summary>自定义 TCP 报文（帧头 + 长度 + 校验 + 帧尾，分帧规则见 <see cref="Framing"/>）</summary>
        public bool IsTcp => Transport == "tcp";

        /// <summary>transport=tcp 时的分帧规则；其他传输为 null</summary>
        public FrameSpec Framing { get; private set; }

        public bool BigEndian { get; private set; } = true;
        public bool LowWordFirst { get; private set; }
        public FrameLayout Command { get; private set; }
        public FrameLayout Feedback { get; private set; }

        public static ProtocolTable Load(string path, IEnumerable<string> requiredCommand = null, IEnumerable<string> requiredFeedback = null) =>
            Parse(System.IO.File.ReadAllText(path), Path.GetFileName(path), requiredCommand, requiredFeedback);

        /// <param name="file">文件名，只用于报错</param>
        public static ProtocolTable Parse(string json, string file, IEnumerable<string> requiredCommand = null, IEnumerable<string> requiredFeedback = null)
        {
            var errors = new List<string>();
            var table = new ProtocolTable { File = file };
            var lines = new LineIndex(json);
            JsonObject root;
            try
            {
                root = JsonNode.Parse(json, null, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
            }
            catch (JsonException ex)
            {
                throw new ProtocolException($"{file} 第 {(ex.LineNumber ?? 0) + 1} 行：JSON 格式错误：{ex.Message}");
            }
            if (root == null)
            {
                throw new ProtocolException($"{file}：根节点应为对象");
            }
            void Error(int line, string message) => errors.Add($"{file} 第 {line} 行：{message}");

            table.Name = Str(root, "name") ?? Path.GetFileNameWithoutExtension(file);
            table.Transport = Str(root, "transport");
            if (table.Transport is not ("modbus" or "opcua" or "tcp"))
            {
                Error(lines.Of("transport"), $"transport 应为 modbus、opcua 或 tcp，实际【{table.Transport}】");
            }
            var byteOrder = Str(root, "byteOrder") ?? "big";
            if (byteOrder is not ("big" or "little"))
            {
                Error(lines.Of("byteOrder"), $"byteOrder 应为 big 或 little，实际【{byteOrder}】");
            }
            table.BigEndian = byteOrder == "big";
            var wordOrder = Str(root, "wordOrder") ?? "high-first";
            if (wordOrder is not ("high-first" or "low-first"))
            {
                Error(lines.Of("wordOrder"), $"wordOrder 应为 high-first 或 low-first，实际【{wordOrder}】");
            }
            table.LowWordFirst = wordOrder == "low-first";
            if (table.IsTcp)
            {
                // yzc 自定义 TCP：帧头、长度、校验、帧尾由 framing 统一编写，字段表只列中间的数据字段（at 仍从帧头算起）
                table.Framing = FrameSpec.Parse(root["framing"] as JsonObject, table.BigEndian, lines.Of("framing"), Error);
            }

            table.Command = ParseLayout(table, root, "command", "commandFields", lines, Error);
            table.Feedback = ParseLayout(table, root, "feedback", "feedbackFields", lines, Error);
            if (errors.Count == 0)
            {
                CheckRequired(table.Command, requiredCommand, Error);
                CheckRequired(table.Feedback, requiredFeedback, Error);
            }
            if (errors.Count > 0)
            {
                throw new ProtocolException(string.Join(Environment.NewLine, errors));
            }
            return table;
        }

        private static FrameLayout ParseLayout(ProtocolTable table, JsonObject root, string blockKey, string fieldsKey, LineIndex lines, Action<int, string> error)
        {
            bool modbus = table.IsModbus;
            int blockLine = lines.Of(blockKey);
            int fieldsLine = lines.Of(fieldsKey);
            int address = 0, count = 0, length = 0;
            string node = null;
            if (root[blockKey] is not JsonObject block)
            {
                error(blockLine, $"缺少 {blockKey} 段");
            }
            else if (modbus)
            {
                address = Int(block, "address") ?? -1;
                count = Int(block, "count") ?? 0;
                if (address < 0 || address > 65535)
                {
                    error(blockLine, $"{blockKey}.address 应在 0–65535");
                }
                if (count is < 1 or > 125)
                {
                    error(blockLine, $"{blockKey}.count 应在 1–125（一次读写最多 125 个寄存器）");
                }
            }
            else
            {
                node = Str(block, "node");
                length = Int(block, "length") ?? 0;
                if (!table.IsTcp && string.IsNullOrWhiteSpace(node))
                {
                    error(blockLine, $"{blockKey}.node 不能为空");
                }
                if (length < 1)
                {
                    error(blockLine, $"{blockKey}.length 应大于 0");
                }
            }

            var fields = new List<ProtocolField>();
            var fieldLines = lines.ArrayObjects(fieldsKey);
            if (root[fieldsKey] is not JsonArray array)
            {
                error(fieldsLine, $"缺少 {fieldsKey}");
            }
            else
            {
                for (int i = 0; i < array.Count; i++)
                {
                    int line = i < fieldLines.Count ? fieldLines[i] : fieldsLine;
                    if (array[i] is not JsonObject item)
                    {
                        error(line, $"{fieldsKey}[{i}] 应为对象");
                        continue;
                    }
                    var field = ParseField(item, line, modbus, $"{fieldsKey}[{i}]", error);
                    if (field != null)
                    {
                        fields.Add(field);
                    }
                }
            }
            var layout = new FrameLayout(table, fieldsKey, fields)
            {
                Address = address,
                Count = count,
                Node = node,
                Length = length,
                Line = blockLine,
                FieldsLine = fieldsLine
            };
            CheckLayout(layout, modbus, error);
            if (table.Framing is { } framing && length > 0)
            {
                if (length < framing.HeaderBytes + framing.TrailerBytes)
                {
                    error(blockLine, $"{blockKey}.length {length} 比帧头、长度、校验、帧尾加起来还短");
                }
                foreach (var field in fields)
                {
                    int start = field.At, end = start + field.Bytes(false);
                    if (framing.Reserved(start, end, length))
                    {
                        error(field.Line, $"字段 {field.Name}（字节 {start}–{end - 1}）占到了帧头 / 长度 / 校验 / 帧尾的位置");
                    }
                }
            }
            return layout;
        }

        private static ProtocolField ParseField(JsonObject item, int line, bool modbus, string where, Action<int, string> error)
        {
            foreach (var pair in item)
            {
                if (!FieldKeys.Contains(pair.Key))
                {
                    error(line, $"{where} 有不认识的键 {pair.Key}");
                }
            }
            var field = new ProtocolField
            {
                Name = Str(item, "name"),
                At = Int(item, "at") ?? -1,
                Type = Str(item, "type"),
                Bit = Int(item, "bit") ?? -1,
                Len = Int(item, "len") ?? 0,
                Count = Int(item, "count") ?? 1,
                As = Str(item, "as"),
                Note = Str(item, "note"),
                Trace = item["trace"] is not JsonValue t || !t.TryGetValue<bool>(out var trace) || trace,
                Line = line
            };
            string label = $"{where} {field.Name}";
            if (string.IsNullOrWhiteSpace(field.Name))
            {
                error(line, $"{where} 缺少 name");
                return null;
            }
            if (field.At < 0)
            {
                error(line, $"{label}：at 缺失或为负数");
                return null;
            }
            if (field.Type == null || !Types.Contains(field.Type))
            {
                error(line, $"{label}：type【{field.Type}】不认识，可取 {string.Join(" ", Types)}");
                return null;
            }
            if (modbus && field.Type == "u8")
            {
                error(line, $"{label}：Modbus 字段按寄存器取，不能用 u8");
                return null;
            }
            if (field.IsBit)
            {
                int max = modbus ? 15 : 7;
                if (field.Bit < 0 || field.Bit > max)
                {
                    error(line, $"{label}：bit 应在 0–{max}");
                    return null;
                }
            }
            else if (item.ContainsKey("bit"))
            {
                error(line, $"{label}：只有 bit 类型才能写 bit");
            }
            if (field.Type is "ascii" or "bytes")
            {
                if (field.Len < 1)
                {
                    error(line, $"{label}：{field.Type} 要写 len（字节数）");
                    return null;
                }
                if (modbus && field.Len % 2 != 0)
                {
                    error(line, $"{label}：Modbus 下 len 应为偶数（按整寄存器占用）");
                }
            }
            if (field.Count < 1)
            {
                error(line, $"{label}：count 应大于 0");
                return null;
            }
            if (field.Count > 1 && field.Type is "bit" or "ascii" or "bytes")
            {
                error(line, $"{label}：{field.Type} 不能写 count");
                return null;
            }
            if (item["map"] is JsonObject map)
            {
                field.Map = new Dictionary<long, long>();
                foreach (var pair in map)
                {
                    if (!long.TryParse(pair.Key, out var from) || pair.Value is not JsonValue v || !v.TryGetValue<long>(out var to))
                    {
                        error(line, $"{label}：map 只能是 数字 → 数字");
                        continue;
                    }
                    field.Map[from] = to;
                }
            }
            return field;
        }

        private static void CheckLayout(FrameLayout layout, bool modbus, Action<int, string> error)
        {
            int frameBytes = layout.FrameBytes;
            var names = new Dictionary<string, ProtocolField>(StringComparer.Ordinal);
            var keys = new Dictionary<string, ProtocolField>(StringComparer.Ordinal);
            foreach (var field in layout.Fields)
            {
                if (names.TryGetValue(field.Name, out var same))
                {
                    error(field.Line, $"字段名 {field.Name} 与第 {same.Line} 行重复");
                }
                else
                {
                    names[field.Name] = field;
                }
                if (field.As != null && keys.TryGetValue(field.Key, out var sameKey))
                {
                    error(field.Line, $"字段 {field.Name} 的 as 名 {field.Key} 与第 {sameKey.Line} 行重复");
                }
                keys.TryAdd(field.Key, field);

                // yzc 越界：字段末尾不能超出块长（Modbus 按寄存器数 × 2）
                int start = layout.ByteAt(field), end = start + field.Bytes(modbus);
                if (frameBytes > 0 && end > frameBytes)
                {
                    string unit = modbus ? $"寄存器 {field.At}–{field.At + (field.Bytes(true) + 1) / 2 - 1}，块共 {layout.Count} 个" : $"字节 {start}–{end - 1}，帧共 {frameBytes} 字节";
                    error(field.Line, $"字段 {field.Name} 越界（{unit}）");
                }
            }

            // yzc 非 bit 字段之间不能重叠；bit 字段只查同一位重复（bit 可以落在整数字段上）
            var spans = layout.Fields.Where(f => !f.IsBit).OrderBy(f => layout.ByteAt(f)).ToList();
            for (int i = 0; i < spans.Count; i++)
            {
                int end = layout.ByteAt(spans[i]) + spans[i].Bytes(modbus);
                for (int j = i + 1; j < spans.Count && layout.ByteAt(spans[j]) < end; j++)
                {
                    error(spans[j].Line, $"字段 {spans[j].Name} 与第 {spans[i].Line} 行的 {spans[i].Name} 重叠");
                }
            }
            foreach (var group in layout.Fields.Where(f => f.IsBit).GroupBy(f => (f.At, f.Bit)).Where(g => g.Count() > 1))
            {
                var first = group.First();
                foreach (var other in group.Skip(1))
                {
                    error(other.Line, $"字段 {other.Name} 与第 {first.Line} 行的 {first.Name} 用了同一位（at {first.At} bit {first.Bit}）");
                }
            }
        }

        private static void CheckRequired(FrameLayout layout, IEnumerable<string> required, Action<int, string> error)
        {
            if (required == null)
            {
                return;
            }
            var missing = required.Where(name => layout.Find(name) == null).ToList();
            if (missing.Count > 0)
            {
                // yzc 行为类要用的字段缺失：指到字段列表那一行
                error(layout.FieldsLine, $"{layout.Section} 缺少行为类要用的字段：{string.Join(" ", missing)}");
            }
        }

        private static string Str(JsonObject obj, string key) =>
            obj[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        private static int? Int(JsonObject obj, string key) =>
            obj[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

        public static byte[] ToBytes(ushort[] registers)
        {
            var bytes = new byte[registers.Length * 2];
            for (int i = 0; i < registers.Length; i++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i * 2), registers[i]);
            }
            return bytes;
        }

        public static ushort[] ToRegisters(byte[] bytes)
        {
            var registers = new ushort[bytes.Length / 2];
            for (int i = 0; i < registers.Length; i++)
            {
                registers[i] = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(i * 2));
            }
            return registers;
        }

        /// <summary>
        /// 字段表文件的行号索引：JsonNode 不带位置信息，另用 Utf8JsonReader 扫一遍，记下顶层键和字段数组里每个对象的起始行
        /// </summary>
        private sealed class LineIndex
        {
            private readonly Dictionary<string, int> _keys = new(StringComparer.Ordinal);
            private readonly Dictionary<string, List<int>> _objects = new(StringComparer.Ordinal);

            public LineIndex(string json)
            {
                var bytes = Encoding.UTF8.GetBytes(json);
                var lineStarts = new List<int> { 0 };
                for (int i = 0; i < bytes.Length; i++)
                {
                    if (bytes[i] == '\n')
                    {
                        lineStarts.Add(i + 1);
                    }
                }
                int LineOf(long offset)
                {
                    int index = lineStarts.BinarySearch((int)offset);
                    return (index >= 0 ? index : ~index - 1) + 1;
                }
                try
                {
                    var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                    string topKey = null;
                    while (reader.Read())
                    {
                        if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1)
                        {
                            topKey = reader.GetString();
                            _keys.TryAdd(topKey, LineOf(reader.TokenStartIndex));
                        }
                        else if (reader.TokenType == JsonTokenType.StartObject && reader.CurrentDepth == 2 && topKey != null)
                        {
                            if (!_objects.TryGetValue(topKey, out var list))
                            {
                                _objects[topKey] = list = new List<int>();
                            }
                            list.Add(LineOf(reader.TokenStartIndex));
                        }
                    }
                }
                catch (JsonException)
                {
                    // 格式错误由 JsonNode.Parse 报
                }
            }

            public int Of(string key) => _keys.TryGetValue(key, out var line) ? line : 1;

            public List<int> ArrayObjects(string key) => _objects.TryGetValue(key, out var list) ? list : new List<int>();
        }
    }
}

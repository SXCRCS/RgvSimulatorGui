using System;
using System.Buffers.Binary;
using System.Linq;
using System.Text.Json.Nodes;

namespace Kean.Tools.RgvSimulatorGui.Protocol
{
    /// <summary>
    /// 自定义 TCP 报文的分帧规则（字段表 transport=tcp 时的 framing 段）：帧头 + 长度字段 + … + 校验 + 帧尾。
    /// 字段表里的 at 是整帧里的字节偏移（帧头算第 0 字节），帧头、长度、校验、帧尾这几个位置由这里统一编写，字段不能占用。
    /// </summary>
    /// <example>
    /// "framing": { "head": "cd 20", "tail": "02 ba", "lengthAt": 2, "crc": "crc16-modbus", "crcOrder": "low-first" }
    /// </example>
    internal sealed class FrameSpec
    {
        /// <summary>帧头字节（必填）</summary>
        public byte[] Head { get; private init; } = Array.Empty<byte>();

        /// <summary>帧尾字节（可空）</summary>
        public byte[] Tail { get; private init; } = Array.Empty<byte>();

        /// <summary>长度字段（u16，值 = 整帧字节数）的偏移</summary>
        public int LengthAt { get; private init; }

        /// <summary>校验：crc16-modbus / none</summary>
        public string Crc { get; private init; } = "crc16-modbus";

        /// <summary>校验值低字节在前（GALAXIS：低位在前，高位在后）</summary>
        public bool CrcLowFirst { get; private init; } = true;

        /// <summary>长度字段的字节序（跟字段表的 byteOrder）</summary>
        public bool BigEndian { get; private init; } = true;

        public int CrcSize => Crc == "none" ? 0 : 2;

        /// <summary>帧尾前面的校验 + 帧尾一共几个字节</summary>
        public int TrailerBytes => CrcSize + Tail.Length;

        /// <summary>帧头 + 长度字段占到第几个字节（不含）</summary>
        public int HeaderBytes => Math.Max(Head.Length, LengthAt + 2);

        /// <summary>帧里校验值所在的偏移</summary>
        public int CrcAt(int frameLength) => frameLength - TrailerBytes;

        /// <summary>这个字节范围是不是帧头、长度、校验、帧尾占用的位置（字段表校验用）</summary>
        public bool Reserved(int start, int end, int frameLength) =>
            start < Head.Length
            || (start < LengthAt + 2 && end > LengthAt)
            || end > frameLength - TrailerBytes;

        /// <summary>按规则补齐帧头、长度、校验、帧尾（帧长度就是 frame.Length）</summary>
        public void Seal(byte[] frame)
        {
            Head.CopyTo(frame, 0);
            WriteU16(frame, LengthAt, (ushort)frame.Length, BigEndian);
            int crcAt = CrcAt(frame.Length);
            if (CrcSize > 0)
            {
                ushort crc = Crc16Modbus(frame.AsSpan(0, crcAt));
                WriteU16(frame, crcAt, crc, !CrcLowFirst);
            }
            Tail.CopyTo(frame, frame.Length - Tail.Length);
        }

        /// <summary>检查一整帧：帧头、长度字段、帧尾、校验。通过返回 null，否则返回原因</summary>
        public string Check(ReadOnlySpan<byte> frame)
        {
            if (frame.Length < HeaderBytes + TrailerBytes)
            {
                return $"帧太短（{frame.Length} 字节）";
            }
            if (!frame[..Head.Length].SequenceEqual(Head))
            {
                return $"帧头不是 {Hex(Head)}";
            }
            int length = ReadU16(frame, LengthAt, BigEndian);
            if (length != frame.Length)
            {
                return $"长度字段 {length} 和实际 {frame.Length} 字节对不上";
            }
            if (Tail.Length > 0 && !frame[^Tail.Length..].SequenceEqual(Tail))
            {
                return $"帧尾不是 {Hex(Tail)}（实际 {Hex(frame[^Tail.Length..].ToArray())}）";
            }
            if (CrcSize > 0)
            {
                int crcAt = CrcAt(frame.Length);
                ushort want = Crc16Modbus(frame[..crcAt]);
                ushort got = (ushort)ReadU16(frame, crcAt, !CrcLowFirst);
                if (want != got)
                {
                    return $"CRC 不对（收到 {Hex(frame.Slice(crcAt, 2).ToArray())}，应为 {Hex(CrcBytes(want))}）";
                }
            }
            return null;
        }

        /// <summary>读长度字段（分帧用：先看帧头后面的长度再等够字节）</summary>
        public int ReadLength(ReadOnlySpan<byte> buffer) => ReadU16(buffer, LengthAt, BigEndian);

        private byte[] CrcBytes(ushort crc) => CrcLowFirst ? new[] { (byte)crc, (byte)(crc >> 8) } : new[] { (byte)(crc >> 8), (byte)crc };

        /// <summary>CRC16/MODBUS（初值 0xFFFF，多项式 0xA001 反序）</summary>
        public static ushort Crc16Modbus(ReadOnlySpan<byte> data)
        {
            ushort crc = 0xFFFF;
            foreach (byte b in data)
            {
                crc ^= b;
                for (int i = 0; i < 8; i++)
                {
                    crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xA001) : (ushort)(crc >> 1);
                }
            }
            return crc;
        }

        public static string Hex(byte[] bytes) => string.Join(" ", bytes.Select(b => b.ToString("x2")));

        private static int ReadU16(ReadOnlySpan<byte> frame, int at, bool bigEndian) =>
            bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(frame[at..]) : BinaryPrimitives.ReadUInt16LittleEndian(frame[at..]);

        private static void WriteU16(byte[] frame, int at, ushort value, bool bigEndian)
        {
            if (bigEndian)
            {
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(at), value);
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(at), value);
            }
        }

        /// <summary>解析字段表的 framing 段；有错调 error，返回 null</summary>
        public static FrameSpec Parse(JsonObject block, bool bigEndian, int line, Action<int, string> error)
        {
            if (block == null)
            {
                error(line, "transport 为 tcp 时要写 framing 段（帧头、长度位置、校验、帧尾）");
                return null;
            }
            byte[] head = ParseHex(Str(block, "head"), "framing.head", line, error);
            byte[] tail = ParseHex(Str(block, "tail") ?? "", "framing.tail", line, error);
            int lengthAt = block["lengthAt"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : -1;
            string crc = Str(block, "crc") ?? "crc16-modbus";
            string crcOrder = Str(block, "crcOrder") ?? "low-first";
            if (head == null || head.Length == 0)
            {
                error(line, "framing.head 不能为空（十六进制，如 \"cd 20\"）");
                return null;
            }
            if (lengthAt < 0)
            {
                error(line, "framing.lengthAt 要写（长度字段 u16 的字节偏移，值为整帧字节数）");
                return null;
            }
            if (crc is not ("crc16-modbus" or "none"))
            {
                error(line, $"framing.crc 应为 crc16-modbus 或 none，实际【{crc}】");
                return null;
            }
            if (crcOrder is not ("low-first" or "high-first"))
            {
                error(line, $"framing.crcOrder 应为 low-first 或 high-first，实际【{crcOrder}】");
                return null;
            }
            return tail == null ? null : new FrameSpec
            {
                Head = head,
                Tail = tail,
                LengthAt = lengthAt,
                Crc = crc,
                CrcLowFirst = crcOrder == "low-first",
                BigEndian = bigEndian
            };
        }

        private static byte[] ParseHex(string text, string key, int line, Action<int, string> error)
        {
            var parts = (text ?? "").Replace("0x", "").Split(new[] { ' ', ',', '-' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 1 && parts[0].Length > 2 && parts[0].Length % 2 == 0)
            {
                parts = Enumerable.Range(0, parts[0].Length / 2).Select(i => parts[0].Substring(i * 2, 2)).ToArray();
            }
            var bytes = new byte[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!byte.TryParse(parts[i], System.Globalization.NumberStyles.HexNumber, null, out bytes[i]))
                {
                    error(line, $"{key} 要写十六进制字节（如 \"cd 20\"），实际【{text}】");
                    return null;
                }
            }
            return bytes;
        }

        private static string Str(JsonObject obj, string key) => obj[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    }
}

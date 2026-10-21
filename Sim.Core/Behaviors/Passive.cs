using Kean.Tools.RgvSimulatorGui.Protocol;
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Text;

namespace Kean.Tools.RgvSimulatorGui.Behaviors
{
    /// <summary>
    /// 被动设备（扫码器、安全门，设计文档第 5 节末）：只保存一块 PLC 原始字节（长度取读标签里的字节数），没有自己的行为。
    /// 字段表页可以手改（每个字节一个字段 b0、b1 …）；WCS 写进来、或手改，字节变了就发 changed 事件，交互规则可以接。
    /// 一个读节点一个对象：几台设备共用同一个读标签（安全门）时合成一个。
    /// </summary>
    internal sealed class Passive : IDeviceBehavior, IFieldEditable
    {
        private static readonly ConcurrentDictionary<int, ProtocolTable> Tables = new();

        private readonly string[] _editable;

        public Passive(string name, IReadOnlyList<int> devices, int length)
        {
            Name = name;
            Devices = devices;
            Data = new byte[Math.Max(1, length)];
            _editable = Enumerable.Range(0, Data.Length).Select(i => $"b{i}").ToArray();
        }

        /// <summary>读节点名（{server}.{readTag}）</summary>
        public string Name { get; }

        /// <summary>共用这块数据的设备号</summary>
        public IReadOnlyList<int> Devices { get; }

        /// <summary>PLC 数据块的当前字节</summary>
        public byte[] Data { get; }

        public DeviceKind Kind => DeviceKind.Passive;

        public event Action<string, object> Raised;

        /// <summary>按字节数生成的字段表（b0 … b{n-1}，u8），字段表页和报文追踪用</summary>
        public static ProtocolTable TableOf(int length) => Tables.GetOrAdd(Math.Max(1, length), n =>
        {
            string fields = string.Join(",", Enumerable.Range(0, n).Select(i => $"{{\"name\":\"b{i}\",\"at\":{i},\"type\":\"u8\"}}"));
            string json = $"{{\"name\":\"passive-raw-{n}\",\"transport\":\"opcua\",\"command\":{{\"node\":\"{{server}}.{{writeTag}}\",\"length\":{n}}},"
                          + $"\"feedback\":{{\"node\":\"{{server}}.{{readTag}}\",\"length\":{n}}},\"commandFields\":[{fields}],\"feedbackFields\":[{fields}]}}";
            return ProtocolTable.Parse(json, $"passive-raw-{n}");
        });

        /// <summary>
        /// WCS 写进来的字节：落在这块数据里的部分照写（offset 是写标签相对读标签的字节偏移，超出的部分丢掉）。
        /// 变了发 changed（参数 = 写的设备号）；返回是否变了
        /// </summary>
        public bool Write(int offset, byte[] bytes, int device)
        {
            bool changed = false;
            for (int i = 0; i < bytes.Length; i++)
            {
                int at = offset + i;
                if (at >= 0 && at < Data.Length && Data[at] != bytes[i])
                {
                    Data[at] = bytes[i];
                    changed = true;
                }
            }
            if (changed)
            {
                Raised?.Invoke("changed", device);
            }
            return changed;
        }

        public void OnWrite(Fields command)
        {
            // 写入由宿主按节点直接交给 Write（写标签长度各不相同，不按字段表解）
        }

        public void Tick(TimeSpan elapsed)
        {
        }

        public void Fill(Fields feedback)
        {
            for (int i = 0; i < Data.Length; i++)
            {
                feedback[$"b{i}"] = (long)Data[i];
            }
        }

        public Fields FeedbackFields()
        {
            var fields = new Fields();
            Fill(fields);
            return fields;
        }

        public object Get(string name) => name switch
        {
            "data" => (byte[])Data.Clone(),
            "length" => (long)Data.Length,
            "text" => Encoding.ASCII.GetString(Data).TrimEnd('\0', ' '),
            _ when name.StartsWith('b') && int.TryParse(name[1..], out int i) && i >= 0 && i < Data.Length => (long)Data[i],
            _ => null
        };

        /// <summary>set(下标, 值)：改一个字节</summary>
        public void Invoke(string operation, params object[] args)
        {
            if (operation == "set" && args.Length == 2)
            {
                TrySetField($"b{Convert.ToInt32(args[0])}", Convert.ToInt64(args[1]), out _);
            }
        }

        public IReadOnlyCollection<string> EditableFields => _editable;

        public bool TrySetField(string field, long value, out string error)
        {
            error = null;
            if (field is not { Length: > 1 } || field[0] != 'b' || !int.TryParse(field[1..], out int index) || index < 0 || index >= Data.Length)
            {
                error = $"{field} 不是这块数据里的字节（b0–b{Data.Length - 1}）";
                return false;
            }
            if (value is < 0 or > 255)
            {
                error = $"{field} 要填 0–255";
                return false;
            }
            if (Data[index] != (byte)value)
            {
                Data[index] = (byte)value;
                Raised?.Invoke("changed", Devices.Count > 0 ? Devices[0] : 0);
            }
            return true;
        }
    }
}

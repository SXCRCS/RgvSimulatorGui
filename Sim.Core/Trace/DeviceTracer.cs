using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.Transport;
using System;
using System.Linq;
using System.Threading;

namespace Kean.Tools.RgvSimulatorGui.Trace
{
    /// <summary>
    /// 一台设备的报文追踪：收到的命令按字段名记（ev=cmd），反馈帧按字段比较、只记变化的字段（ev=fb，chg: 字段 → [旧值, 新值]）。
    /// 第一帧反馈记全量（f）。字段表里 trace=false 的字段（心跳、生命计数）不记变化。
    /// </summary>
    internal sealed class DeviceTracer
    {
        private readonly object _lock = new();
        private Fields _lastFeedback;

        public DeviceTracer(int device, ProtocolTable table, string project = null)
        {
            Device = device;
            Table = table;
            File = MessageTrace.FileName(project, table?.Name, device);
        }

        /// <summary>追踪文件名（{项目}-{协议}-{设备号}）</summary>
        public string File { get; }

        public int Device { get; }

        public ProtocolTable Table { get; }

        /// <summary>字段表没加载（单元测试里直接构造设备）时返回 null，不追踪</summary>
        public static DeviceTracer Create(int device, ProtocolTable table, string project = null) => table == null ? null : new DeviceTracer(device, table, project);

        /// <summary>
        /// 整帧命令（OPC 写命令节点）：值为 0 / 空的字段不记（字段表口径：没列出的位置就是 0）
        /// </summary>
        public void Command(byte[] frame)
        {
            if (!MessageTrace.Enabled || frame == null)
            {
                return;
            }
            var fields = Table.Command.Decode(frame, raw: true);
            MessageTrace.Write(File, Device, "cmd", w =>
            {
                if (frame.Length != Table.Command.FrameBytes)
                {
                    w.WriteNumber("len", frame.Length);
                }
                w.WriteStartObject("f");
                foreach (var field in Table.Command.Fields)
                {
                    if (fields.TryGetValue(field.Name, out var value) && !IsEmpty(value))
                    {
                        w.WritePropertyName(field.Name);
                        MessageTrace.WriteValue(w, value);
                    }
                }
                w.WriteEndObject();
            });
        }

        /// <summary>
        /// Modbus 写寄存器：按写入范围落在哪一块（命令块或反馈块，RCS 的应答会写反馈区）解码，记范围内的全部字段（部分写入时 0 也有意义）。
        /// image 为写入后整块寄存器的值
        /// </summary>
        public void ModbusWrite(int address, ushort[] values, Func<int, ushort> read)
        {
            if (!MessageTrace.Enabled)
            {
                return;
            }
            int end = address + values.Length;
            FrameLayout layout = null;
            foreach (var candidate in new[] { Table.Command, Table.Feedback })
            {
                if (address < candidate.Address + candidate.Count && candidate.Address < end)
                {
                    layout = candidate;
                    break;
                }
            }
            if (layout == null)
            {
                MessageTrace.Write(File, Device, "cmd", w =>
                {
                    w.WriteNumber("addr", address);
                    w.WriteString("regs", string.Join(",", values));
                });
                return;
            }
            var image = new ushort[layout.Count];
            for (int i = 0; i < image.Length; i++)
            {
                int register = layout.Address + i;
                image[i] = register >= address && register < end ? values[register - address] : read(register);
            }
            var fields = layout.Decode(image, raw: true);
            MessageTrace.Write(File, Device, "cmd", w =>
            {
                w.WriteNumber("addr", address);
                w.WriteNumber("n", values.Length);
                if (layout == Table.Feedback)
                {
                    w.WriteString("area", "feedback");
                }
                w.WriteStartObject("f");
                foreach (var field in layout.Fields)
                {
                    // yzc 只记写入范围覆盖到的字段
                    int first = layout.Address + field.At, last = first + Math.Max(1, (field.Bytes(true) + 1) / 2) - 1;
                    if (last < address || first >= end || !fields.TryGetValue(field.Name, out var value))
                    {
                        continue;
                    }
                    w.WritePropertyName(field.Name);
                    MessageTrace.WriteValue(w, value);
                }
                w.WriteEndObject();
            });
        }

        /// <summary>反馈帧（OPC 推送的值，或 Modbus 反馈区按 50 ms 采样）：和上一帧比，有变化才记</summary>
        public void Feedback(byte[] frame)
        {
            if (!MessageTrace.Enabled || frame == null)
            {
                return;
            }
            var fields = Table.Feedback.Decode(frame, raw: true);
            lock (_lock)
            {
                var last = _lastFeedback;
                _lastFeedback = fields;
                if (last == null)
                {
                    MessageTrace.Write(File, Device, "fb", w =>
                    {
                        w.WriteStartObject("f");
                        foreach (var pair in fields)
                        {
                            w.WritePropertyName(pair.Key);
                            MessageTrace.WriteValue(w, pair.Value);
                        }
                        w.WriteEndObject();
                    });
                    return;
                }
                var changed = Table.Feedback.Fields
                    .Where(f => f.Trace && fields.ContainsKey(f.Name)
                                && !(last.TryGetValue(f.Name, out var old) && Fields.Same(old, fields[f.Name])))
                    .ToList();
                if (changed.Count == 0)
                {
                    return;
                }
                MessageTrace.Write(File, Device, "fb", w =>
                {
                    w.WriteStartObject("chg");
                    foreach (var field in changed)
                    {
                        w.WriteStartArray(field.Name);
                        MessageTrace.WriteValue(w, last.TryGetValue(field.Name, out var old) ? old : null);
                        MessageTrace.WriteValue(w, fields[field.Name]);
                        w.WriteEndArray();
                    }
                    w.WriteEndObject();
                });
            }
        }

        private static bool IsEmpty(object value) => value switch
        {
            null => true,
            long l => l == 0,
            double d => d == 0,
            string s => s.Length == 0,
            byte[] b => b.All(x => x == 0),
            long[] a => a.All(x => x == 0),
            double[] a => a.All(x => x == 0),
            _ => false
        };
    }

    /// <summary>
    /// Modbus 从站的追踪探针：订阅写入（命令），另起 50 ms 定时器采样反馈区（寄存器由行为线程直接改，没有统一的"变了"通知）
    /// </summary>
    internal sealed class ModbusTraceProbe : IDisposable
    {
        public const int SAMPLE_MS = 50;

        private readonly ModbusTcpSlave _slave;
        private Timer _timer;

        public ModbusTraceProbe(ModbusTcpSlave slave, DeviceTracer tracer)
        {
            _slave = slave;
            Tracer = tracer;
            _slave.Written += OnWritten;
        }

        public DeviceTracer Tracer { get; }

        public void Start()
        {
            _timer ??= new Timer(_ => Sample(), null, 0, SAMPLE_MS);
        }

        public void Stop()
        {
            _timer?.Dispose();
            _timer = null;
        }

        public void Dispose()
        {
            Stop();
            _slave.Written -= OnWritten;
        }

        private void OnWritten(ushort address, ushort[] values) => Tracer.ModbusWrite(address, values, a => _slave[a]);

        private void Sample()
        {
            try
            {
                var layout = Tracer.Table.Feedback;
                var registers = new ushort[layout.Count];
                for (int i = 0; i < registers.Length; i++)
                {
                    registers[i] = _slave[layout.Address + i];
                }
                Tracer.Feedback(ProtocolTable.ToBytes(registers));
            }
            catch
            {
                // 追踪出错不影响模拟
            }
        }
    }
}

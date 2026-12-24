using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.Trace;
using Kean.Tools.RgvSimulatorGui.Transport;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>
    /// 输送线宿主：一个 OPC 服务器上的一组输送线共用一把锁（同一个 PLC），挂在 50 ms 时钟上推进。
    /// 每次推进：受理 WCS 写入 → 各节 Tick → 交互规则 Pump → 把变了的反馈帧推给 OPC。
    /// </summary>
    internal sealed class ConveyorLine : IOpcHost
    {
        private readonly SimClock _clock;
        private readonly Action<TimeSpan> _tick;
        private readonly Action<string> _log;
        private readonly Dictionary<PlcConveyor, Handle> _handles = new();
        private readonly ConcurrentQueue<(PlcConveyor Device, byte[] Frame)> _writes = new();
        private IOpcFramePort _port;

        public ConveyorLine(IEnumerable<PlcConveyor> devices, SimClock clock, SimWorld world, Action<string> log)
        {
            Devices = devices.ToList();
            World = world;
            _clock = clock;
            _log = log ?? (_ => { });
            _tick = Advance;
            foreach (var device in Devices)
            {
                device.Log = _log;
                device.Exists = id => Devices.Any(d => d.DeviceId == id) || world?.Find(id) != null;
                device.Cells = Math.Max(1, world?.Map?.Cells.Count(c => c.Device == device.DeviceId) ?? 0);
                device.IsDock = world?.Docks.Any(d => d.Conveyor == device.DeviceId) == true;
                device.HasRoute = destination => world?.Routes.NextToward(device.DeviceId, destination) != null;
                var handle = new Handle(this, device);
                _handles[device] = handle;
                device.Raised += handle.OnRaised;
            }
            Endpoints = Devices.Select(d => _handles[d].Endpoint).ToList();
        }

        public IReadOnlyList<PlcConveyor> Devices { get; }

        /// <summary>按字段表看 / 改每一节</summary>
        public IEnumerable<IFieldAccess> Fields => _handles.Values;

        public SimWorld World { get; }

        /// <summary>这组输送线的锁：状态只在这把锁里改</summary>
        public object Gate { get; } = new();

        public IReadOnlyList<OpcFrameEndpoint> Endpoints { get; }

        public IEnumerable<string> Servers => Devices.Select(d => d.Server).Distinct();

        public string Summary
        {
            get
            {
                var writer = Devices.FirstOrDefault(d => d.WriteNodeId != null);
                return $"输送线 {Devices.Count} 节（有下行的 {Devices.Count(d => d.WriteNodeId != null)} 节）：读如 {Devices[0].ReadNodeId}，写如 {writer?.WriteNodeId ?? "—"}";
            }
        }

        /// <summary>挂到 OPC 服务器上：推一次当前反馈，开始推进</summary>
        public void Attach(IOpcFramePort port)
        {
            lock (Gate)
            {
                _port = port;
                PushAll();
            }
            Start();
        }

        /// <summary>登记到交互层、挂上时钟（不经 OPC 单独跑时直接调它）</summary>
        public void Start()
        {
            foreach (var handle in _handles.Values)
            {
                World?.Register(handle);
            }
            _clock?.Add(_tick);
        }

        /// <summary>
        /// 收到 WCS 写入的一帧（OPC 回调线程）：只排队，下一次推进时在锁里处理。
        /// 回调可能是在节点管理器的锁里调的，这里不能同步去拿输送线的锁（原因同 <see cref="OpcDeviceHost{TBehavior}"/>）
        /// </summary>
        public void Write(PlcConveyor device, byte[] frame) => _writes.Enqueue((device, frame));

        /// <summary>界面上手工写写区：节点上也写一份，再按 WCS 写入处理</summary>
        public void ManualWrite(PlcConveyor device, byte[] frame)
        {
            _port?.PushWrite(device.WriteNodeId, frame);
            Write(device, frame);
        }

        /// <summary>界面 / 注入：在锁里改，马上推帧</summary>
        public void Update(PlcConveyor device, Action change)
        {
            lock (Gate)
            {
                change();
                Push(device);
            }
        }

        public T Read<T>(Func<T> read)
        {
            lock (Gate)
            {
                return read();
            }
        }

        /// <summary>清写区（DB1）：WCS 写进来的命令原文和写次数归零</summary>
        public void ClearWriteArea(PlcConveyor device)
        {
            lock (Gate)
            {
                device.Writes = 0;
                ClearCommand(device);
            }
        }

        public void Advance(TimeSpan elapsed)
        {
            lock (Gate)
            {
                while (_writes.TryDequeue(out var write))
                {
                    Accept(write.Device, write.Frame);
                }
                foreach (var device in Devices)
                {
                    device.Tick(elapsed);
                }
                // yzc 到末格的 atEnd 马上交给规则：能交出去的在同一拍里交掉，推帧前看不到"停在末格"
                World?.Engine.Pump();
                PushAll();
            }
        }

        /// <summary>解一帧 WCS 写入（在锁里调）</summary>
        private void Accept(PlcConveyor device, byte[] frame)
        {
            device.Writes++;
            device.LastWrite = string.Join(",", frame);
            device.LastWrittenBytes = frame;
            var handle = _handles[device];
            int expected = handle.Table.Command.FrameBytes;
            if (frame.Length < expected - 2)
            {
                _log($"[输送线{device.DeviceId}] 报文只有 {frame.Length} 字节（应为 {expected}），忽略：{device.LastWrite}");
                return;
            }
            var command = handle.DecodeCommand(frame);
            if (command.Int("header") == 2)
            {
                Acknowledge(device);
                return;
            }
            device.OnWrite(command);
        }

        /// <summary>
        /// WCS 应答（标志位 2）：报完成后 RCS 写应答，PLC 收到后清掉这次任务在 DB 区的内容——
        /// 反馈区的状态、指令号、方向、目标清零，写区的命令清零；有货位按光电保持（货还在这节上）。
        /// 不在完成状态时收到的应答（重复应答等）只记日志，不动数据。
        /// </summary>
        private void Acknowledge(PlcConveyor device)
        {
            var instruction = device.Instruction;
            if (!device.Ack())
            {
                _log($"[输送线{device.DeviceId}] 收到 WCS 应答帧（当前不是完成状态，不处理）");
                return;
            }
            ClearCommand(device);
            _log($"[输送线{device.DeviceId}] 收到 WCS 应答 → 清除 DB 区（指令号 {instruction} 的状态、指令号与写区命令），回空闲；有货位保持{(device.HasCargo ? "（有货）" : "")}");
        }

        private void ClearCommand(PlcConveyor device)
        {
            device.LastWrittenBytes = null;
            device.LastWrite = "-";
            _port?.PushWrite(device.WriteNodeId, new byte[OpcNodeName.BytesOf(device.WriteTag)]);
        }

        private void PushAll()
        {
            foreach (var device in Devices)
            {
                Push(device);
            }
        }

        /// <summary>推一节的反馈帧（在锁里调）；帧没变服务器不推，追踪也不记</summary>
        private void Push(PlcConveyor device)
        {
            if (_port == null)
            {
                return;
            }
            var frame = device.BuildFrame();
            if (_port.PushRead(device.ReadNodeId, frame))
            {
                _handles[device].Tracer?.Feedback(frame);
            }
        }

        public void Dispose()
        {
            _clock?.Remove(_tick);
            foreach (var handle in _handles.Values)
            {
                handle.Device.Raised -= handle.OnRaised;
                handle.Endpoint.Written = null;
                World?.Unregister(handle.Device.DeviceId);   // 进行中的交接作废，规则引擎会释放提升机
            }
        }

        private sealed class Handle : IDeviceHandle, IFieldAccess
        {
            private readonly ConveyorLine _line;

            public Handle(ConveyorLine line, PlcConveyor device)
            {
                _line = line;
                Device = device;
                Table = device.Table ?? ProtocolCatalog.Current.PlcConveyor;
                TraceFile = MessageTrace.FileName(device.Project, Table.Name, device.DeviceId);
                // yzc 只有 10 字节报文的输送线按字段表追踪
                Tracer = device.FrameLength == 10 ? DeviceTracer.Create(device.DeviceId, Table, device.Project) : null;
                Endpoint = new OpcFrameEndpoint
                {
                    ReadNodeId = device.ReadNodeId,
                    WriteNodeId = device.WriteNodeId,       // 没有下行标签的输送线（只上报、不接 WCS 指令）为 null，不建写节点
                    ReadDescription = $"输送线{device.DeviceId} PLC→WCS",
                    WriteDescription = $"输送线{device.DeviceId} WCS→PLC",
                    WriteLength = OpcNodeName.BytesOf(device.WriteTag),
                    InitialRead = device.BuildFrame(),
                    Written = bytes =>
                    {
                        Tracer?.Command(bytes);
                        line.Write(device, bytes);
                    }
                };
                Tracer?.Feedback(Endpoint.InitialRead);
            }

            public PlcConveyor Device { get; }

            public ProtocolTable Table { get; }

            public DeviceTracer Tracer { get; }

            public OpcFrameEndpoint Endpoint { get; }

            int IDeviceHandle.Device => Device.DeviceId;

            int IFieldAccess.Device => Device.DeviceId;

            string IFieldAccess.Behavior => nameof(PlcConveyor);

            IReadOnlyCollection<string> IFieldAccess.EditableFields => Device.EditableFields;

            bool IFieldAccess.EchoesCommand => true;

            (Fields Feedback, Fields Command) IFieldAccess.ReadFields() => _line.Read(() => (Device.FeedbackFields(),
                Device.LastWrittenBytes is { Length: > 0 } bytes ? DecodeCommand(bytes) : null));

            string IFieldAccess.SetField(string field, long value)
            {
                string error = null;
                _line.Update(Device, () => Device.TrySetField(field, value, out error));
                return error;
            }

            /// <summary>按字段表解一帧命令，短的补 0</summary>
            public Fields DecodeCommand(byte[] frame)
            {
                var padded = new byte[Math.Max(Table.Command.FrameBytes, frame.Length)];
                frame.CopyTo(padded, 0);
                return Table.Command.Decode(padded);
            }

            public string TraceFile { get; }

            public DeviceKind Kind => DeviceKind.Conveyor;

            public IDeviceBehavior Behavior => Device;

            public void Mutate(Action<IDeviceBehavior> change)
            {
                lock (_line.Gate)
                {
                    change(Device);
                }
            }

            public T Read<T>(Func<IDeviceBehavior, T> read)
            {
                lock (_line.Gate)
                {
                    return read(Device);
                }
            }

            public void Commit()
            {
                lock (_line.Gate)
                {
                    _line.Push(Device);
                }
            }

            public void OnRaised(string name, object arg)
            {
                _line.World?.Engine.Enqueue(Device.DeviceId, name, arg);
                MessageTrace.Write(TraceFile, Device.DeviceId, "event", w => w.WriteString("name", name));
            }
        }
    }
}

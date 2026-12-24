using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.Trace;
using Kean.Tools.RgvSimulatorGui.Transport;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>
    /// 设备宿主的公共部分：一把锁串起"收到写入、时钟推进、界面手改"三个入口，行为类只在锁里被调用；行为类的事件记进报文追踪。
    /// </summary>
    internal abstract class DeviceHost<TBehavior> : IDisposable, IDeviceHandle, IFieldAccess where TBehavior : IDeviceBehavior
    {
        private readonly SimClock _clock;
        private readonly Action<TimeSpan> _tick;

        protected DeviceHost(int device, ProtocolTable table, TBehavior behavior, SimClock clock, Action<string> log, string project = null)
        {
            Device = device;
            Table = table;
            Project = project;
            TraceFile = MessageTrace.FileName(project, table?.Name, device);
            Behavior = behavior;
            Log = log ?? (_ => { });
            _clock = clock;
            _tick = Advance;
            behavior.Raised += OnRaised;
        }

        public int Device { get; }

        /// <summary>归属项目；null = 界面参数框 / --scenario 手工建的</summary>
        public string Project { get; }

        /// <summary>报文追踪文件名（{项目}-{协议}-{设备号}）</summary>
        public string TraceFile { get; }

        public ProtocolTable Table { get; }

        public TBehavior Behavior { get; }

        /// <summary>行为类的锁：行为类的状态只在这把锁里改</summary>
        public object Gate { get; } = new();

        protected Action<string> Log { get; }

        /// <summary>交互层（规则引擎）；null = 不参与交互</summary>
        public SimWorld World { get; init; }

        public DeviceKind Kind => Behavior.Kind;

        IDeviceBehavior IDeviceHandle.Behavior => Behavior;

        /// <summary>交互层：在锁里改，不刷反馈（引擎一轮结束统一 Commit）</summary>
        public void Mutate(Action<IDeviceBehavior> change)
        {
            lock (Gate)
            {
                change(Behavior);
            }
        }

        T IDeviceHandle.Read<T>(Func<IDeviceBehavior, T> read)
        {
            lock (Gate)
            {
                return read(Behavior);
            }
        }

        public void Commit()
        {
            lock (Gate)
            {
                Flush();
            }
        }

        /// <summary>挂到时钟上开始推进（传输层起来之后再调）</summary>
        protected void StartClock() => _clock?.Add(_tick);

        /// <summary>界面手改 / 故障注入：在锁里改行为类，马上把反馈刷出去</summary>
        public void Update(Action<TBehavior> change)
        {
            lock (Gate)
            {
                change(Behavior);
                Flush();
            }
        }

        /// <summary>在锁里读行为类（读多个相关字段时用，保证是同一时刻的值）</summary>
        public T Read<T>(Func<TBehavior, T> read)
        {
            lock (Gate)
            {
                return read(Behavior);
            }
        }

        // ===== IFieldAccess =====

        string IFieldAccess.Behavior => Behavior is Handshake handshake ? handshake.Spec.Name : typeof(TBehavior).Name;

        IReadOnlyCollection<string> IFieldAccess.EditableFields => (Behavior as IFieldEditable)?.EditableFields ?? Array.Empty<string>();

        public virtual bool EchoesCommand => false;

        public virtual (Fields Feedback, Fields Command) ReadFields() => Read(b => (FeedbackOf(b), (Fields)null));

        string IFieldAccess.SetField(string field, long value)
        {
            string error = $"{field} 不能手改";
            Update(b => (b as IFieldEditable)?.TrySetField(field, value, out error));
            return error;
        }

        protected static Fields FeedbackOf(TBehavior behavior)
        {
            var fields = new Fields();
            behavior.Fill(fields);
            return fields;
        }

        /// <summary>推进一次（时钟调；测试里不挂时钟，直接调它）</summary>
        public void Advance(TimeSpan elapsed)
        {
            lock (Gate)
            {
                Behavior.Tick(elapsed);
                AfterTick();
                // yzc 本拍发的事件马上交给规则推进，在刷反馈之前：事件引起的变化和设备自己的变化落在同一帧
                World?.Engine.Pump();
                Flush();
            }
        }

        /// <summary>推进之后、刷反馈之前（在锁里调）：OPC 宿主在这里处理排队的命令</summary>
        protected virtual void AfterTick()
        {
        }

        /// <summary>按行为类的 Fill 编反馈帧，交给传输层（在锁里调）</summary>
        protected abstract void Flush();

        private void OnRaised(string name, object arg)
        {
            if (name != "warn")
            {
                World?.Engine.Enqueue(Device, name, arg);
            }
            // yzc 告警单独成一类事件（ev=warn），其余为 ev=event（arrive / leave / lift / lower …）
            MessageTrace.Write(TraceFile, Device, name == "warn" ? "warn" : "event", w =>
            {
                if (name == "warn")
                {
                    w.WriteString("msg", arg?.ToString());
                    return;
                }
                w.WriteString("name", name);
                if (arg != null)
                {
                    w.WritePropertyName("arg");
                    MessageTrace.WriteValue(w, arg is int i ? (long)i : arg);
                }
            });
        }

        public virtual void Dispose()
        {
            _clock?.Remove(_tick);
            Behavior.Raised -= OnRaised;
        }
    }

    /// <summary>
    /// Modbus 设备宿主：从站（传输层）+ 字段表 + 行为类。
    /// 写入覆盖触发字段（智世车是 update）时，解出整块命令交给行为类；行为类改了命令字段（受理后清 update）就写回命令区。
    /// 每次推进后按 Fill 把反馈编进反馈区（没填的字段保持寄存器原值）。
    /// </summary>
    internal sealed class ModbusDeviceHost<TBehavior> : DeviceHost<TBehavior>, IFieldPort where TBehavior : IDeviceBehavior
    {
        private readonly int _triggerRegister = -1;

        public ModbusDeviceHost(int device, ProtocolTable table, TBehavior behavior, ModbusTcpSlave slave, string triggerField, SimClock clock, Action<string> log, string project = null)
            : base(device, table, behavior, clock, log, project)
        {
            // yzc triggerField 为 null：扫描型设备（提升机 PLC），不按写入触发，行为类每个扫描周期自己读写区
            if (triggerField != null)
            {
                var trigger = table.Command.Find(triggerField) ?? throw new ProtocolException($"{table.Name} 的命令区没有触发字段 {triggerField}");
                _triggerRegister = table.Command.Address + trigger.At;
            }
            Slave = slave;
            slave.Written += OnWritten;
            if (behavior is IScannedDevice scanned)
            {
                scanned.Port = this;
            }
            lock (Gate)
            {
                Flush();
            }
        }

        public ModbusTcpSlave Slave { get; private set; }

        /// <summary>开始监听并挂上时钟</summary>
        public void Start()
        {
            Slave.Start();
            StartClock();
        }

        /// <summary>换绑 IP / 端口：命令区、反馈区原样搬到新从站，追踪跟着走，旧从站由调用方释放</summary>
        public void Attach(ModbusTcpSlave slave)
        {
            lock (Gate)
            {
                var old = Slave;
                foreach (var layout in new[] { Table.Command, Table.Feedback })
                {
                    slave.WriteBlock(layout.Address, old.ReadBlock(layout.Address, layout.Count));
                }
                old.Written -= OnWritten;
                slave.Written += OnWritten;
                Slave = slave;
            }
        }

        private void OnWritten(ushort address, ushort[] values)
        {
            // yzc 写入覆盖触发字段才交给行为类判定（FC06 / FC16 都算）
            if (_triggerRegister < 0 || _triggerRegister < address || _triggerRegister >= address + values.Length)
            {
                return;
            }
            lock (Gate)
            {
                var layout = Table.Command;
                var registers = Slave.ReadBlock(layout.Address, layout.Count);
                var before = layout.Decode(registers);
                var command = layout.Decode(registers);
                Behavior.OnWrite(command);
                var changed = new Fields();
                foreach (var pair in command)
                {
                    if (!before.TryGetValue(pair.Key, out var old) || !Fields.Same(old, pair.Value))
                    {
                        changed[pair.Key] = pair.Value;
                    }
                }
                if (changed.Count > 0)
                {
                    var frame = ProtocolTable.ToBytes(registers);
                    layout.EncodeInto(frame, changed);
                    Slave.WriteBlock(layout.Address, ProtocolTable.ToRegisters(frame));
                }
                Flush();
            }
        }

        protected override void Flush()
        {
            var layout = Table.Feedback;
            var fields = new Fields();
            Behavior.Fill(fields);
            var current = Slave.ReadBlock(layout.Address, layout.Count);
            var frame = ProtocolTable.ToBytes(current);
            layout.EncodeInto(frame, fields);
            WriteChanged(layout.Address, current, ProtocolTable.ToRegisters(frame));
        }

        /// <summary>只写变了的寄存器：WCS 也会写反馈区（提升机的 taskUpdate=2），整块回写会把它盖掉</summary>
        private void WriteChanged(int address, ushort[] current, ushort[] wanted)
        {
            // yzc 从第一个变化到最后一个变化一次写入（主站不会读到写了一半的帧），没变的寄存器不碰
            int first = 0, last = wanted.Length - 1;
            while (first < wanted.Length && current[first] == wanted[first])
            {
                first++;
            }
            if (first == wanted.Length)
            {
                return;
            }
            while (current[last] == wanted[last])
            {
                last--;
            }
            Slave.WriteBlock(address + first, wanted[first..(last + 1)]);
        }

        // ===== IFieldPort：按字段名直接读写寄存器（扫描型设备用）=====

        private long ReadField(FrameLayout layout, string name) => layout.Decode(Slave.ReadBlock(layout.Address, layout.Count)).Int(name);

        private void WriteField(FrameLayout layout, string name, long value)
        {
            var current = Slave.ReadBlock(layout.Address, layout.Count);
            var frame = ProtocolTable.ToBytes(current);
            layout.EncodeInto(frame, new Fields { [name] = value });
            WriteChanged(layout.Address, current, ProtocolTable.ToRegisters(frame));
        }

        public long Command(string name) => ReadField(Table.Command, name);

        public void SetCommand(string name, long value) => WriteField(Table.Command, name, value);

        public long Feedback(string name) => ReadField(Table.Feedback, name);

        public void SetFeedback(string name, long value) => WriteField(Table.Feedback, name, value);

        public override void Dispose()
        {
            base.Dispose();
            Slave.Written -= OnWritten;
            Slave.Dispose();
        }
    }

    /// <summary>能挂到一台 OPC 服务器上的宿主：启动前交出节点，启动后挂上去开始推进</summary>
    internal interface IOpcHost : IDisposable
    {
        /// <summary>要在服务器上建的节点</summary>
        IReadOnlyList<OpcFrameEndpoint> Endpoints { get; }

        /// <summary>用到的 RCS 连接名（appsettings 的 Connections:OpcUa:{名字}）</summary>
        IEnumerable<string> Servers { get; }

        /// <summary>启动日志里的一行说明</summary>
        string Summary { get; }

        /// <summary>服务器起来后调一次：推一次当前反馈，开始推进</summary>
        void Attach(IOpcFramePort port);
    }

    /// <summary>
    /// OPC 设备宿主：一对字节串节点（读 = 反馈，写 = 命令）+ 字段表 + 行为类。
    /// 每次写命令节点都解码后交给行为类判定（第 8 节第 1 条）；反馈帧真正变了才更新读节点（第 8 节第 2 条）。
    /// </summary>
    /// <remarks>
    /// OPC 的写回调可能是在节点管理器的锁里调的：这里不能同步去拿行为类的锁再推读节点（时钟线程是先拿行为类的锁再推节点，会互相等）。
    /// 所以写入先排队，由时钟线程在下一次推进里（锁内）交给行为类——和老模拟器"转回界面线程再处理"一样是异步的。
    /// </remarks>
    internal sealed class OpcDeviceHost<TBehavior> : DeviceHost<TBehavior>, IOpcHost where TBehavior : IDeviceBehavior
    {
        private readonly DeviceTracer _tracer;
        private readonly ConcurrentQueue<byte[]> _pending = new();
        private IOpcFramePort _server;

        public OpcDeviceHost(int device, ProtocolTable table, TBehavior behavior, string server, string readTag, string writeTag, SimClock clock, Action<string> log, string project = null,
            string nodeTemplate = null)
            : base(device, table, behavior, clock, log, project)
        {
            Server = server;
            ReadTag = readTag;
            WriteTag = writeTag;
            NodeTemplate = nodeTemplate ?? OpcNodeName.Legacy;
            // 反馈帧长度跟读标签里的字节数走（DB553.0,b,84 → 84），不足字段表的长度按字段表
            FrameLength = Math.Max(table.Feedback.FrameBytes, OpcNodeName.BytesOf(readTag));
            _tracer = DeviceTracer.Create(device, table, project);
            Endpoint = new OpcFrameEndpoint
            {
                ReadNodeId = ReadNodeId,
                WriteNodeId = WriteNodeId,
                ReadDescription = $"设备{device} PLC→WCS",
                WriteDescription = $"设备{device} WCS→PLC",
                WriteLength = OpcNodeName.BytesOf(writeTag),
                Written = OnWritten
            };
            lock (Gate)
            {
                Endpoint.InitialRead = BuildFrame();
            }
            _tracer?.Feedback(Endpoint.InitialRead);
        }

        public string Server { get; }
        public string ReadTag { get; }
        public string WriteTag { get; }
        public string NodeTemplate { get; }
        public string ReadNodeId => OpcNodeName.Of(NodeTemplate, Server, ReadTag);

        /// <summary>写节点名；没有写标签为 null（不建写节点）</summary>
        public string WriteNodeId => OpcNodeName.Of(NodeTemplate, Server, WriteTag);
        public int FrameLength { get; }

        /// <summary>登记到 OPC 服务器上的节点（启动服务器前交给它）</summary>
        public OpcFrameEndpoint Endpoint { get; }

        IReadOnlyList<OpcFrameEndpoint> IOpcHost.Endpoints => new[] { Endpoint };

        IEnumerable<string> IOpcHost.Servers => new[] { Server };

        string IOpcHost.Summary => $"{typeof(TBehavior).Name} {Device}：读 {ReadNodeId}，写 {WriteNodeId ?? "—"}";

        /// <summary>最近一次收到的命令帧</summary>
        public byte[] LastCommandFrame { get; private set; }

        public override bool EchoesCommand => true;

        public override (Fields Feedback, Fields Command) ReadFields() =>
            Read(b => (FeedbackOf(b), LastCommandFrame is { } frame ? Table.Command.Decode(frame) : null));

        /// <summary>服务器起来后挂上（传它的节点管理器）：推一次当前反馈，开始推进</summary>
        public void Attach(IOpcFramePort server)
        {
            lock (Gate)
            {
                _server = server;
                Flush();
            }
            StartClock();
        }

        public int SubscriberCount => _server?.SubscriberCount(ReadNodeId) ?? 0;

        /// <summary>界面上手工下命令：写到写节点上，并按收到命令处理（和 RCS 写进来的效果一致）</summary>
        public void ManualCommand(byte[] frame)
        {
            _server?.PushWrite(WriteNodeId, frame);
            OnWritten(frame);
        }

        /// <summary>WCS 写了命令节点（OPC 服务器线程）：记追踪、排队，下一次推进时处理</summary>
        private void OnWritten(byte[] frame)
        {
            _tracer?.Command(frame);
            _pending.Enqueue(frame);
        }

        protected override void AfterTick()
        {
            // yzc 先推进再受理：受理当拍不计入"接收"保持时间，状态 1 至少保持 acceptHoldMs
            while (_pending.TryDequeue(out var frame))
            {
                LastCommandFrame = frame;
                Behavior.OnWrite(Table.Command.Decode(frame));
            }
        }

        /// <summary>按当前状态编一帧反馈（在锁里调）</summary>
        public byte[] BuildFrame()
        {
            var fields = new Fields();
            Behavior.Fill(fields);
            var frame = new byte[FrameLength];
            Table.Feedback.EncodeInto(frame, fields);
            return frame;
        }

        protected override void Flush()
        {
            var frame = BuildFrame();
            if (_server?.PushRead(ReadNodeId, frame) == true)
            {
                _tracer?.Feedback(frame);
            }
        }

        public override void Dispose()
        {
            base.Dispose();
            Endpoint.Written = null;
        }
    }

    /// <summary>
    /// OPC 按单字节节点写命令的设备宿主（标准提升机）：读节点是整块 DB2，写节点是按字节拆的 DB1.{基址+偏移},b,1；
    /// 另有一个读节点 DB1.{基址+8},b,2，WCS 取车前回读入车完成 / 出车完成这两个字节。
    /// 每个字节写按到达顺序排进队列，由时钟线程交给行为类（避免在节点管理器锁里碰行为类锁）。
    /// </summary>
    internal sealed class OpcByteHost<TBehavior> : DeviceHost<TBehavior>, IOpcHost where TBehavior : IDeviceBehavior, IByteWriteBehavior
    {
        private readonly DeviceTracer _tracer;
        private const int DoneOffset = 8;   // 入车完成在字节 8，出车完成在字节 9
        private readonly string _doneNodeId;
        private readonly ConcurrentQueue<(int Offset, byte Value)> _pending = new();
        private readonly List<OpcFrameEndpoint> _writeEndpoints = new();
        private readonly List<OpcFrameEndpoint> _endpoints = new();
        private IOpcFramePort _server;

        public OpcByteHost(int device, ProtocolTable table, TBehavior behavior, string server, string readTag, string writeTag,
            SimClock clock, Action<string> log, string project = null, string nodeTemplate = null)
            : base(device, table, behavior, clock, log, project)
        {
            Server = server;
            ReadTag = readTag;
            WriteTag = writeTag;
            NodeTemplate = nodeTemplate ?? OpcNodeName.Legacy;
            FrameLength = Math.Max(table.Feedback.FrameBytes, OpcNodeName.BytesOf(readTag));
            _tracer = DeviceTracer.Create(device, table, project);
            ReadEndpoint = new OpcFrameEndpoint
            {
                ReadNodeId = OpcNodeName.Of(NodeTemplate, Server, ReadTag),
                ReadDescription = $"设备{device} PLC→WCS"
            };
            lock (Gate)
            {
                ReadEndpoint.InitialRead = BuildFrame();
            }
            _tracer?.Feedback(ReadEndpoint.InitialRead);
            _endpoints.Add(ReadEndpoint);

            if (!TryParseWriteTag(WriteTag, out string db, out int start))
            {
                throw new ArgumentException($"设备{device} 的 writeTag「{WriteTag}」应为 DB号.起始字节,b,长度", nameof(writeTag));
            }
            _doneNodeId = OpcNodeName.Of(NodeTemplate, Server, $"{db}.{start + DoneOffset},b,2");
            _endpoints.Add(new OpcFrameEndpoint
            {
                ReadNodeId = _doneNodeId,
                ReadDescription = $"设备{device} 完成字节回读",
                InitialRead = new byte[2]
            });
            int length = Math.Max(OpcNodeName.BytesOf(WriteTag), table.Command.FrameBytes);
            for (int offset = 0; offset < length; offset++)
            {
                int captured = offset;
                var endpoint = new OpcFrameEndpoint
                {
                    WriteNodeId = OpcNodeName.Of(NodeTemplate, Server, $"{db}.{start + offset},b,1"),
                    WriteDescription = $"设备{device} WCS→PLC 字节 {offset}",
                    WriteLength = 1,
                    Written = bytes =>
                    {
                        if (bytes != null && bytes.Length > 0)
                        {
                            _pending.Enqueue((captured, bytes[0]));
                        }
                    }
                };
                _writeEndpoints.Add(endpoint);
                _endpoints.Add(endpoint);
            }
        }

        public string Server { get; }
        public string ReadTag { get; }
        public string WriteTag { get; }
        public string NodeTemplate { get; }
        public string ReadNodeId => ReadEndpoint.ReadNodeId;
        public int FrameLength { get; }
        public OpcFrameEndpoint ReadEndpoint { get; }

        /// <summary>全部节点：两个读节点在前，后面是 DB1 的单字节写节点</summary>
        public IReadOnlyList<OpcFrameEndpoint> Endpoints => _endpoints;

        public IReadOnlyList<OpcFrameEndpoint> WriteEndpoints => _writeEndpoints;

        IEnumerable<string> IOpcHost.Servers => new[] { Server };

        string IOpcHost.Summary => $"{typeof(TBehavior).Name} {Device}：读 {ReadNodeId}，{WriteEndpoints.Count} 个单字节写节点";

        /// <summary>服务器起来后挂上（传它的节点管理器）：推一次当前反馈，开始推进</summary>
        public void Attach(IOpcFramePort server)
        {
            lock (Gate)
            {
                _server = server;
                Flush();
            }
            StartClock();
        }

        protected override void AfterTick()
        {
            while (_pending.TryDequeue(out var write))
            {
                Behavior.OnByteWrite(write.Offset, write.Value);
            }
        }

        protected override void Flush()
        {
            var frame = BuildFrame();
            if (_server?.PushRead(ReadNodeId, frame) == true)
            {
                _tracer?.Feedback(frame);
            }
            _server?.PushRead(_doneNodeId, new[] { Behavior.ReadByte(DoneOffset), Behavior.ReadByte(DoneOffset + 1) });
        }

        private byte[] BuildFrame()
        {
            var fields = new Fields();
            Behavior.Fill(fields);
            var frame = new byte[FrameLength];
            Table.Feedback.EncodeInto(frame, fields);
            return frame;
        }

        private static bool TryParseWriteTag(string tag, out string db, out int start)
        {
            db = null;
            start = 0;
            if (string.IsNullOrWhiteSpace(tag))
            {
                return false;
            }
            int dot = tag.IndexOf('.');
            int comma = tag.IndexOf(',');
            if (dot <= 0 || comma <= dot + 1)
            {
                return false;
            }
            db = tag[..dot];
            return int.TryParse(tag.Substring(dot + 1, comma - dot - 1).Trim(), out start);
        }

        public override void Dispose()
        {
            base.Dispose();
            foreach (var endpoint in _writeEndpoints)
            {
                endpoint.Written = null;
            }
        }
    }
}

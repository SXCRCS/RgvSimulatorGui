using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.Trace;
using Kean.Tools.RgvSimulatorGui.Transport;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>
    /// 被动设备宿主：一个读节点（PLC 数据块）+ 共用它的几台设备各自的写节点。
    /// WCS 写某台设备的写节点：写标签和读标签在同一个 DB 且地址落在读的范围里，就按 PLC 内存照写进这块数据（扫描器读写同一个标签、安全门写 DB1.1001 落在读的 DB1.1000,b,11 里），否则只记追踪。
    /// 数据变了就推读节点；手改走 <see cref="Update"/>。
    /// </summary>
    internal sealed class PassiveHost : IDeviceHandle, IOpcHost, IFieldAccess
    {
        private readonly DeviceTracer _tracer;
        private readonly (string Db, int Offset) _readArea;
        private readonly Action<string> _log;
        private IOpcFramePort _port;

        /// <param name="members">共用这个读节点的设备：设备号 + 写标签（没有写标签为 null）</param>
        /// <param name="nodeTemplate">节点名模板（{server}、{tag}）；null = 老 RCS 的 {server}.{tag}</param>
        public PassiveHost(string project, string server, string readTag, IReadOnlyList<(int Id, string WriteTag)> members, Action<string> log,
            string nodeTemplate = null)
        {
            Project = project;
            Server = server;
            ReadTag = readTag;
            Members = members;
            NodeTemplate = nodeTemplate ?? OpcNodeName.Legacy;
            _log = log ?? (_ => { });
            int length = OpcNodeName.BytesOf(readTag);
            Behavior = new Passive(OpcNodeName.Of(NodeTemplate, server, readTag), members.Select(m => m.Id).ToList(), length);
            Table = Passive.TableOf(length);
            _readArea = Area(readTag);
            _tracer = DeviceTracer.Create(Device, Table, project);
            TraceFile = _tracer.File;
            Behavior.Raised += OnRaised;

            var endpoints = new List<OpcFrameEndpoint>
            {
                new()
                {
                    ReadNodeId = Name,
                    ReadDescription = $"被动设备 {string.Join("/", Behavior.Devices)} PLC→WCS",
                    InitialRead = (byte[])Behavior.Data.Clone(),
                    // 读写同一个标签（扫描器）：写处理挂在读节点上
                    WriteNodeId = members.Any(m => m.WriteTag == readTag) ? Name : null,
                    WriteLength = length,
                    Written = members.FirstOrDefault(m => m.WriteTag == readTag) is { WriteTag: not null } same ? bytes => OnWritten(same.Id, same.WriteTag, bytes) : null
                }
            };
            foreach (var member in members.Where(m => !string.IsNullOrWhiteSpace(m.WriteTag) && m.WriteTag != readTag))
            {
                var target = member;
                endpoints.Add(new OpcFrameEndpoint
                {
                    WriteNodeId = OpcNodeName.Of(NodeTemplate, server, member.WriteTag),
                    WriteDescription = $"被动设备 {member.Id} WCS→PLC",
                    WriteLength = OpcNodeName.BytesOf(member.WriteTag),
                    Written = bytes => OnWritten(target.Id, target.WriteTag, bytes)
                });
            }
            Endpoints = endpoints;
        }

        public string Project { get; }
        public string Server { get; }
        public string NodeTemplate { get; }
        public string ReadTag { get; }
        public string Name => Behavior.Name;
        public IReadOnlyList<(int Id, string WriteTag)> Members { get; }
        public Passive Behavior { get; }
        public ProtocolTable Table { get; }

        /// <summary>登记到 OPC 服务器上的节点（启动服务器前交给它）</summary>
        public IReadOnlyList<OpcFrameEndpoint> Endpoints { get; }

        IEnumerable<string> IOpcHost.Servers => new[] { Server };

        string IOpcHost.Summary => $"被动设备 {string.Join("/", Behavior.Devices)}：{Name}";

        /// <summary>交互层；null = 不参与</summary>
        public SimWorld World { get; init; }

        public object Gate { get; } = new();

        /// <summary>最近一次 WCS 写入（设备号、写标签、字节）</summary>
        public string LastWrite { get; private set; } = "-";

        // ===== IDeviceHandle =====

        public int Device => Members.Count > 0 ? Members[0].Id : 0;

        public DeviceKind Kind => DeviceKind.Passive;

        IDeviceBehavior IDeviceHandle.Behavior => Behavior;

        public string TraceFile { get; }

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

        public T Read<T>(Func<Passive, T> read)
        {
            lock (Gate)
            {
                return read(Behavior);
            }
        }

        string IFieldAccess.Behavior => nameof(Passive);

        IReadOnlyCollection<string> IFieldAccess.EditableFields => Behavior.EditableFields;

        bool IFieldAccess.EchoesCommand => false;

        (Fields Feedback, Fields Command) IFieldAccess.ReadFields() => Read(b => (b.FeedbackFields(), (Fields)null));

        string IFieldAccess.SetField(string field, long value)
        {
            string error = null;
            Update(b => b.TrySetField(field, value, out error));
            return error;
        }

        public void Commit() => Flush();

        /// <summary>服务器起来后挂上（传它的节点管理器），推一次当前数据</summary>
        public void Attach(IOpcFramePort port)
        {
            _port = port;
            Flush();
        }

        /// <summary>界面手改：在锁里改，马上推</summary>
        public void Update(Action<Passive> change)
        {
            lock (Gate)
            {
                change(Behavior);
            }
            Flush();
        }

        private void OnWritten(int device, string writeTag, byte[] bytes)
        {
            MessageTrace.Write(TraceFile, device, "cmd", w =>
            {
                w.WriteString("node", OpcNodeName.Of(NodeTemplate, Server, writeTag));
                w.WritePropertyName("bytes");
                MessageTrace.WriteValue(w, bytes);
            });
            lock (Gate)
            {
                LastWrite = $"{device} → {writeTag}：{string.Join(",", bytes)}";
                var area = Area(writeTag);
                // yzc 写标签与读标签同一个 DB、地址落在读的范围里：按 PLC 内存写进这块数据（不在范围里的只记追踪）
                if (area.Db != null && string.Equals(area.Db, _readArea.Db, StringComparison.OrdinalIgnoreCase))
                {
                    Behavior.Write(area.Offset - _readArea.Offset, bytes, device);
                }
            }
            Flush();
        }

        /// <summary>
        /// 推当前数据。不能拿着 Gate 推：WCS 写入的回调是先拿节点管理器的锁再拿 Gate，反过来会互相等。
        /// 推的过程中数据又变了就再推一次，保证最后推出去的是最新的
        /// </summary>
        private void Flush()
        {
            byte[] frame;
            do
            {
                frame = Read(b => (byte[])b.Data.Clone());
                if (_port?.PushRead(Name, frame) == true)
                {
                    _tracer?.Feedback(frame);
                }
            }
            while (!Read(b => b.Data.AsSpan().SequenceEqual(frame)));
        }

        private void OnRaised(string name, object arg)
        {
            World?.Engine.Enqueue(Device, name, arg);
            MessageTrace.Write(TraceFile, Device, "event", w =>
            {
                w.WriteString("name", name);
                if (arg is int i)
                {
                    w.WriteNumber("arg", i);
                }
            });
        }

        /// <summary>标签的数据块和起始字节（DB1.1001,b,1 → DB1, 1001）；解析不了 Db 为 null</summary>
        private static (string Db, int Offset) Area(string tag)
        {
            var head = (tag ?? "").Split(',')[0].Trim();
            int dot = head.IndexOf('.');
            return dot > 0 && int.TryParse(head[(dot + 1)..], out int offset) ? (head[..dot], offset) : (null, 0);
        }

        public void Dispose()
        {
            Behavior.Raised -= OnRaised;
            _port = null;
        }
    }
}

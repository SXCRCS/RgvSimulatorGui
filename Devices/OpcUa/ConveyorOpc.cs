using Opc.Ua;
using Opc.Ua.Server;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>把设备表变成 OPC 节点；命名空间固定落在 ns=3（RCS 里 OPC_NAMESPACE_INDEX 硬编码为 3）</summary>
    internal sealed class ConveyorNodeManager : CustomNodeManager2, IOpcFramePort
    {
        public const string PadNamespace = "urn:kean:sim:pad";            // 占位，保证输送线落到 3
        public const string NamespaceUri = "urn:kean:sim:conveyor";

        private readonly List<PlcConveyor> _devices;
        private readonly Dictionary<string, BaseDataVariableState> _readNodes = new();
        private readonly Dictionary<string, BaseDataVariableState> _writeNodes = new();
        private readonly Dictionary<string, List<PlcConveyor>> _devicesByWriteNode = new();
        private readonly IReadOnlyList<OpcFrameEndpoint> _extra;

        /// <param name="extra">同一台 PLC（同一个端口）上另挂的节点：扫描器、安全门等被动设备（阶段 6），只搬字节</param>
        public ConveyorNodeManager(IServerInternal server, ApplicationConfiguration configuration, List<PlcConveyor> devices, IReadOnlyList<OpcFrameEndpoint> extra = null)
            : base(server, configuration, NamespaceUri)
        {
            _devices = devices;
            _extra = extra ?? Array.Empty<OpcFrameEndpoint>();
            var table = server.NamespaceUris;
            var index = table.GetIndex(NamespaceUri);
            ConveyorNamespaceIndex = (ushort)(index >= 0 ? index : NamespaceIndexes[0]);
        }

        /// <summary>输送线命名空间的实际索引（目标 3）</summary>
        public ushort ConveyorNamespaceIndex { get; private set; }

        /// <summary>把命名空间表打出来（排查 ns 索引用）</summary>
        public string DescribeNamespaces()
        {
            var table = Server.NamespaceUris;
            var parts = new List<string>();
            for (int i = 0; i < table.Count; i++)
            {
                parts.Add($"{i}={table.GetString((uint)i)}");
            }
            return string.Join(" | ", parts);
        }

        public override void CreateAddressSpace(IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            lock (Lock)
            {
                if (!externalReferences.TryGetValue(ObjectIds.ObjectsFolder, out var references))
                {
                    externalReferences[ObjectIds.ObjectsFolder] = references = new List<IReference>();
                }

                var folder = new FolderState(null)
                {
                    SymbolicName = "Conveyors",
                    NodeId = new NodeId("Conveyors", ConveyorNamespaceIndex),
                    BrowseName = new QualifiedName("Conveyors", ConveyorNamespaceIndex),
                    DisplayName = new LocalizedText("Conveyors"),
                    TypeDefinitionId = ObjectTypeIds.FolderType,
                    ReferenceTypeId = ReferenceTypeIds.Organizes,
                    EventNotifier = EventNotifiers.None
                };
                folder.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
                references.Add(new NodeStateReference(ReferenceTypeIds.Organizes, false, folder.NodeId));
                AddPredefinedNode(SystemContext, folder);

                // 一个节点 id 只建一个节点：设备表里允许几台设备共用同一个读标签（例如三台安全门读同一个位置），
                // 也允许读写用同一个标签（扫描器就是这样），这两种情况都不能建成两个 NodeId 相同的节点。
                foreach (var device in _devices)
                {
                    // yzc 只有 10 字节报文的输送线按字段表追踪；扫描器、安全门等报文长度不同，阶段 2 以后按被动设备处理
                    if (device.Tracer == null && device.FrameLength == 10)
                    {
                        device.Tracer = Trace.DeviceTracer.Create(device.DeviceId, device.Table ?? Protocol.ProtocolCatalog.Current?.PlcConveyor, device.Project);
                    }
                }
                var readIds = _devices.Select(d => d.ReadNodeId).Where(id => id != null).Distinct().ToList();
                // yzc 没有下行标签的输送线（只上报、不接 WCS 指令）不建写节点
                var writeIds = _devices.Select(d => d.WriteNodeId).Where(id => id != null).Distinct().ToList();
                foreach (var nodeId in readIds.Concat(writeIds).Distinct())
                {
                    bool isRead = readIds.Contains(nodeId);
                    bool isWrite = writeIds.Contains(nodeId);
                    // 只作写节点的标签（例如安全门的 DB1.1001,b,1）没有对应的读设备，初值按它自己的字节数给零
                    byte[] initial;
                    if (isRead)
                    {
                        var owner = _devices.First(d => d.ReadNodeId == nodeId);
                        initial = owner.BuildFrame();
                        owner.Tracer?.Feedback(initial);
                    }
                    else
                    {
                        initial = new byte[PlcConveyor.BytesOf(_devices.First(d => d.WriteNodeId == nodeId).WriteTag)];
                    }
                    var node = CreateByteNode(nodeId, isRead && isWrite ? "PLC→WCS / WCS→PLC" : isRead ? "PLC→WCS" : "WCS→PLC", initial);
                    if (isWrite)
                    {
                        // 同一个写标签也可能挂在多台设备上，命令发给每一台
                        _devicesByWriteNode[nodeId] = _devices.Where(d => d.WriteNodeId == nodeId).ToList();
                        node.OnWriteValue = (ISystemContext context, NodeState state, NumericRange indexRange,
                            QualifiedName dataEncoding, ref object value, ref StatusCode statusCode, ref DateTime timestamp) =>
                        {
                            if (value is byte[] bytes)
                            {
                                ((BaseVariableState)state).Value = bytes;
                                state.ClearChangeMasks(context, false);
                                foreach (var target in _devicesByWriteNode[nodeId])
                                {
                                    target.Tracer?.Command(bytes);
                                    CommandReceived?.Invoke(target, bytes);
                                }
                            }
                            statusCode = StatusCodes.Good;
                            timestamp = DateTime.UtcNow;
                            return ServiceResult.Good;
                        };
                    }
                    folder.AddChild(node);
                    if (isRead)
                    {
                        _readNodes[nodeId] = node;   // PushReadValue 靠它找节点，漏登记则状态变化永远推不到 RCS
                    }
                    if (isWrite)
                    {
                        _writeNodes[nodeId] = node;  // 清 DB 区时要把写区也归零
                    }
                }

                // 另挂的节点（被动设备）：读节点 = PLC 数据块，写节点收到就交给它的设备；节点 id 已被输送线占了就跳过
                foreach (var endpoint in _extra)
                {
                    if (endpoint.ReadNodeId != null && !_readNodes.ContainsKey(endpoint.ReadNodeId) && !_writeNodes.ContainsKey(endpoint.ReadNodeId))
                    {
                        var node = CreateByteNode(endpoint.ReadNodeId, endpoint.ReadDescription ?? "PLC→WCS", endpoint.InitialRead ?? Array.Empty<byte>());
                        folder.AddChild(node);
                        _readNodes[endpoint.ReadNodeId] = node;
                    }
                    if (endpoint.WriteNodeId == null || _writeNodes.ContainsKey(endpoint.WriteNodeId))
                    {
                        continue;
                    }
                    // yzc 读写同一个标签（扫描器）：写处理挂在读节点上
                    if (!_readNodes.TryGetValue(endpoint.WriteNodeId, out var writeNode))
                    {
                        writeNode = CreateByteNode(endpoint.WriteNodeId, endpoint.WriteDescription ?? "WCS→PLC", new byte[endpoint.WriteLength]);
                        folder.AddChild(writeNode);
                    }
                    _writeNodes[endpoint.WriteNodeId] = writeNode;
                    var target = endpoint;
                    writeNode.OnWriteValue = (ISystemContext context, NodeState state, NumericRange indexRange,
                            QualifiedName dataEncoding, ref object value, ref StatusCode statusCode, ref DateTime timestamp) =>
                        {
                            if (value is byte[] bytes)
                            {
                                ((BaseVariableState)state).Value = bytes;
                                state.ClearChangeMasks(context, false);
                                target.Written?.Invoke((byte[])bytes.Clone());
                            }
                            statusCode = StatusCodes.Good;
                            timestamp = DateTime.UtcNow;
                            return ServiceResult.Good;
                        };
                }
            }
        }

        // ===== IOpcFramePort：另挂的节点（被动设备）按节点名读写 =====

        public bool PushRead(string readNodeId, byte[] frame)
        {
            lock (Lock)
            {
                if (readNodeId == null || !_readNodes.TryGetValue(readNodeId, out var node)
                    || node.Value is byte[] current && current.AsSpan().SequenceEqual(frame))
                {
                    return false;
                }
                node.Value = frame;
                node.Timestamp = DateTime.UtcNow;
                node.ClearChangeMasks(SystemContext, false);
                return true;
            }
        }

        public void PushWrite(string writeNodeId, byte[] frame)
        {
            lock (Lock)
            {
                if (writeNodeId == null || !_writeNodes.TryGetValue(writeNodeId, out var node))
                {
                    return;
                }
                node.Value = frame;
                node.Timestamp = DateTime.UtcNow;
                node.ClearChangeMasks(SystemContext, false);
            }
        }

        public int SubscriberCount(string readNodeId)
        {
            lock (Lock)
            {
                if (readNodeId == null || !_readNodes.TryGetValue(readNodeId, out var node) || !MonitoredNodes.TryGetValue(node.NodeId, out var monitored))
                {
                    return 0;
                }
                return monitored?.DataChangeMonitoredItems?.Count ?? 0;
            }
        }

        private BaseDataVariableState CreateByteNode(string identifier, string description, byte[] value)
        {
            var node = new BaseDataVariableState(null)
            {
                SymbolicName = identifier,
                NodeId = new NodeId(identifier, ConveyorNamespaceIndex),
                BrowseName = new QualifiedName(identifier, ConveyorNamespaceIndex),
                DisplayName = new LocalizedText(identifier),
                Description = new LocalizedText(description),
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                DataType = DataTypeIds.ByteString,
                ValueRank = ValueRanks.Scalar,
                Value = value,
                AccessLevel = AccessLevels.CurrentReadOrWrite,
                UserAccessLevel = AccessLevels.CurrentReadOrWrite,
                Historizing = false,
                StatusCode = StatusCodes.Good,
                Timestamp = DateTime.UtcNow
            };
            AddPredefinedNode(SystemContext, node);
            return node;
        }

        /// <summary>把最新反馈帧推给订阅方（值变了订阅回调才会触发）</summary>
        public void PushReadValue(PlcConveyor device)
        {
            lock (Lock)
            {
                if (device.ReadNodeId == null || !_readNodes.TryGetValue(device.ReadNodeId, out var node))
                {
                    return;
                }
                // 帧没变不推：真实 PLC 的数据块值不变时订阅不会收到通知，重复推送会让 RCS 对同一次完成重复处理、重复写应答
                var frame = device.BuildFrame();
                if (node.Value is byte[] current && current.AsSpan().SequenceEqual(frame))
                {
                    return;
                }
                node.Value = frame;
                node.Timestamp = DateTime.UtcNow;
                node.ClearChangeMasks(SystemContext, false);
                device.Tracer?.Feedback(frame);
            }
        }

        /// <summary>把写区（WCS→PLC）节点清成零：清 DB 区时用，模拟 PLC 侧那段数据被清掉</summary>
        public void ClearWriteArea(PlcConveyor device)
        {
            lock (Lock)
            {
                if (device.WriteNodeId == null || !_writeNodes.TryGetValue(device.WriteNodeId, out var node))
                {
                    return;
                }
                node.Value = new byte[PlcConveyor.BytesOf(device.WriteTag)];
                node.Timestamp = DateTime.UtcNow;
                node.ClearChangeMasks(SystemContext, false);
            }
        }

        /// <summary>把界面上手工写进写区的字节推到节点上（让订阅写区的人看到同一份数据）</summary>
        public void PushWriteValue(PlcConveyor device)
        {
            lock (Lock)
            {
                if (device.WriteNodeId == null || !_writeNodes.TryGetValue(device.WriteNodeId, out var node))
                {
                    return;
                }
                var bytes = device.LastWrittenBytes ?? Array.Empty<byte>();
                node.Value = bytes;
                node.Timestamp = DateTime.UtcNow;
                node.ClearChangeMasks(SystemContext, false);
            }
        }

        /// <summary>收到 WCS 命令（由服务器转给行为层）</summary>
        public event Action<PlcConveyor, byte[]> CommandReceived;
    }

    /// <summary>输送线一行的视图模型（只读回显；改标签要靠重新生成/导入重建）</summary>
    internal sealed class ConveyorVm : System.ComponentModel.INotifyPropertyChanged
    {
        private readonly PlcConveyor _device;
        private readonly Action<string> _log;
        private readonly Action<Action> _update;   // 在输送线锁里改并推帧（没在跑时直接改）
        private readonly Action<PlcConveyor, byte[]> _writeAsCommand;
        private string _shownReadArea;    // 上次显示过的两列字节，值没变就不通知（否则 250ms 一刷新会把正在输入的内容顶回去）
        private string _shownWriteArea;
        private string _shownNext;

        public ConveyorVm(PlcConveyor device, Action<string> log = null, Action<Action> update = null,
            Action<PlcConveyor, byte[]> writeAsCommand = null)
        {
            _device = device;
            _log = log;
            _update = update ?? (change => change());
            _writeAsCommand = writeAsCommand;
        }

        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;

        public PlcConveyor Device => _device;

        /// <summary>归属项目（界面“项目”列）；手工建的标“（手工）”</summary>
        public string Project { get; init; } = "";
        public int DeviceId => _device.DeviceId;
        public string Server => _device.Server;
        public string ReadTag => _device.ReadTag;
        public string WriteTag => _device.WriteTag;
        public byte State => _device.State;
        public ushort Instruction => _device.Instruction;
        public bool HasCargo
        {
            get => _device.HasCargo;
            set
            {
                if (_device.HasCargo == value)
                {
                    return;
                }
                _update(() => _device.HasCargo = value);
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(HasCargo)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CargoText)));
            }
        }
        public string CargoText => _device.HasCargo ? "有货" : "—";
        public int Destination => _device.Destination;
        public string DestinationText => _device.Destination > 0 ? _device.Destination.ToString() : "—";

        /// <summary>下一节设备号（货往哪一节走），可以直接在表里改</summary>
        public string NextText
        {
            get => _device.Next > 0 ? _device.Next.ToString() : "—";
            set
            {
                var text = (value ?? "").Trim();
                int next = 0;
                if (text.Length > 0 && text != "—" && text != "-")
                {
                    if (!int.TryParse(text, out next) || next < 0)
                    {
                        _log?.Invoke($"输送线{DeviceId}：下一节要填设备号（数字），这次没改");
                        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(NextText)));
                        return;
                    }
                    if (next == DeviceId)
                    {
                        _log?.Invoke($"输送线{DeviceId}：下一节不能是自己，这次没改");
                        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(NextText)));
                        return;
                    }
                }
                if (_device.Next == next)
                {
                    return;
                }
                _device.Next = next;
                _log?.Invoke($"输送线{DeviceId} 下一节 → {(next > 0 ? next.ToString() : "无")}");
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(NextText)));
            }
        }

        public byte Action => _device.Action;
        public string ActionText => _device.Action switch { 1 => "正转", 2 => "反转", _ => "—" };
        public int Writes => _device.Writes;
        public string LastWrite => _device.LastWrite;

        /// <summary>读区（PLC→WCS）当前那帧的原文；界面上直接改这段字节 = 直接设定反馈帧</summary>
        public string ReadAreaText
        {
            get => string.Join(",", _device.BuildFrame());
            set
            {
                if (!TryParseBytes(value, out var bytes))
                {
                    _log?.Invoke($"输送线{DeviceId}：读区要填逗号分隔的字节（0-255），这次没改");
                    PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ReadAreaText)));
                    return;
                }
                var frame = new byte[Math.Max(10, _device.FrameLength)];
                Array.Copy(bytes, frame, Math.Min(bytes.Length, frame.Length));
                _update(() => _device.SetFrame(frame));
                _log?.Invoke($"输送线{DeviceId} 读区（DB2）手工改成 [{string.Join(",", frame)}]：状态 {_device.State}、指令号 {_device.Instruction}、有货 {(_device.HasCargo ? 1 : 0)}、方向 {_device.Action}");
            }
        }

        /// <summary>写区（WCS→PLC）那一帧；界面上直接改 = 当作 WCS 写了这条命令进来</summary>
        public string WriteAreaText
        {
            get => _device.LastWrittenBytes is { Length: > 0 } bytes ? string.Join(",", bytes) : "-";
            set
            {
                if (!TryParseBytes(value, out var bytes) || bytes.Length == 0)
                {
                    _log?.Invoke($"输送线{DeviceId}：写区要填逗号分隔的字节（0-255），这次没改");
                    PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(WriteAreaText)));
                    return;
                }
                _writeAsCommand?.Invoke(_device, bytes);   // 走和 OPC 写入一样的那条路
            }
        }

        /// <summary>把界面上的 "0,0,0,1,1,0,0,0,0,0" 解析成字节；空串当作全 0</summary>
        private static bool TryParseBytes(string text, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (string.IsNullOrWhiteSpace(text))
            {
                return true;   // 空 = 全 0
            }
            var parts = text.Split(new[] { ',', ' ', ';', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var list = new List<byte>(parts.Length);
            foreach (var part in parts)
            {
                if (!byte.TryParse(part.Trim(), out var b))
                {
                    return false;
                }
                list.Add(b);
            }
            bytes = list.ToArray();
            return true;
        }

        /// <summary>状态文字（表格里给人看）</summary>
        public string StateText => _device.State switch
        {
            0 => _device.Note ?? (_device.Reserved ? "预约接货" : "空闲"),
            1 => _device.Note ?? (_device.WaitingDownstream ? "等下游" : "运行"),
            2 => "完成",
            >= 30 => $"故障{_device.State}",
            _ => _device.State.ToString()
        };

        /// <summary>状态分类（表格着色用）：idle / run / wait / done / fault</summary>
        public string StateKind => _device.State switch
        {
            1 => _device.WaitingDownstream ? "wait" : "run",
            0 when _device.Reserved || _device.InTransfer => "wait",
            2 => "done",
            >= 30 => "fault",
            _ => "idle"
        };

        public void Refresh()
        {
            // yzc 只通知变了的值：98 节每拍无条件通知 12 个属性，表格就要整表重新测量排版（切到这页时会明显卡）
            Notify(nameof(State), State);
            Notify(nameof(StateText), StateText);
            Notify(nameof(StateKind), StateKind);
            Notify(nameof(Instruction), Instruction);
            Notify(nameof(HasCargo), HasCargo);
            Notify(nameof(CargoText), CargoText);
            Notify(nameof(Destination), Destination);
            Notify(nameof(DestinationText), DestinationText);
            Notify(nameof(Action), Action);
            Notify(nameof(ActionText), ActionText);
            Notify(nameof(Writes), Writes);
            Notify(nameof(LastWrite), LastWrite);
            // 「下一节」也是可编辑的，同样只在值变化时才通知
            if (NextText != _shownNext)
            {
                _shownNext = NextText;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(NextText)));
            }
            // 字节列只在值真的变了才通知：这两列是可编辑的，定时刷新不能把用户正在敲的内容覆盖掉
            string read = ReadAreaText;
            if (read != _shownReadArea)
            {
                _shownReadArea = read;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ReadAreaText)));
            }
            string write = WriteAreaText;
            if (write != _shownWriteArea)
            {
                _shownWriteArea = write;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(WriteAreaText)));
            }
        }

        private readonly System.Collections.Generic.Dictionary<string, object> _shown = new();

        private void Notify(string name, object value)
        {
            if (_shown.TryGetValue(name, out var shown) && Equals(shown, value))
            {
                return;
            }
            _shown[name] = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
        }
    }

    /// <summary>输送线 OPC UA 服务器（无安全通道 + 匿名，方便本机联调）</summary>
    internal sealed class ConveyorOpcServer : StandardServer
    {
        private readonly List<PlcConveyor> _devices;
        private readonly IReadOnlyList<OpcFrameEndpoint> _extra;

        /// <summary>服务器应用 URI。绝不能等于 <see cref="ConveyorNodeManager.NamespaceUri"/>：
        /// 命名空间表 1 位是给应用 URI 的，同名会把输送线命名空间顶到 ns=1，RCS 按 3 取节点就是 BadNodeIdUnknown。</summary>
        public const string ApplicationUriValue = "urn:kean:sim:server";

        public ConveyorOpcServer(List<PlcConveyor> devices, IReadOnlyList<OpcFrameEndpoint> extra = null)
        {
            _devices = devices;
            _extra = extra;
        }

        public ConveyorNodeManager NodeManager { get; private set; }

        /// <summary>当前会话数：RCS 连上后会 ≥1，用来看对面到底有没有连过来（连接不等于订阅成功，但连都没连就没订阅）</summary>
        public int SessionCount
        {
            get
            {
                try
                {
                    return CurrentInstance?.SessionManager?.GetSessions()?.Count ?? 0;
                }
                catch
                {
                    return 0;
                }
            }
        }

        protected override MasterNodeManager CreateMasterNodeManager(IServerInternal server, ApplicationConfiguration configuration)
        {
            // 关键：RCS 侧 OPC_NAMESPACE_INDEX 硬编码为 3，节点必须正好落在 ns=3，对不上就是 BadNodeIdUnknown。
            // 表的结构是 0=OPC UA 基址、1=应用 URI、2=占位，所以这里自己把前 3 位铺平，再亲手把输送线命名空间注册进去，
            // 不指望节点管理器追加时能刚好排到第 3 位。
            var uris = server.NamespaceUris;
            if (uris.Count == 1)
            {
                uris.Append(configuration.ApplicationUri);
            }
            while (uris.Count < 3)
            {
                uris.Append($"{ConveyorNodeManager.PadNamespace}{uris.Count}");
            }
            if (uris.GetIndex(ConveyorNodeManager.NamespaceUri) < 0)
            {
                uris.Append(ConveyorNodeManager.NamespaceUri);
            }
            NodeManager = new ConveyorNodeManager(server, configuration, _devices, _extra);
            return new MasterNodeManager(server, configuration, null, NodeManager);
        }

        public static ApplicationConfiguration BuildConfiguration(int port, string pkiRoot)
        {
            var config = new ApplicationConfiguration
            {
                ApplicationName = "RGV 模拟器-输送线",
                ApplicationUri = ApplicationUriValue,     // 注意：不能和输送线命名空间同名，否则服务器启动时会先占掉那个索引
                ApplicationType = ApplicationType.Server,
                ServerConfiguration = new ServerConfiguration
                {
                    // 不带路径，和 appsettings 里其他 OPC 条目的写法一致（"S7 connection_x": "opc.tcp://127.0.0.1:xxxxx"）
                    BaseAddresses = { $"opc.tcp://127.0.0.1:{port}" },
                    SecurityPolicies = new ServerSecurityPolicyCollection
                    {
                        new ServerSecurityPolicy { SecurityMode = MessageSecurityMode.None, SecurityPolicyUri = SecurityPolicies.None }
                    },
                    UserTokenPolicies = new UserTokenPolicyCollection { new UserTokenPolicy(UserTokenType.Anonymous) },
                    DiagnosticsEnabled = false,
                    MaxSessionCount = 100,
                    MinSessionTimeout = 10000,
                    MaxSessionTimeout = 3600000,
                    // 订阅自动过期：RCS 建订阅时请求“永不过期”（KeepAliveCount、LifetimeCount 都是 uint.MaxValue），
                    // 被强行停止（VS 停止调试、关窗口、崩溃）时来不及删订阅，残留订阅会一直占着名额。
                    // 这里把订阅寿命上限压到 30 秒：客户端还在时，发布请求和保活会不断续命，不受影响；
                    // 客户端没了，30 秒内收不到发布请求，服务端自动删掉这些订阅。
                    MinSubscriptionLifetime = 10000,
                    MaxSubscriptionLifetime = 30000,
                    // 订阅总数上限（SDK 缺省 100）：RCS 每次启动要建约 29 个（一台设备一个），留足余量
                    MaxSubscriptionCount = 1000,
                    MaxBrowseContinuationPoints = 10,
                    MaxQueryContinuationPoints = 10,
                    MaxHistoryContinuationPoints = 100
                },
                SecurityConfiguration = new SecurityConfiguration
                {
                    ApplicationCertificate = new CertificateIdentifier
                    {
                        StoreType = CertificateStoreType.Directory,
                        StorePath = pkiRoot + "\\own",
                        SubjectName = "CN=RgvSimulatorGuiConveyor"
                    },
                    TrustedIssuerCertificates = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = pkiRoot + "\\issuers" },
                    TrustedPeerCertificates = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = pkiRoot + "\\trusted" },
                    RejectedCertificateStore = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = pkiRoot + "\\rejected" },
                    AutoAcceptUntrustedCertificates = true,
                    AddAppCertToTrustedStore = true,
                    RejectSHA1SignedCertificates = false
                },
                TransportConfigurations = new TransportConfigurationCollection(),
                TransportQuotas = new TransportQuotas { OperationTimeout = 15000, MaxStringLength = 1048576, MaxByteStringLength = 1048576 },
                TraceConfiguration = new TraceConfiguration()
            };
            return config;
        }
    }
}

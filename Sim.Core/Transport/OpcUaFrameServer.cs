using Opc.Ua;
using Opc.Ua.Configuration;
using Opc.Ua.Server;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Tools.RgvSimulatorGui.Transport
{
    /// <summary>OPC 服务器的身份：应用 URI、证书名、命名空间（每类设备一套，端口分开）</summary>
    internal sealed record OpcServerIdentity(string ApplicationName, string ApplicationUri, string CertificateName, string NamespaceUri, string Folder);

    /// <summary>
    /// 各类服务器的身份。应用 URI 绝不能等于命名空间 URI：命名空间表 1 位是给应用 URI 的，同名会把设备命名空间顶到 ns=1，
    /// RCS 按 3 取节点就是 BadNodeIdUnknown。
    /// </summary>
    internal static class OpcServerIdentities
    {
        /// <summary>带输送线的 PLC（同一个口上还可以有提升机、穿梭车、扫码器……）</summary>
        public static readonly OpcServerIdentity Conveyor = new("RGV 模拟器-输送线", "urn:kean:sim:server",
            "RgvSimulatorGuiConveyor", "urn:kean:sim:conveyor", "Conveyors");

        /// <summary>没有输送线的 OPC 口（世仓四向车、单独的提升机……）</summary>
        public static readonly OpcServerIdentity Vehicle = new("RGV 模拟器-四向车 OPC", "urn:kean:sim:hffl:server",
            "RgvSimulatorGuiHfflRgv", "urn:kean:sim:hffl:rgv", "HfflRgv");

        /// <summary>单工位穿梭车页单独起的自测服务器</summary>
        public static readonly OpcServerIdentity Shuttle = new("RGV 模拟器-单工位穿梭车 OPC", "urn:kean:sim:shuttle:server",
            "RgvSimulatorGuiSingleShuttle", "urn:kean:sim:shuttle:device", "SingleShuttle");
    }

    /// <summary>OPC 服务器上按节点名读写字节串（设备宿主只认这个，不关心是哪种服务器）</summary>
    internal interface IOpcFramePort
    {
        /// <summary>更新读节点；帧没变不推。返回是否真的推了</summary>
        bool PushRead(string readNodeId, byte[] frame);

        /// <summary>写节点上的值（界面手工下命令时用）</summary>
        void PushWrite(string writeNodeId, byte[] frame);

        /// <summary>读节点上挂着几个数据订阅</summary>
        int SubscriberCount(string readNodeId);
    }

    /// <summary>
    /// 一组字节串节点（命名空间固定落在 ns=3，RCS 里 OPC_NAMESPACE_INDEX 硬编码为 3）：只搬帧，不含设备语义。
    /// 每台设备一个读节点（PLC→WCS 反馈）、一个写节点（WCS→PLC 命令）。
    /// </summary>
    internal sealed class OpcFrameNodeManager : CustomNodeManager2, IOpcFramePort
    {
        public const string PadNamespace = "urn:kean:sim:pad";

        private readonly OpcServerIdentity _identity;
        private readonly IReadOnlyList<OpcFrameEndpoint> _endpoints;
        private readonly Dictionary<string, BaseDataVariableState> _readNodes = new();
        private readonly Dictionary<string, BaseDataVariableState> _writeNodes = new();

        public OpcFrameNodeManager(IServerInternal server, ApplicationConfiguration configuration, OpcServerIdentity identity, IReadOnlyList<OpcFrameEndpoint> endpoints)
            : base(server, configuration, identity.NamespaceUri)
        {
            _identity = identity;
            _endpoints = endpoints;
            var index = server.NamespaceUris.GetIndex(identity.NamespaceUri);
            DeviceNamespaceIndex = (ushort)(index >= 0 ? index : NamespaceIndexes[0]);
        }

        /// <summary>设备命名空间的实际索引（目标 3）</summary>
        public ushort DeviceNamespaceIndex { get; }

        public string DescribeNamespaces()
        {
            var table = Server.NamespaceUris;
            return string.Join(" | ", Enumerable.Range(0, (int)table.Count).Select(i => $"{i}={table.GetString((uint)i)}"));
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
                    SymbolicName = _identity.Folder,
                    NodeId = new NodeId(_identity.Folder, DeviceNamespaceIndex),
                    BrowseName = new QualifiedName(_identity.Folder, DeviceNamespaceIndex),
                    DisplayName = new LocalizedText(_identity.Folder),
                    TypeDefinitionId = ObjectTypeIds.FolderType,
                    ReferenceTypeId = ReferenceTypeIds.Organizes,
                    EventNotifier = EventNotifiers.None
                };
                folder.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
                references.Add(new NodeStateReference(ReferenceTypeIds.Organizes, false, folder.NodeId));
                AddPredefinedNode(SystemContext, folder);

                // 同一个节点 id 只建一个节点：几台设备可以共用一个读标签（三台安全门读同一块），读写也可以是同一个标签（扫码器）。
                // 先建全部读节点，再挂写节点，这样写标签落在别人的读标签上时也接得住
                foreach (var endpoint in _endpoints.Where(e => e.ReadNodeId != null && !_readNodes.ContainsKey(e.ReadNodeId)))
                {
                    var node = CreateByteNode(endpoint.ReadNodeId, endpoint.ReadDescription, endpoint.InitialRead ?? Array.Empty<byte>());
                    folder.AddChild(node);
                    _readNodes[endpoint.ReadNodeId] = node;
                }
                foreach (var shared in _endpoints.Where(e => e.WriteNodeId != null).GroupBy(e => e.WriteNodeId))
                {
                    if (!_readNodes.TryGetValue(shared.Key, out var node))
                    {
                        var first = shared.First();
                        node = CreateByteNode(shared.Key, first.WriteDescription, new byte[first.WriteLength]);
                        folder.AddChild(node);
                    }
                    node.OnWriteValue = WriteHandler(shared.ToArray());
                    _writeNodes[shared.Key] = node;
                }
            }
        }

        /// <summary>WCS 写了节点：更新节点值，交给挂在这个标签上的每一台设备</summary>
        private static NodeValueEventHandler WriteHandler(OpcFrameEndpoint[] targets) =>
            (ISystemContext context, NodeState state, NumericRange indexRange,
                QualifiedName dataEncoding, ref object value, ref StatusCode statusCode, ref DateTime timestamp) =>
            {
                if (value is byte[] bytes)
                {
                    ((BaseVariableState)state).Value = bytes;
                    state.ClearChangeMasks(context, false);
                    foreach (var target in targets)
                    {
                        target.Written?.Invoke((byte[])bytes.Clone());
                    }
                }
                statusCode = StatusCodes.Good;
                timestamp = DateTime.UtcNow;
                return ServiceResult.Good;
            };

        private BaseDataVariableState CreateByteNode(string identifier, string description, byte[] value)
        {
            var node = new BaseDataVariableState(null)
            {
                SymbolicName = identifier,
                NodeId = new NodeId(identifier, DeviceNamespaceIndex),
                BrowseName = new QualifiedName(identifier, DeviceNamespaceIndex),
                DisplayName = new LocalizedText(identifier),
                Description = new LocalizedText(description ?? identifier),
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

        /// <summary>更新读节点；帧没变不推（真实 PLC 值不变时订阅也收不到通知）。返回是否真的推了</summary>
        public bool PushRead(string readNodeId, byte[] frame)
        {
            lock (Lock)
            {
                if (readNodeId == null || !_readNodes.TryGetValue(readNodeId, out var node))
                {
                    return false;
                }
                if (node.Value is byte[] current && current.AsSpan().SequenceEqual(frame))
                {
                    return false;
                }
                node.Value = frame;
                node.Timestamp = DateTime.UtcNow;
                node.ClearChangeMasks(SystemContext, false);
                return true;
            }
        }

        /// <summary>写节点上的值（界面手工下命令时也写到这里，和 RCS 写进来的效果一致）</summary>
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

        /// <summary>读节点上挂着几个数据订阅（RCS 连上并订阅成功后 ≥1）</summary>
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
    }

    /// <summary>一台设备在 OPC 服务器上的一对节点</summary>
    internal sealed class OpcFrameEndpoint
    {
        public string ReadNodeId { get; init; }
        public string WriteNodeId { get; init; }
        public string ReadDescription { get; init; }
        public string WriteDescription { get; init; }
        public byte[] InitialRead { get; set; }
        public int WriteLength { get; init; }

        /// <summary>WCS 写了写节点（OPC 服务器线程）</summary>
        public Action<byte[]> Written { get; set; }
    }

    /// <summary>OPC UA 服务器（无安全通道 + 匿名，方便本机联调）：节点在启动前登记好</summary>
    internal sealed class OpcUaFrameServer : StandardServer
    {
        private readonly OpcServerIdentity _identity;
        private readonly List<OpcFrameEndpoint> _endpoints;

        private OpcUaFrameServer(OpcServerIdentity identity, List<OpcFrameEndpoint> endpoints)
        {
            _identity = identity;
            _endpoints = endpoints;
        }

        public OpcFrameNodeManager NodeManager { get; private set; }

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
            // yzc RCS 侧 OPC_NAMESPACE_INDEX 硬编码为 3：先把 0=基址、1=应用 URI、2=占位铺好，再把设备的命名空间放到第 3 位
            var uris = server.NamespaceUris;
            if (uris.Count == 1)
            {
                uris.Append(configuration.ApplicationUri);
            }
            while (uris.Count < 3)
            {
                uris.Append($"{OpcFrameNodeManager.PadNamespace}:{_identity.Folder}:{uris.Count}");
            }
            if (uris.GetIndex(_identity.NamespaceUri) < 0)
            {
                uris.Append(_identity.NamespaceUri);
            }
            NodeManager = new OpcFrameNodeManager(server, configuration, _identity, _endpoints);
            return new MasterNodeManager(server, configuration, null, NodeManager);
        }

        /// <summary>
        /// 起服务器：证书没有就建，证书里的应用 URI 不对就删掉自己那套重建；命名空间没落到 3 就重启一次再试。
        /// 失败返回 null（原因写进 log）
        /// </summary>
        public static async Task<OpcUaFrameServer> StartAsync(OpcServerIdentity identity, int port, IEnumerable<OpcFrameEndpoint> endpoints, Action<string> log, string pkiRoot)
        {
            var list = endpoints.ToList();
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var server = await TryStartAsync(identity, port, list, log, pkiRoot);
                if (server == null)
                {
                    return null;
                }
                if (server.NodeManager.DeviceNamespaceIndex == 3)
                {
                    return server;
                }
                log($"{identity.ApplicationName}：命名空间索引落在 ns={server.NodeManager.DeviceNamespaceIndex}（RCS 要 3），重启一次 OPC 服务器再试……");
                if (attempt == 1)
                {
                    return server;   // 第二次还不是 3：照样返回，调用方日志里提示
                }
                try { server.Stop(); } catch { }
            }
            return null;
        }

        private static async Task<OpcUaFrameServer> TryStartAsync(OpcServerIdentity identity, int port, List<OpcFrameEndpoint> endpoints, Action<string> log, string pkiRoot)
        {
            var config = BuildConfiguration(identity, port, pkiRoot);
            try
            {
                var app = new ApplicationInstance
                {
                    ApplicationName = config.ApplicationName,
                    ApplicationType = ApplicationType.Server,
                    ApplicationConfiguration = config
                };
                if (!await app.CheckApplicationInstanceCertificate(false, 2048))
                {
                    log($"{identity.ApplicationName}：OPC 应用证书创建失败，未启动");
                    return null;
                }
                if (config.ApplicationUri != identity.ApplicationUri)
                {
                    log($"{identity.ApplicationName}：证书里的应用 URI 是 {config.ApplicationUri}，与配置的 {identity.ApplicationUri} 不一致，删掉旧证书重新生成");
                    config.ApplicationUri = identity.ApplicationUri;
                    DeleteCertificateFiles(pkiRoot, identity.CertificateName);
                    await app.CheckApplicationInstanceCertificate(false, 2048);
                    config.ApplicationUri = identity.ApplicationUri;
                }
                config.CertificateValidator.CertificateValidation += (_, args) => args.Accept = true;
                var server = new OpcUaFrameServer(identity, endpoints);
                server.Start(config);
                return server;
            }
            catch (Exception ex)
            {
                string hint = ex.InnerException?.Message ?? "";
                if (ex.InnerException?.InnerException != null)
                {
                    hint += " → " + ex.InnerException.InnerException.Message;
                }
                log($"{identity.ApplicationName} 服务器启动失败：{ex.Message}（端口 {port} 被占用？各类设备的 OPC 端口不能相同）" + (hint.Length > 0 ? $"，原因：{hint}" : ""));
                return null;
            }
        }

        /// <summary>只删自己那套自签名证书（pki\own 下 {证书名}* 的文件），别的服务器的证书不动</summary>
        private static void DeleteCertificateFiles(string pkiRoot, string certificateName)
        {
            foreach (var dir in new[] { Path.Combine(pkiRoot, "own", "certs"), Path.Combine(pkiRoot, "own", "private") })
            {
                if (!Directory.Exists(dir))
                {
                    continue;
                }
                foreach (var file in Directory.GetFiles(dir, certificateName + "*"))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }

        private static ApplicationConfiguration BuildConfiguration(OpcServerIdentity identity, int port, string pkiRoot) => new()
        {
            ApplicationName = identity.ApplicationName,
            ApplicationUri = identity.ApplicationUri,
            ApplicationType = ApplicationType.Server,
            ServerConfiguration = new ServerConfiguration
            {
                BaseAddresses = { $"opc.tcp://127.0.0.1:{port}" },
                SecurityPolicies = new ServerSecurityPolicyCollection
                {
                    new ServerSecurityPolicy { SecurityMode = MessageSecurityMode.None, SecurityPolicyUri = SecurityPolicies.None }
                },
                UserTokenPolicies = new UserTokenPolicyCollection { new UserTokenPolicy(UserTokenType.Anonymous) },
                DiagnosticsEnabled = false,
                MaxSessionCount = 100,              // RCS 每台车一个连接（一个会话）
                MinSessionTimeout = 10000,
                MaxSessionTimeout = 3600000,
                MinSubscriptionLifetime = 10000,    // RCS 被强停时残留的订阅 30 秒内自动清掉
                MaxSubscriptionLifetime = 30000,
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
                    StorePath = Path.Combine(pkiRoot, "own"),
                    SubjectName = "CN=" + identity.CertificateName
                },
                TrustedIssuerCertificates = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(pkiRoot, "issuers") },
                TrustedPeerCertificates = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(pkiRoot, "trusted") },
                RejectedCertificateStore = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(pkiRoot, "rejected") },
                AutoAcceptUntrustedCertificates = true,
                AddAppCertToTrustedStore = true,
                RejectSHA1SignedCertificates = false
            },
            TransportConfigurations = new TransportConfigurationCollection(),
            TransportQuotas = new TransportQuotas { OperationTimeout = 15000, MaxStringLength = 1048576, MaxByteStringLength = 1048576 },
            TraceConfiguration = new TraceConfiguration()
        };
    }
}

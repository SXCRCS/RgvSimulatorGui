using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Transport;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>
    /// 一台在跑的 PLC：一个 OPC 服务器（一个端口）+ 挂在上面的全部设备宿主，设备种类不限。
    /// 只认 <see cref="IOpcHost"/>，新增一种 OPC 设备不用改这里。
    /// </summary>
    internal sealed class OpcStation : IDisposable
    {
        /// <summary>RCS 里 OPC_NAMESPACE_INDEX 写死的值</summary>
        private const int RcsNamespace = 3;

        private readonly OpcUaFrameServer _server;
        private readonly Action<string> _log;
        private int _sessions;

        private OpcStation(OpcServerIdentity identity, OpcUaFrameServer server, SimProject project, bool manual, int port,
            IReadOnlyList<IOpcHost> hosts, Action<string> log)
        {
            Identity = identity;
            Project = project;
            Manual = manual;
            Port = port;
            Hosts = hosts;
            _server = server;
            _log = log;
        }

        public OpcServerIdentity Identity { get; }

        /// <summary>归属项目（交互层）；null = 没有项目配置</summary>
        public SimProject Project { get; }

        public bool Manual { get; }

        public string Label => DeviceFleet.Label(Project, Manual);

        public int Port { get; }

        public string Endpoint => $"opc.tcp://127.0.0.1:{Port}";

        public IReadOnlyList<IOpcHost> Hosts { get; }

        /// <summary>设备命名空间的实际索引（RCS 要 3）</summary>
        public int Namespace => _server.NodeManager.DeviceNamespaceIndex;

        /// <summary>当前会话数：RCS 连上后 ≥1（连上不等于订阅成功，但连都没连就一定没订阅）</summary>
        public int SessionCount => _server.SessionCount;

        /// <summary>界面上的一行说明</summary>
        public string Description => $"{Label} {Endpoint} · ns={Namespace} · 会话 {SessionCount}";

        /// <summary>起服务器、登记进交互层、挂上设备。失败时把这些宿主释放掉，返回 null（原因写日志）</summary>
        public static async Task<OpcStation> StartAsync(OpcServerIdentity identity, SimProject project, bool manual, int port,
            IReadOnlyList<IOpcHost> hosts, Action<string> log, string pkiRoot)
        {
            var server = await OpcUaFrameServer.StartAsync(identity, port, hosts.SelectMany(h => h.Endpoints), log, pkiRoot);
            if (server == null)
            {
                foreach (var host in hosts)
                {
                    host.Dispose();
                }
                return null;
            }
            var station = new OpcStation(identity, server, project, manual, port, hosts, log);
            foreach (var device in hosts.OfType<IDeviceHandle>())
            {
                project?.World?.Register(device);
            }
            foreach (var host in hosts)
            {
                host.Attach(server.NodeManager);
            }
            station.LogStarted();
            return station;
        }

        private void LogStarted()
        {
            _log($"{Identity.ApplicationName} 已启动（{Label}）：{Endpoint}，命名空间索引 ns={Namespace}");
            foreach (var host in Hosts)
            {
                _log($"  {host.Summary}");
            }
            _log($"RCS 的 appsettings.json 要有 Connections:OpcUa：{string.Join("、", Hosts.SelectMany(h => h.Servers).Distinct())} = {Endpoint}");
            if (Namespace != RcsNamespace)
            {
                _log($"注意：命名空间索引不是 {RcsNamespace}，RCS 取节点会报 BadNodeIdUnknown。停止再启动一次通常能落到 {RcsNamespace}。命名空间表：{_server.NodeManager.DescribeNamespaces()}");
            }
        }

        /// <summary>会话数变了就在日志里说一声：对面连上 / 断开能一眼看到（界面定时调）</summary>
        public void ReportSessions()
        {
            int now = SessionCount, before = _sessions;
            if (now == before)
            {
                return;
            }
            _sessions = now;
            _log(now == 0 ? $"OPC {Endpoint}：会话已全部断开（原有 {before} 个）"
                : now > before ? $"OPC {Endpoint}：有客户端连上（会话 {now}）"
                : $"OPC {Endpoint}：有客户端断开，还剩 {now} 个会话");
        }

        public void Dispose()
        {
            foreach (var host in Hosts)
            {
                if (host is IDeviceHandle device)
                {
                    Project?.World?.Unregister(device.Device);
                }
                host.Dispose();
            }
            _server.Stop();
        }
    }
}

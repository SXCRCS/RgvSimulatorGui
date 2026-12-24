using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Transport;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>一台在跑的设备（或一组输送线）；Station = null 表示不在 OPC 服务器上（Modbus、TCP）</summary>
    internal sealed record Running<THost>(THost Host, string Label, bool Manual, OpcStation Station);

    /// <summary>
    /// 本机在跑的全部设备：启动、停止、登记进交互层都从这里走，界面和命令行共用。
    /// 界面不自己存设备清单，收到 <see cref="Changed"/> 后按 <see cref="Of{THost}"/> 取自己关心的那一类。
    /// 只在一个线程上调用（界面线程 / 命令行主线程）。
    /// </summary>
    internal sealed class DeviceFleet : IDisposable
    {
        private sealed record Standalone(IDeviceHandle Host, SimProject Project, bool Manual);

        private readonly Action<string> _log;
        private readonly Func<int, string> _pkiRoot;
        private readonly List<Standalone> _standalone = new();
        private readonly List<OpcStation> _stations = new();

        /// <param name="pkiRoot">OPC 端口 → 证书目录</param>
        public DeviceFleet(SimClock clock, Action<string> log, Func<int, string> pkiRoot)
        {
            Clock = clock;
            _log = log;
            _pkiRoot = pkiRoot;
        }

        /// <summary>设备增减了</summary>
        public event Action Changed;

        public SimClock Clock { get; }

        public IReadOnlyList<OpcStation> Stations => _stations;

        public bool Any => _stations.Count > 0 || _standalone.Count > 0;

        /// <summary>在跑的某一类宿主，不管挂在 OPC 服务器上还是单独的</summary>
        public IEnumerable<Running<THost>> Of<THost>() where THost : class =>
            _standalone.Where(d => d.Host is THost).Select(d => new Running<THost>(d.Host as THost, Label(d.Project, d.Manual), d.Manual, null))
                .Concat(_stations.SelectMany(s => s.Hosts.OfType<THost>().Select(h => new Running<THost>(h, s.Label, s.Manual, s))));

        /// <summary>归属说明：项目名；手工建的标“手工”</summary>
        public static string Label(SimProject project, bool manual) =>
            manual ? (project == null ? "手工" : $"{project.Name}（手工）") : project?.Name ?? "—";

        /// <summary>开始监听一台 Modbus 设备；端口绑不上返回 false（原因写日志，宿主已释放）</summary>
        public bool Start<TBehavior>(ModbusDeviceHost<TBehavior> host, SimProject project, bool manual) where TBehavior : IDeviceBehavior
        {
            try
            {
                host.Start();
            }
            catch (Exception ex)
            {
                _log($"设备{host.Device}（{typeof(TBehavior).Name}）绑定端口 {host.Slave.Port} 失败：{ex.Message}（端口被占用？）");
                host.Dispose();
                return false;
            }
            _log($"设备{host.Device}（{typeof(TBehavior).Name}）已启动（{Label(project, manual)}）：端口 {host.Slave.Port} 站号 {host.Slave.UnitId}");
            Add(host, project, manual);
            return true;
        }

        /// <summary>开始连 RCS（车是客户端）</summary>
        public void Start<TBehavior>(TcpDeviceHost<TBehavior> host, SimProject project, bool manual) where TBehavior : IDeviceBehavior
        {
            host.Start();
            Add(host, project, manual);
        }

        /// <summary>起一台 OPC 服务器；失败返回 null（原因写日志，宿主已释放）</summary>
        public async Task<OpcStation> StartAsync(OpcServerIdentity identity, SimProject project, bool manual, int port, IReadOnlyList<IOpcHost> hosts)
        {
            var station = await OpcStation.StartAsync(identity, project, manual, port, hosts, _log, _pkiRoot(port));
            if (station != null)
            {
                _stations.Add(station);
            }
            Changed?.Invoke();
            return station;
        }

        private void Add(IDeviceHandle host, SimProject project, bool manual)
        {
            project?.World?.Register(host);
            _standalone.Add(new Standalone(host, project, manual));
            Changed?.Invoke();
        }

        /// <summary>停掉这几台单独的设备（Modbus、TCP）</summary>
        public void Stop(IEnumerable<IDeviceHandle> hosts)
        {
            var stopping = hosts.ToHashSet();
            foreach (var device in _standalone.Where(d => stopping.Contains(d.Host)))
            {
                Release(device);
            }
            _standalone.RemoveAll(d => stopping.Contains(d.Host));
            Changed?.Invoke();
        }

        /// <summary>停掉某一类 OPC 服务器和上面的全部设备；返回停了几台</summary>
        public int Stop(OpcServerIdentity identity)
        {
            var stopping = _stations.Where(s => s.Identity == identity).ToList();
            foreach (var station in stopping)
            {
                Stop(station);
            }
            Changed?.Invoke();
            return stopping.Count;
        }

        public void StopAll()
        {
            foreach (var station in _stations.ToList())
            {
                Stop(station);
            }
            foreach (var device in _standalone)
            {
                Release(device);
            }
            _standalone.Clear();
            Changed?.Invoke();
        }

        private void Stop(OpcStation station)
        {
            _stations.Remove(station);
            try
            {
                station.Dispose();
            }
            catch (Exception ex)
            {
                _log($"OPC {station.Endpoint} 停止时出错：{ex.Message}");   // 一台停不干净，不影响停其余的
            }
        }

        private static void Release(Standalone device)
        {
            device.Project?.World?.Unregister(device.Host.Device);   // 进行中的交接作废
            (device.Host as IDisposable)?.Dispose();
        }

        public void Dispose() => StopAll();
    }
}

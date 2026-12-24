using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.Transport;
using Kean.Tools.RgvSimulatorGui.World.Factories;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;

namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>
    /// 按 project.json 的设备清单 + behaviors 建设备、开监听，界面和命令行共用：
    /// Modbus 设备各一个从站；OPC 设备按端口分组，一个端口一台服务器（同一台 PLC）；TCP 设备去连 RCS。
    /// 新增一种设备：写一个 Factories 下的工厂，再在本类的 <see cref="ModbusFactories"/> / <see cref="OpcFactories"/> 里登记一行。
    /// </summary>
    internal sealed class ProjectBuilder
    {
        private delegate IDisposable ModbusFactory(Build build, ProjectDevice device, ModbusAddress address);

        private delegate IEnumerable<IOpcHost> OpcFactory(Build build, IReadOnlyList<ProjectDevice> devices);

        private readonly DeviceFleet _fleet;
        private readonly IPAddress _modbusIp;
        private readonly Action<string> _log;
        private readonly HashSet<int> _usedPorts = new();

        /// <summary>按这个顺序分配端口和建设备</summary>
        private readonly (string Behavior, ModbusFactory Create)[] ModbusFactories;

        private readonly (string Behavior, OpcFactory Create)[] OpcFactories;

        /// <param name="modbusIp">Modbus 从站绑定的本机地址</param>
        public ProjectBuilder(DeviceFleet fleet, IPAddress modbusIp, Action<string> log)
        {
            _fleet = fleet;
            _modbusIp = modbusIp;
            _log = log;
            ModbusFactories = new (string, ModbusFactory)[]
            {
                ("ZhishiRgv", (b, d, address) => ZhishiRgvFactory.Create(b.Context, d, address, b.NextCell(d))),
                ("ZhishiHoist", (b, d, address) => ZhishiHoistFactory.Create(b.Context, d, address)),
                (ProtocolCatalog.HandshakeName, (b, d, address) => HandshakeFactory.CreateModbus(b.Context, d, address))
            };
            OpcFactories = new (string, OpcFactory)[]
            {
                ("PlcConveyor", (b, devices) => new[]
                {
                    PlcConveyorFactory.CreateLine(b.Context, b.Each(devices, d => PlcConveyorFactory.SpecOf(b.Context, d)),
                        PlcConveyorFactory.RunMsOf(b.Context.Project.ParamsOf("PlcConveyor")))
                }),
                ("ShicangRgv", (b, devices) => b.Each(devices, d => ShicangRgvFactory.Create(b.Context, d, b.NextCell(d)))),
                ("PlcRgv", (b, devices) => b.Each(devices, d => PlcRgvFactory.Create(b.Context, d))),
                ("PlcElevator", (b, devices) => b.Each(devices, d => PlcElevatorFactory.Create(b.Context, d))),
                ("SingleShuttle", (b, devices) => b.Each(devices, d => SingleShuttleFactory.Create(b.Context, d))),
                (ProtocolCatalog.HandshakeName, (b, devices) => b.Each(devices, d => HandshakeFactory.CreateOpc(b.Context, d))),
                ("Passive", (b, devices) => PassiveFactory.Create(b.Context, devices))
            };
        }

        /// <summary>GALAXIS 穿梭板共用的货格库存；缺省不模拟货格</summary>
        public Func<SimProject, GalaxisShelfStock> ShelfStockOf { get; init; } = _ => null;

        /// <summary>没建成的设备和原因（也写进了日志）</summary>
        public List<string> Failures { get; } = new();

        public async Task BuildAsync(IReadOnlyList<SimProject> projects)
        {
            // 现场多个 Modbus 设备常在不同 IP 上共用 502，本机不能重复占用同一个端口，所以按设备顺延；
            // OPC 端口先整体预留，避免顺延时撞上
            _usedPorts.UnionWith(projects.SelectMany(p => p.Devices.Where(ProjectSet.IsOpc)).Select(d => ProjectSet.PortOf(d.Endpoint)).Where(port => port > 0));
            foreach (var project in projects)
            {
                await BuildAsync(project);
            }
        }

        private async Task BuildAsync(SimProject project)
        {
            var build = new Build(this, project);
            var devices = project.Devices.Where(d => d.Behavior != null).ToList();
            int failed = Failures.Count;
            BuildModbus(build, devices.Where(d => !ProjectSet.IsOpc(d)).ToList());
            if (project.Docks.Count > 0 && devices.Any(d => d.Behavior == "ZhishiHoist"))
            {
                _log($"[{project.Name}] 提升机对接口：{project.DescribeDocks()}");
            }
            foreach (var port in devices.Where(ProjectSet.IsOpc).GroupBy(d => ProjectSet.PortOf(d.Endpoint)).OrderBy(g => g.Key))
            {
                await BuildStationAsync(build, port.Key, port.ToList());
            }
            BuildGalaxis(build, devices.Where(d => d.Behavior == "GalaxisShuttle"));
            foreach (var device in devices.Where(d => !ProjectSet.IsOpc(d) && d.Behavior != "GalaxisShuttle" && ModbusFactories.All(f => f.Behavior != d.Behavior)))
            {
                build.Fail(device, $"server「{device.Server}」在 RCS 的 appsettings 里没有 OPC 地址");
            }
            failed = Failures.Count - failed;
            _log($"[{project.Name}] 设备已按配置建好：要模拟的 {devices.Count} 台" + (failed > 0 ? $"，其中 {failed} 处没建成（原因见上）" : ""));
        }

        // ===== Modbus =====

        private void BuildModbus(Build build, IReadOnlyList<ProjectDevice> devices)
        {
            var mappings = new List<string>();
            foreach (var (behavior, create) in ModbusFactories)
            {
                foreach (var device in devices.Where(d => d.Behavior == behavior))
                {
                    if (!TryReservePort(build, device, out int port))
                    {
                        continue;
                    }
                    var address = new ModbusAddress(_modbusIp, port, (byte)device.Params.Int("unitId", 1, 1, 247));
                    if (build.Try(device, () => create(build, device, address)) is { } host)
                    {
                        if (Start(host, build.Context.Project))
                        {
                            mappings.Add($"{device.Server}={(_modbusIp.Equals(IPAddress.Any) ? IPAddress.Loopback : _modbusIp)}:{port}");
                        }
                        else
                        {
                            build.Fail(device, $"端口 {port} 绑定失败");
                        }
                    }
                }
            }
            if (mappings.Count > 0)
            {
                _log($"[{build.Context.Project.Name}] RCS 的 Connections:Modbus 改连模拟器：{string.Join("、", mappings)}");
            }
        }

        private bool Start(IDisposable host, SimProject project) => host switch
        {
            ModbusDeviceHost<ZhishiRgv> car => _fleet.Start(car, project, manual: false),
            ModbusDeviceHost<ZhishiHoist> hoist => _fleet.Start(hoist, project, manual: false),
            ModbusDeviceHost<Handshake> handshake => _fleet.Start(handshake, project, manual: false),
            _ => throw new ArgumentException($"不是 Modbus 宿主：{host.GetType().Name}")
        };

        /// <summary>设备的监听端口（appsettings 的 Connections 段）：现场 IP 不参与本机绑定，端口冲突时从原端口往后顺延</summary>
        private bool TryReservePort(Build build, ProjectDevice device, out int port)
        {
            int configured = ProjectSet.PortOf(device.Endpoint);
            if (configured <= 0)
            {
                port = 0;
                build.Fail(device, $"server「{device.Server}」在 RCS 的 appsettings 里没有监听地址");
                return false;
            }
            for (port = configured; port <= IPEndPoint.MaxPort; port++)
            {
                if (_usedPorts.Add(port))
                {
                    _log($"[{build.Context.Project.Name}] {device.Server}：现场 {device.Endpoint} → 本机 {_modbusIp}:{port}"
                        + (port != configured ? $"（{configured} 已被其他模拟设备占用，顺延）" : ""));
                    return true;
                }
            }
            build.Fail(device, $"从端口 {configured} 起找不到空闲的本机端口");
            return false;
        }

        // ===== OPC =====

        private async Task BuildStationAsync(Build build, int port, IReadOnlyList<ProjectDevice> devices)
        {
            var hosts = new List<IOpcHost>();
            foreach (var (behavior, create) in OpcFactories)
            {
                var mine = devices.Where(d => d.Behavior == behavior).ToList();
                if (mine.Count > 0)
                {
                    hosts.AddRange(create(build, mine));
                }
            }
            foreach (var device in devices.Where(d => OpcFactories.All(f => f.Behavior != d.Behavior)))
            {
                build.Fail(device, "这种设备不支持 OPC");
            }
            if (hosts.Count == 0)
            {
                return;
            }
            var identity = hosts.OfType<ConveyorLine>().Any() ? OpcServerIdentities.Conveyor : OpcServerIdentities.Vehicle;
            if (await _fleet.StartAsync(identity, build.Context.Project, manual: false, port, hosts) == null)
            {
                Failures.Add($"[{build.Context.Project.Name}] OPC 端口 {port} 的服务器没起来，上面 {devices.Count} 台设备都没建");
            }
        }

        // ===== TCP（GALAXIS 穿梭板）=====

        private void BuildGalaxis(Build build, IEnumerable<ProjectDevice> devices)
        {
            var project = build.Context.Project;
            var options = GalaxisOptions.From(project.ParamsOf("GalaxisShuttle"));
            var wires = new HashSet<int>();
            foreach (var device in devices)
            {
                // RCS 车号可以大于 255；报文里的设备号只有 1 字节，用设备参数 tcpNo 指定，和 RCS 侧的映射保持一致
                int wire = device.Params.Int("tcpNo", device.Id);
                if (!ProjectSet.TryParseTcp(device.Endpoint, out var rcs))
                {
                    build.Fail(device, $"TCP 地址「{device.Endpoint}」取不到主机和端口");
                }
                else if (wire is < 1 or > 255)
                {
                    build.Fail(device, $"tcpNo={wire} 超出 1–255（报文设备号只有 1 字节）");
                }
                else if (!wires.Add(wire))
                {
                    build.Fail(device, $"tcpNo={wire} 和前面的车重复");
                }
                else if (build.Try(device, () =>
                         {
                             var cell = build.NextCell(device);
                             return GalaxisShuttleFactory.Create(build.Context, device.Id, wire, rcs, options, $"{cell.Tier}-{cell.Row}-{cell.Bay}",
                                 ShelfStockOf(project), device.Table(ProtocolCatalog.Current.GalaxisShuttle));
                         }) is { } host)
                {
                    _fleet.Start(host, project, manual: false);
                }
            }
        }

        /// <summary>建一个项目期间的状态：公共依赖、车的初始货位分配</summary>
        private sealed class Build
        {
            private readonly ProjectBuilder _owner;
            private readonly HashSet<Cell> _usedCells = new();
            private readonly Dictionary<string, int> _cursors = new();   // 每种车从自己上一台的后面往后找

            public Build(ProjectBuilder owner, SimProject project)
            {
                _owner = owner;
                Context = DeviceContext.For(project, owner._fleet.Clock, owner._log);
            }

            public DeviceContext Context { get; }

            public void Fail(ProjectDevice device, string reason)
            {
                string message = $"[{Context.Project.Name}] 设备 {device.Id}（{device.Behavior}）不建：{reason}";
                _owner.Failures.Add(message);
                _owner._log(message);
            }

            /// <summary>建一台；配置有问题只跳过这一台，不影响别的</summary>
            public THost Try<THost>(ProjectDevice device, Func<THost> create) where THost : class
            {
                try
                {
                    return create();
                }
                catch (Exception ex)
                {
                    Fail(device, ex.Message);
                    return null;
                }
            }

            public IEnumerable<T> Each<T>(IEnumerable<ProjectDevice> devices, Func<ProjectDevice, T> create) where T : class =>
                devices.Select(d => Try(d, () => create(d))).Where(x => x != null).ToList();

            /// <summary>
            /// 车的初始位置：project.json 的 start 里有就用它；没有就从上一台往后找图上的空货位（不占提升机车位、输送线口）
            /// </summary>
            public Cell NextCell(ProjectDevice device)
            {
                var map = Context.Map ?? throw new InvalidOperationException("没有货位地图");
                Cell cell;
                if (Context.Project.Start.TryGetValue(device.Id, out int code) && map.TryGetCell(code, 0, out var given))
                {
                    cell = given;
                }
                else
                {
                    int from = _cursors.GetValueOrDefault(device.Behavior);
                    cell = map.Cells.Skip(from).Concat(map.Cells.Take(from)).FirstOrDefault(c => c.Device == null && !_usedCells.Contains(c))
                           ?? throw new InvalidOperationException("找不到空的初始货位");
                }
                if (!_usedCells.Add(cell))
                {
                    throw new InvalidOperationException($"初始货位 {cell.Name} 已被占用");
                }
                _cursors[device.Behavior] = map.Cells.TakeWhile(c => !ReferenceEquals(c, cell)).Count() + 1;
                return cell;
            }
        }
    }
}

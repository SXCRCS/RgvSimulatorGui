# RgvSimulatorGui

An industrial warehouse automation & PLC device simulator built with **.NET 8 + WPF**, designed to simulate fleets of four-way shuttles (RGVs), hoists/elevators, conveyors, scanners, and safety doors against upper-level **RCS / WCS** scheduling systems at scale — without requiring physical hardware or PLCs.

工业立体库设备与 PLC 模拟上位机（**.NET 8 + WPF**），内置多协议仿真核心，用于在没有真实 PLC / 现场设备的情况下与上位机调度系统（RCS / WCS）进行大规模联调、压测与故障演练。

---

## Key Features / 核心功能

- **Multi-Protocol Industrial Transport / 多协议工业通讯**
  - **OPC UA Server** (`OpcUaFrameServer`): Embedded OPC UA server with configurable namespace & node templates (`ns=3;s=...`) for PLC byte-frame exchange.
  - **Modbus TCP Slave** (`ModbusTcpSlave`): Configurable bind address (`0.0.0.0` / `127.0.0.1`) for shuttle and hoist register simulation.
  - **Custom TCP Framing** (`TcpFrames`, `TcpDeviceHost`): Binary protocol framing with header/length/CRC16-MODBUS/tail validation, sticky/split packet handling (`FrameSplitter`), heartbeat keepalive, and automatic reconnect (e.g. GALAXIS four-way shuttle).

- **Declarative Protocol Tables & Behavior Engine / 声明式字段表与行为引擎**
  - JSON-driven protocol tables (`config/protocols/*.json`) separating feedback and command frame definitions (offsets, types, descriptions) with validation against device behaviors.
  - Pluggable device behaviors (`Sim.Core/Behaviors/`): Four-way RGV (`ZhishiRgv`, `ShicangRgv`, `GalaxisShuttle`), Hoist/Elevator (`ZhishiHoist`, generic `Handshake`), PLC Conveyor (`PlcConveyor`), and passive devices (`Passive` for scanners/safety doors).
  - **Rule & Interaction Engine** (`Sim.Core/Interactions/`): Expression-based cross-device interaction rules (`RuleEngine`, `SimWorld`, `ConveyorRoutes`) modeling dock handoffs, cargo transfers, and multi-tier warehouse topologies (`cells.csv` + `devices.json`).

- **Large-Scale Debugging, Visualization & Fault Injection / 大规模联调、可视化与故障注入**
  - **WPF-UI Fluent Dashboard**: Dark navigation sidebar with live device status indicators, real-time throughput metrics, 1-second moving average rate charts, and per-floor minimap visualization.
  - **Fault & Communication Injection**: Simulate disconnects, offline states, corrupted CRC, fragmented TCP packets, and manual task overrides.
  - **Message Trace & Protocol Inspector**: Live feedback/command byte-frame tracing, searchable protocol field tables, and one-click RCS configuration export.
  - **Project Profiles & Offline Snapshots**: Load warehouse maps and device lists directly from RCS databases (read-only) or run fully offline from local snapshots (`config/<project>/`).

---

## Architecture / 目录结构

```text
├── Sim.Core/                 # Core simulation engine (protocol-agnostic .NET library)
│   ├── Behaviors/            # Device state machines (RGV, Shuttle, Hoist, Conveyor, Handshake)
│   ├── Interactions/         # Rule engine, expression evaluator, warehouse SimWorld
│   ├── Protocol/             # Declarative binary frame specs & protocol catalog
│   ├── Transport/            # Embedded OPC UA server, Modbus TCP slave, Custom TCP framing
│   ├── Trace/                # Device & message frame tracing
│   └── World/                # Cell maps, project loader, device hosts, conveyor routing
│       ├── Factories/        # One factory per device kind (shared by the GUI and the CLI)
│       ├── ProjectBuilder.cs # Builds every device of a project; register new factories here
│       └── DeviceFleet.cs    # Running devices: start, stop, query
├── Sim.Cli/                  # Headless entry point
├── Pages/                    # One UserControl per page (each device kind, field table, rules, settings)
├── ViewModels/               # Grid rows, KPI cells, navigation items
├── config/                   # Project profiles, protocol tables, behaviors, and interaction rules
├── Assets/                   # Application icons and UI assets
└── MainWindow.xaml(.cs)      # Shell only: navigation, page switching, bottom panel, UI timer
```

---

## Tech Stack / 技术栈

- **.NET 8** (`net8.0-windows`) + **WPF**
- **WPF-UI 4.3.0** (Fluent Design UI)
- **OPCFoundation.NetStandard.Opc.Ua 1.5.374.126**

---

## Linux 无界面入口

Linux 和 Windows GUI 共用本仓的 Sim.Core、协议表及原生设备行为；Linux 入口不会启动 Windows UI，也不使用仓外临时服务。Windows 的使用方法保持不变。

先准备与原 GUI 相同格式的项目文件：明确指定项目范围、真实设备参数和 RCS appsettings（含原只读数据库连接），不要把口令、绝对部署路径或测试路线提交到仓库。可一次传多个项目文件。正式入口目前承载 Galaxis TCP 四向车与 OPC UA 输送线；其它已配置的行为会拒绝启动，RFID 实物读卡工具仍留在 Windows。项目中未映射为模拟行为的设备只报告数量，不冒充在线。

    dotnet run --project Sim.Cli/RgvSimulatorCli.csproj -c Release -- --check /path/to/project.json
    dotnet run --project Sim.Cli/RgvSimulatorCli.csproj -c Release -- --serve /path/to/project.json

--check 读取原 RCS 测试库和项目配置，不打开模拟设备端口、不输入任务或应答。项目不能用离线快照替代真实库；数据库和设备地址必须是本机回环。重复设备编号、重复车号或共用 OPC 读写节点会先被拦下，不给多个设备造独立反馈。--serve 使用原报文、原状态机和原时钟；启动前确认端口未占用、已有模拟器已经受控停机，并核对 WCS 中尚未发送的任务。正常结束可用 Ctrl+C 或 SIGTERM。

如果后端已启用正式 `Simulation:Conveyors:UseStandardConnection`，所有 CLI 项目文件须引用同一个实际 RCS `appsettings.json`，`Simulation:Conveyors:DeviceIds` 必须为非空且无重复的数字清单，旧验证开关 `Enabled` 和 `OrdersEnabled` 关闭。载入的输送线必须与该清单完全吻合，漏配与超范围均拒绝启动。请把生效的站点配置保存在受保护的运行配置里，避免后端以额外环境变量覆盖此清单。模拟器只核对范围，后端仍负责发令闸门。

本入口没有自动补货、固定设备编号或站点路线，不从外部设备读取数据。进程冷启动不承诺保留上次的内存互动轨迹；如需保留现场证据，先留存数据库状态和原始报文日志再停止。首次启动使用当前用户独立的 OPC 应用证书目录，不修改已运行项目的证书。

## Getting Started / 运行与发布

Requires **Windows** and **.NET 8 SDK**.

```powershell
# Run the simulator GUI
dotnet run --project RCS.Tools.RgvSimulatorGui.csproj

# Publish a Release build (win-x64)
dotnet publish RCS.Tools.RgvSimulatorGui.csproj -c Release -r win-x64
```

> **Note on NuGet**: Packages restore from `nuget.org`. On an offline machine add your own package folder as a user-level source: `dotnet nuget add source <folder> -n wpf-ui-offline`.

---

## License / 许可

MIT License — see [LICENSE](LICENSE) for details.

### Linux CLI 的 Galaxis 货位初始化

Linux CLI 在连接前只读当前项目本机 RCS 的 WCS_CELL.cell_status=1，仅加载项目地图内且坐标一致的货位。依据 Kernel:Galaxis 的 SwapXY/offset 换算协议坐标；--check 报告数量、不连接设备。读取失败或坐标不符时不启动。运行中不轮询覆盖、不回写库，空顶不冒充载货。

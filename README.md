# RgvSimulatorGui

An industrial warehouse automation & PLC device simulator built with **.NET 8 + WPF**, designed to simulate fleets of four-way shuttles (RGVs), hoists/elevators, conveyors, scanners, safety doors, and RFID readers against upper-level **RCS / WCS** scheduling systems at scale — without requiring physical hardware or PLCs.

工业立体库设备与 PLC 模拟上位机（**.NET 8 + WPF**），内置多协议仿真核心，用于在没有真实 PLC / 现场设备的情况下与上位机调度系统（RCS / WCS）进行大规模联调、压测与故障演练。

---

## Key Features / 核心功能

- **Multi-Protocol Industrial Transport / 多协议工业通讯**
  - **OPC UA Server** (`OpcUaFrameServer`): Embedded OPC UA server with configurable namespace & node templates (`ns=3;s=...`) for PLC byte-frame exchange.
  - **Modbus TCP Slave** (`ModbusTcpSlave`): Configurable bind address (`0.0.0.0` / `127.0.0.1`) for shuttle and hoist register simulation.
  - **Custom TCP Framing** (`TcpFrames`, `TcpDeviceHost`): Binary protocol framing with header/length/CRC16-MODBUS/tail validation, sticky/split packet handling (`FrameSplitter`), heartbeat keepalive, and automatic reconnect (e.g. GALAXIS four-way shuttle).
  - **RFID Reader Testing** (`RfidReaderTester`): Dedicated RFID debugging and simulation panel.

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
│   ├── Rfid/                 # RFID reader test utilities
│   └── World/                # Cell maps, project loader, device hosts, conveyor routing
├── Devices/                  # OPC UA device adapters
├── config/                   # Project profiles, protocol tables, behaviors, and interaction rules
├── Assets/                   # Application icons and UI assets
└── MainWindow.*.cs           # WPF-UI Fluent frontend (Dashboard, Control, Projects, Galaxis, RFID)
```

---

## Tech Stack / 技术栈

- **.NET 8** (`net8.0-windows`) + **WPF**
- **WPF-UI 4.3.0** (Fluent Design UI)
- **OPCFoundation.NetStandard.Opc.Ua 1.5.374.126**

---

## Getting Started / 运行与发布

Requires **Windows** and **.NET 8 SDK**.

```powershell
# Run the simulator GUI
dotnet run --project RCS.Tools.RgvSimulatorGui.csproj

# Publish a Release build (win-x64)
dotnet publish RCS.Tools.RgvSimulatorGui.csproj -c Release -r win-x64
```

> **Note on NuGet**: Packages restore from `nuget.org` by default. The `wpf-ui-offline` entry in `nuget.config` is an optional local offline cache path and can be adjusted or removed if unused.

---

## License / 许可

MIT License — see [LICENSE](LICENSE) for details.

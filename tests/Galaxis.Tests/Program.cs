// dotnet run --project tests/Galaxis.Tests
// 通过真实字段表编解码，手动推进时钟，不连接现场 RCS。
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.Trace;
using Kean.Tools.RgvSimulatorGui.World;

MessageTrace.Enabled = false;
ProtocolCatalog.Current = ProtocolCatalog.Load();
ConveyorHandoff.Run();
ElevatorSimulation.Run();
CarPortDrop.Run();
FaultScenarios.ClockErrors();
var table = ProtocolCatalog.Current.GalaxisShuttle;
var car = new GalaxisShuttle(1, null) { StepMs = 200, ActionMs = 300, AcceptHoldMs = 1000 };
using var host = new TcpDeviceHost<GalaxisShuttle>(1, table, car, "127.0.0.1", 6100, null, null);
var path = new List<string>();
car.Raised += (name, value) =>
{
    if (name is "arrive" or "leave")
    {
        path.Add($"{name} {value}");
        if (name == "arrive") Check(car.CellCode == (string)value, "逐格到达事件与实际位置一致");
    }
};
int no = 0;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

void Send(int type, int x = 0, int y = 0, int mm = 0, int node = 0)
{
    var (sx, sy, sz) = car.ActualCell;
    bool move = type is >= 1 and <= 4;
    host.InjectTask(new Fields
    {
        ["taskNo"] = ++no, ["taskType"] = type, ["distance"] = mm, ["taskEndNodeType"] = node,
        ["startX"] = move ? sx : 0, ["startY"] = move ? sy : 0, ["startZ"] = move ? sz : 0,
        ["endX"] = x, ["endY"] = y, ["endZ"] = move ? sz : 0
    });
    host.Advance(TimeSpan.Zero);
    Check(host.LastCommandFrame.Length == 25 && table.Framing.Check(host.LastCommandFrame) == null, "下发帧和 CRC");
}

byte[] Tick(int ms)
{
    host.Advance(TimeSpan.FromMilliseconds(ms));
    var frame = host.BuildFrame(7);
    Check(frame.Length == 51 && table.Framing.Check(frame) == null, "心跳帧和 CRC");
    Check(frame[4] == 7 && frame[7] == no, "心跳序号、任务序号");
    return frame;
}

static uint Distance(byte[] f) => BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(12));
static uint Barcode(byte[] f) => BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(16));

car.TrySetPosition("1-3-1");
Send(4, 3, 4, 4500);
var f = Tick(999);
Check(f[8] == 1 && f[20] == 2 && f[23] == 0, "已受理，保持静止");
f = Tick(300);
Check(car.StateText == "换向中" && f[22] == 0x24 && f[23] == 0 && Distance(f) == 0, "换向未到位");
f = Tick(1);
Check(f[22] == 0x13 && f[23] == 4 && Distance(f) == 0, "Y 向换向完成再行驶");
f = Tick(199);
Check(Barcode(f) == 0x030101 && path.Count == 0 && Distance(f) == 1492, "不足一格只更新毫米");
f = Tick(1);
Check(f[9] == 3 && f[10] == 1 && f[11] == 1 && Barcode(f) == 0x030201 && Distance(f) == 1500, "首格扫码，逻辑坐标保留起点");
f = Tick(400);
Check(f[8] == 0 && f[10] == 4 && f[20] == 1 && f[23] == 0 && Barcode(f) == 0x030401 && Distance(f) == 4500, "同帧到站完成");
Check(string.Join(",", path) == "leave 01-01-03,arrive 01-02-03,leave 01-02-03,arrive 01-03-03,leave 01-03-03,arrive 01-04-03", "单拍跨格时事件完整");

Send(5);
f = Tick(1299);
Check(f[21] == 0 && f[24] == 1 && Distance(f) == 0, "顶升前无货");
f = Tick(1);
Check(f[8] == 0 && f[21] == 1 && f[24] == 0, "顶升后有货");
car.MmPerCell = 800;
Send(3, 3, 2);
f = Tick(1100);
Check(f[23] == 3 && Distance(f) == 400 && f[24] == 0, "同轴反向无需换向，未给距离按格距估算");
car.StepMs = 100;
f = Tick(50);
Check(Barcode(f) == 0x030301 && Distance(f) == 800, "在途修改每格时间保留进度");
Send(9);
f = Tick(2000);
Check(f[20] == 4 && f[23] == 0 && f[30] == 128 && Barcode(f) == 0x030301 && car.Position == "01-03-03", "急停位置不回跳");
Send(1, 1, 3, 850);
f = Tick(1300);
Check(f[22] == 0x24 && f[23] == 1 && f[30] == 0 && f[21] == 1 && f[24] == 0, "带货换回 X 向");
f = Tick(200);
Check(f[9] == 1 && f[10] == 3 && f[8] == 0 && Distance(f) == 850, "X 负向到站");
Send(6);
f = Tick(1300);
Check(f[21] == 0 && f[24] == 1, "放下无货");

SimClock.Speed = 2;
car.LocateFaultNext = true;
Send(2, 6, 3, 5000);
f = Tick(1000);
Check(f[23] == 2 && Distance(f) == 0, "接收保持不受倍率影响");
f = Tick(500);
Check(f[8] == 4 && f[20] == 5 && f[23] == 0 && f[26] == 1 && Barcode(f) == 0 && Distance(f) == 3000 && car.Position == "01-04-03", "跨拍定位异常，未扫码回零");
Send(20, mm: 3000);
f = Tick(1100);
Check(f[23] == 1 && Barcode(f) == 0 && car.Position == "01-03-03", "自恢复半速反向回退");
f = Tick(200);
Check(f[8] == 0 && f[26] == 0 && Barcode(f) == 0x010301 && f[23] == 0, "自恢复扫码成功");
car.LocateFaultNext = true;
car.RecoverScanFailNext = true;
Send(2, 6, 3, 5000);
Tick(1150);
Send(20, mm: 2000);
f = Tick(1210);
Check(f[23] == 2 && f[8] == 1 && Distance(f) == 2100, "超过回退容差，开始保护前行");
f = Tick(100);
Check(f[8] == 3 && f[23] == 0 && f[34] == 2 && Barcode(f) == 0, "保护前行一半距离后报警");
car.ClearErrors();
Send(4, car.ActualCell.X, 4, 700, 5);
f = Tick(1199);
Check(f[23] == 4 && f[8] == 1 && Barcode(f) == 0x020301, "倍率同时作用于换向和行走");
f = Tick(1);
Check(f[20] == 3 && f[23] == 0 && Distance(f) == 700, "到充电桩自动充电");
car.ActionMs = 0;
Send(2, 5, 4, 3000);
f = Tick(1075);
Check(!car.Charging && f[22] == 0x24 && f[23] == 2 && Barcode(f) == 0x030401, "离桩、零耗时换向、跨阶段计时");
car.Abort();
f = Tick(2000);
Check(f[8] == 3 && f[23] == 0 && f[9] == 2 && Barcode(f) == 0x030401 && Distance(f) == 1500, "中止保留已走距离和条码");
car.Invoke("carry", 2);
f = Tick(0);
Check(f[11] == 1 && Barcode(f) == 0x030401 && car.Position == "02-03-04", "随提升机换层保留逻辑层，条码层也不变");
host.InjectTask(new Fields { ["taskNo"] = ++no, ["taskType"] = 7, ["startX"] = 3, ["startY"] = 4, ["startZ"] = 2 });
Tick(0);
f = Tick(1000);
Check(f[8] == 0 && f[9] == 3 && f[10] == 4 && f[11] == 2 && Barcode(f) == 0x030402 && Distance(f) == 0, "任务 7 更新逻辑坐标");
Console.WriteLine("Galaxis 行走、换向、取放、急停、定位恢复、充电及心跳帧检查通过。");

// 项目配置检查：galaxis-2f 的 RCS 车号 1001–1013 和车上协议设备号 1–13 必须一一对应。
var root = FindRepoRoot();
if (root != null)
{
    var project = SimProject.Load(Path.Combine(root, "config", "galaxis-2f", "project.json"));
    Check(project.Ok, "galaxis-2f 项目配置应能加载：" + string.Join("；", project.Errors));
    Check(!project.FromDatabase && project.DataSource.StartsWith("快照"), "快照已存在时加载项目不应连接 RCS 数据库");
    Check(project.Map.Cells.Count == 2545, "galaxis-2f 的快照应有 2545 个非墙货位");
    var cars = project.Devices.Where(d => d.Behavior == "GalaxisShuttle").ToList();
    Check(cars.Count == 13, "galaxis-2f 应有 13 台穿梭板");
    if (project.AppsettingsPath != null)
    {
        var endpoint = cars[0].Endpoint;
        Check(IPEndPoint.TryParse(endpoint ?? "", out var address) && address.Port > 0 &&
            cars.All(car => car.Endpoint == endpoint), "13 台车应解析到同一个 RCS Galaxis 监听地址");
        Console.WriteLine($"13 台穿梭板的 Galaxis 监听地址为 {endpoint}");
    }
    Check(cars.Select(d => d.Id).SequenceEqual(Enumerable.Range(1001, 13)), "车号应为 1001–1013");
    Check(cars.Select(d => int.TryParse(d.Params["tcpNo"]?.ToString(), out int tcpNo) ? tcpNo : 0)
        .SequenceEqual(Enumerable.Range(1, 13)), "tcpNo 应为 1–13");
    Check(project.Start.Count == 13, "start 应配置 13 台车");
    var startCells = project.Start.Select(pair => project.Map.Cells.FirstOrDefault(cell => cell.Code == pair.Value)).ToList();
    Check(startCells.All(cell => cell != null), "start 的 13 个位置都应在地图上");
    Check(startCells.All(cell => cell.Bay <= 10), "start 的 f_x（界面 Y）不能超过地图上限 10");
    Check(startCells.Select(cell => (cell.Tier, cell.Bay, cell.Row)).Distinct().Count() == 13, "start 的 13 辆应停在不同货位");
    Console.WriteLine("galaxis-2f 配置检查通过：13 台车 1001–1013，tcpNo 1–13，start 13 个货位，Y 坐标均不超过 10。");

    // 单工位穿梭车行为、16 字节协议编解码、输送线货位联动及 standard-plc / 多项目加载校验。
    SimClock.Speed = 1;
    CheckSingleShuttle(root);
    CargoFlow.Run(root, "galaxis-2f-v4");
    CargoFlow.Run(root, "galaxis-2f-full");
    FaultScenarios.Run(root, "galaxis-2f-v4");
    FaultScenarios.Run(root, "galaxis-2f-full");
}

if (args.Contains("--tcp"))
{
    SimClock.Speed = 1;
    await CheckLoopback(table);
    await OpcStationTest.RunAsync();
}

static string FindRepoRoot()
{
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
    {
        if (File.Exists(Path.Combine(dir.FullName, "RCS.Tools.RgvSimulatorGui.slnx")))
        {
            return dir.FullName;
        }
    }
    return null;
}

// 可选的实时时钟检查，使用本机随机端口和默认的 500 ms 心跳。
static async Task CheckLoopback(ProtocolTable table)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    using var clock = new SimClock();
    var shuttle = new GalaxisShuttle(1001, null);
    shuttle.TrySetPosition("1-2-1");
    using var device = new TcpDeviceHost<GalaxisShuttle>(1001, table, shuttle, "127.0.0.1",
        ((IPEndPoint)listener.LocalEndpoint).Port, clock, null, protocolDevice: 1);
    Check(device.WireDevice == 1, "RCS 车号 1001 的车上协议设备号应为 1");
    device.Start();
    using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
    using var stream = connection.GetStream();
    var seen = new List<int>();
    for (int seq = 1; ; seq++)
    {
        var beat = new byte[51];
        await stream.ReadExactlyAsync(beat, timeout.Token);
        Check(table.Framing.Check(beat) == null && beat[4] == seq, "TCP 心跳序号及校验");
        Check(beat[6] == 1, "心跳帧的车上设备号应为 tcpNo=1");
        var reply = new byte[25];
        reply[4] = beat[4];
        reply[5] = reply[6] = 1;
        table.Framing.Seal(reply);
        await stream.WriteAsync(reply, timeout.Token);
        if (seq == 1)
        {
            // 任务 1，Y+ 从 2/1/1 到 2/4/1，三格共 4500 mm。
            var cmd = new byte[25];
            cmd[5] = cmd[6] = cmd[7] = 1;
            cmd[8] = 4;
            BinaryPrimitives.WriteUInt32BigEndian(cmd.AsSpan(9), 4500);
            cmd[13] = cmd[16] = 2;
            cmd[14] = cmd[15] = cmd[18] = 1;
            cmd[17] = 4;
            table.Framing.Seal(cmd);
            await stream.WriteAsync(cmd, timeout.Token);
            continue;
        }
        Check(beat[7] == 1 && beat[9] == 2 && beat[11] == 1, "TCP 任务号与固定轴");
        int y = beat[18];
        if (seen.LastOrDefault() != y) seen.Add(y);
        Console.WriteLine($"心跳 {seq}，逻辑 Y={beat[10]}，条码 Y={y}，距离 {Distance(beat)} mm，换向 0x{beat[22]:X2}，方向 {beat[23]}，结果 {beat[8]}");
        if (beat[8] == 0)
        {
            Check(beat[10] == 4 && beat[23] == 0 && Distance(beat) == 4500, "TCP 到站");
            break;
        }
        Check(beat[8] == 1 && beat[10] == 1 && beat[20] == 2, "TCP 执行中");
        Check(beat[22] == 0x24 ? beat[23] == 0 && Distance(beat) == 0 : beat[22] == 0x13 && beat[23] == 4, "TCP 换向与行驶");
    }
    Check(seen.SequenceEqual(new[] { 1, 2, 3, 4 }) && !device.RcsLost, "TCP 逐格扫码");
}

static void CheckSingleShuttle(string root)
{
    var shuttleTable = ProtocolCatalog.Current.SingleShuttle;
    Check(shuttleTable != null && shuttleTable.Command.FrameBytes == 16 && shuttleTable.Feedback.FrameBytes == 16,
        "single-shuttle-16b 字段表应加载且命令/反馈各 16 字节");

    // 1. 构造 SimWorld，挂载输送线 12014（有货）与 12004（空）+ 单工位穿梭车 11001（停靠 12010 = 6000 mm）
    var world = new SimWorld(null, null, null, null);
    var conv12014 = new PlcConveyor { DeviceId = 12014, Server = "S7 connection_1", ReadTag = "DB2.176,b,10", WriteTag = "DB1.176,b,10", HasCargo = true };
    var conv12004 = new PlcConveyor { DeviceId = 12004, Server = "S7 connection_1", ReadTag = "DB2.46,b,10", WriteTag = "DB1.46,b,10", HasCargo = false };
    using var line = new ConveyorLine(new[] { conv12014, conv12004 }, null, world, null);
    line.Start();

    var rgv = new SingleShuttle(11001) { World = world, SpeedMmPerSec = 1000, ForkMs = 500, AcceptHoldMs = 200, ReportStepMm = 50 };
    Check(rgv.TrySetStation(12010), "11001 应能停靠初始站台 12010");
    using var host = new OpcDeviceHost<SingleShuttle>(11001, shuttleTable, rgv, "S7 connection_1", "DB2.0,b,16", "DB1.0,b,16", null, null) { World = world };
    world.Register(host);

    // 校验初始 DB2 帧（大端编码，位置=6000 > 0，bit3 叉1中位=1，bit6 取消联机停车=1）
    var initFrame = host.BuildFrame();
    Check(initFrame.Length == 16 && initFrame[0] == 0 && initFrame[1] == 0, "初始标志与状态应为 0");
    Check(BinaryPrimitives.ReadUInt32BigEndian(initFrame.AsSpan(4)) == 6000, "初始位置应为 6000 mm（12010）");
    Check((initFrame[8] & 0x07) == 0 && (initFrame[8] & 0x08) != 0 && (initFrame[8] & 0x40) != 0, "初始无货、叉1中位=1、联机停车取消=1");

    // 2. 下发取货命令：DB1 标志=1, 指令=2(取货), 任务号=1001, 目标=12014(3000 mm), byte15=1
    var pickCmd = SingleShuttle.BuildCommandFrame(shuttleTable, flag: 1, cmd: 2, taskNo: 1001, target: 12014, palletSize: 1, onlineStop: 1);
    Check(pickCmd.Length == 16 && pickCmd[0] == 1 && pickCmd[1] == 2 && BinaryPrimitives.ReadUInt16BigEndian(pickCmd.AsSpan(2)) == 1001
          && BinaryPrimitives.ReadUInt32BigEndian(pickCmd.AsSpan(4)) == 12014 && pickCmd[8] == 1 && pickCmd[15] == 1, "DB1 取货命令字节编码正确");
    host.ManualCommand(pickCmd);
    host.Advance(TimeSpan.Zero);
    var runFrame = host.BuildFrame();
    Check(runFrame[0] == 2 && runFrame[1] == 1 && BinaryPrimitives.ReadUInt16BigEndian(runFrame.AsSpan(2)) == 1001, "受理取货后 DB2 应报 flag=2, state=1, taskNo=1001");

    // 途中连续平滑插值：1500 ms 走到 4500 mm（6000 -> 3000 走了一半）
    host.Advance(TimeSpan.FromMilliseconds(1500));
    var midFrame = host.BuildFrame();
    uint midPos = BinaryPrimitives.ReadUInt32BigEndian(midFrame.AsSpan(4));
    Check(midFrame[1] == 1 && midPos == 4500, $"运行中应连续更新坐标，期望 4500，实际 {midPos}");

    // 途中收到联机停车(DB1[15]=0) → 暂停移动且 bit6 清 0；再发 1 恢复
    host.ManualCommand(SingleShuttle.BuildCommandFrame(shuttleTable, 0, 0, 0, 0, onlineStop: 0));
    host.Advance(TimeSpan.Zero);
    host.Advance(TimeSpan.FromMilliseconds(500));
    var stopFrame = host.BuildFrame();
    Check((stopFrame[8] & 0x40) == 0 && BinaryPrimitives.ReadUInt32BigEndian(stopFrame.AsSpan(4)) == 4500, "联机停车期间 bit6=0 且位置保持冻结");
    host.ManualCommand(SingleShuttle.BuildCommandFrame(shuttleTable, 0, 0, 0, 0, onlineStop: 1));
    host.Advance(TimeSpan.Zero);
    Check((host.BuildFrame()[8] & 0x40) != 0, "取消联机停车后 bit6=1");

    // 再走 1500 ms 到 12014（3000 mm）进入叉取，此时叉1中位=0
    host.Advance(TimeSpan.FromMilliseconds(1500));
    var forkFrame = host.BuildFrame();
    Check(forkFrame[1] == 1 && BinaryPrimitives.ReadUInt32BigEndian(forkFrame.AsSpan(4)) == 3000 && (forkFrame[8] & 0x08) == 0, "到达 12014 进入取货叉伸出，中位应为 0");

    // 再过 250 ms 到伸叉中点：12014 货物已被取走、车叉1载货=1，但叉1仍伸出(中位=0)且状态仍为运行(1)
    host.Advance(TimeSpan.FromMilliseconds(250));
    var forkMid = host.BuildFrame();
    Check(forkMid[1] == 1 && (forkMid[8] & 0x08) == 0 && (forkMid[8] & 0x01) != 0, "伸叉中点应已完成交接且叉仍伸出(state=1, middle=0, loaded=1)");
    Check(!conv12014.HasCargo, "伸叉中点应已清空输送线 12014 的有货位");

    // 再过 250 ms 货叉缩回中位并报完成：叉1载货=1、中位=1、状态=2、标志=1
    host.Advance(TimeSpan.FromMilliseconds(250));
    var pickDone = host.BuildFrame();
    Check(pickDone[0] == 1 && pickDone[1] == 2 && BinaryPrimitives.ReadUInt16BigEndian(pickDone.AsSpan(2)) == 1001, "取货完成应报 flag=1, state=2");
    Check((pickDone[8] & 0x01) != 0 && (pickDone[8] & 0x08) != 0, "取货完成后叉1载货=1、中位=1");
    Check(!conv12014.HasCargo, "取货完成应保持输送线 12014 无货");

    // 上位机应答（DB1[0]=2）→ 回空闲，保留位置与有货位
    host.ManualCommand(SingleShuttle.BuildCommandFrame(shuttleTable, flag: 2, cmd: 0, taskNo: 0, target: 0, onlineStop: 1));
    host.Advance(TimeSpan.Zero);
    var afterAck = host.BuildFrame();
    Check(afterAck[1] == 0 && BinaryPrimitives.ReadUInt16BigEndian(afterAck.AsSpan(2)) == 0 && (afterAck[8] & 0x01) != 0, "完成应答后回空闲并保持有货");

    // 3. 下发送货命令到 12004（7000 mm）：4000 ms 移动 + 500 ms 放货 → 12004 有货，车无货
    host.ManualCommand(SingleShuttle.BuildCommandFrame(shuttleTable, flag: 1, cmd: 3, taskNo: 1002, target: 12004, onlineStop: 1));
    host.Advance(TimeSpan.Zero);
    host.Advance(TimeSpan.FromMilliseconds(4000));
    host.Advance(TimeSpan.FromMilliseconds(500));
    var sendDone = host.BuildFrame();
    Check(sendDone[1] == 2 && BinaryPrimitives.ReadUInt32BigEndian(sendDone.AsSpan(4)) == 7000 && (sendDone[8] & 0x01) == 0, "送货完成到 7000 mm 且车无货");
    Check(conv12004.HasCargo, "送货完成应联动置输送线 12004 有货");
    host.ManualCommand(SingleShuttle.BuildCommandFrame(shuttleTable, flag: 2, cmd: 0, taskNo: 0, target: 0, onlineStop: 1));
    host.Advance(TimeSpan.Zero);

    // 4. 故障复位（0 → 4）校验
    rgv.SetFault(35);
    Check(host.BuildFrame()[1] == 35, "置故障码 35 生效");
    host.ManualCommand(SingleShuttle.BuildCommandFrame(shuttleTable, flag: 0, cmd: 0, taskNo: 0, target: 0, onlineStop: 1));
    host.Advance(TimeSpan.Zero);
    Check(host.BuildFrame()[1] == 35, "清故障前置 0 不直接清故障");
    host.ManualCommand(SingleShuttle.BuildCommandFrame(shuttleTable, flag: 4, cmd: 0, taskNo: 0, target: 0, onlineStop: 1));
    host.Advance(TimeSpan.Zero);
    Check(host.BuildFrame()[1] == 0, "标志 4 复位回空闲");

    // 5. standard-plc 项目配置与 galaxis-2f 并行多项目加载校验
    var plcErrors = new List<string>();
    HandshakeSpec.Current = HandshakeSpec.Load(Path.Combine(root, "config", "behaviors"), ProtocolCatalog.Current, plcErrors);
    Check(plcErrors.Count == 0, "behaviors 加载应无错：" + string.Join("；", plcErrors));

    var set = ProjectSet.Load(new[]
    {
        Path.Combine(root, "config", "galaxis-2f", "project.json"),
        Path.Combine(root, "config", "standard-plc", "project.json")
    }, offline: true);
    Check(set.Ok, "galaxis-2f + standard-plc 同时加载应无冲突：" + string.Join("；", set.Errors));
    var plc = set.Projects.Single(p => p.Name == "standard-plc");
    var shuttles = plc.Devices.Where(d => d.Behavior == "SingleShuttle").ToList();
    Check(shuttles.Count == 2 && shuttles.Select(s => s.Id).SequenceEqual(new[] { 11001, 31001 }), "standard-plc 应匹配两台单工位穿梭车 11001、31001");
    Check(shuttles[0].ReadNode == "S7 connection_1.DB2.0,b,16" && shuttles[0].WriteNode == "S7 connection_1.DB1.0,b,16", "11001 OPC 节点名应与后端一致");
    Check(shuttles[1].ReadNode == "S7 connection_1.DB2.330,b,16" && shuttles[1].WriteNode == "S7 connection_1.DB1.330,b,16", "31001 OPC 节点名应与后端一致");
    Check(shuttles.All(s => s.Endpoint == "opc.tcp://127.0.0.1:55101"), "两台单工位穿梭车应解析到本机 55101 OPC 端点");
    Console.WriteLine("单工位穿梭车 16B 协议、连续测距、联机停车、故障复位、输送线联动及 standard-plc 多项目校验全部通过。");
}

using System.Text.Json.Nodes;
using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.World;
using Kean.Tools.RgvSimulatorGui.World.Factories;

/// <summary>
/// 用项目真实配置（V4、美光）跑整条货流，不连 OPC / RCS：
/// 入库 穿梭车 → 12008 → 12007 → 提升机 → 22031 → 四向车取走；出库 四向车放到 22032 → 提升机 → 12005 → 12006 → 穿梭车取走。
/// 测试只扮演上位下任务、应答，货物怎么走全由模拟器自己决定。
/// </summary>
internal static class CargoFlow
{
    private const int StepMs = 50;

    public static void Run(string root, string projectName)
    {
        var project = SimProject.Load(Path.Combine(root, "config", projectName, "project.json"), offline: true);
        Check(project.Errors.Count == 0, $"{projectName} 加载无错：" + string.Join("；", project.Errors));
        var logs = new List<string>();
        var world = project.OpenWorld(null, logs.Add);
        var context = DeviceContext.For(project, null, logs.Add);

        var frames = new Dictionary<int, List<(byte State, ushort No, bool Cargo)>>();
        using var line = PlcConveyorFactory.CreateLine(context,
            project.Devices.Where(d => d.Behavior == "PlcConveyor").Select(d => PlcConveyorFactory.SpecOf(context, d)), runMs: 1000);
        var belts = line.Devices.ToDictionary(d => d.DeviceId);
        Check(belts.Values.All(b => b.Table.Name == "galaxis-conveyor-10b"), $"{projectName} 输送线应全部用 GALAXIS 字段表");
        line.Attach(new RecordingPort(belts.Values, d =>
        {
            var list = frames.TryGetValue(d.DeviceId, out var l) ? l : frames[d.DeviceId] = new();
            var now = (d.State, d.Instruction, d.HasCargo);
            if (list.Count == 0 || list[^1] != now) list.Add(now);
        }));

        var hosts = project.Devices.Where(d => d.Behavior == "PlcElevator").Select(d => PlcElevatorFactory.Create(context, d)).ToList();
        Check(hosts.Count == 4, "四台提升机都应建出来");
        foreach (var h in hosts) world.Register(h);
        var hoist = hosts.Single(h => h.Device == 15001);

        var rgv = new SingleShuttle(11001, logs.Add) { World = world, ForkMs = 500, AcceptHoldMs = 200 };
        rgv.TrySetStation(12011);
        using var rgvHost = new OpcDeviceHost<SingleShuttle>(11001, ProtocolCatalog.Current.SingleShuttle, rgv,
            "S7 connection_1", "DB2.0,b,16", "DB1.0,b,16", null, null) { World = world };
        world.Register(rgvHost);

        var car = new GalaxisShuttle(1001, logs.Add) { ActionMs = 300, AcceptHoldMs = 100 };
        using var carHost = new TcpDeviceHost<GalaxisShuttle>(1001, ProtocolCatalog.Current.GalaxisShuttle, car,
            "127.0.0.1", 1, null, null, protocolDevice: 1) { World = world };
        world.Register(carHost);

        void Tick()
        {
            var dt = TimeSpan.FromMilliseconds(StepMs);
            line.Advance(dt);
            foreach (var h in hosts) h.Advance(dt);
            rgvHost.Advance(dt);
            carHost.Advance(dt);
            world.Engine.Advance(dt);
        }
        void Until(Func<bool> done, string what, int seconds = 60)
        {
            for (int ms = 0; ms < seconds * 1000; ms += StepMs)
            {
                if (done()) return;
                Tick();
            }
            throw new Exception($"{projectName} 货流没走到：{what}。最近日志：{string.Join(" | ", logs.TakeLast(12))}；等待：{string.Join(" | ", world.Engine.Instances)}");
        }
        void Rgv(int command, int station, ushort no)
        {
            rgvHost.ManualCommand(SingleShuttle.BuildCommandFrame(ProtocolCatalog.Current.SingleShuttle, flag: 1, cmd: (byte)command, taskNo: no, target: (uint)station, palletSize: 1, onlineStop: 1));
            Until(() => rgv.State >= 2, $"穿梭车任务 {no} 结束");
        }
        void RgvAck()
        {
            rgvHost.ManualCommand(SingleShuttle.BuildCommandFrame(ProtocolCatalog.Current.SingleShuttle, flag: 2, cmd: 0, taskNo: 0, target: 0, onlineStop: 1));
            Until(() => rgv.State == 0, "穿梭车应答");
        }
        int carTask = 0;
        void Car(int type, string cell)
        {
            var p = cell.Split('-').Select(int.Parse).ToArray();      // 层-列-排
            car.TrySetPosition($"{p[0]}-{p[2]}-{p[1]}");
            carHost.InjectTask(new Fields { ["taskNo"] = ++carTask, ["taskType"] = type });
            Until(() => car.TaskNo == carTask && !car.IsBusy, $"四向车{GalaxisShuttle.TypeText(type)}");
            Check(car.TaskResult == GalaxisShuttle.ResultDone, "四向车任务回 0");
        }
        // 送一托货，沿途盯着：任何时刻只有一份货，位置只往前走、不跳
        void Convey(int from, int to, ushort no, params int[] path)
        {
            foreach (var l in frames.Values) l.Clear();
            string reject = null;
            line.Update(belts[from], () => reject = belts[from].Start(6, no, to));
            Check(reject == null, $"{from} 接受指令：{reject}");
            var visited = new List<int>();
            var last = path.ToDictionary(id => id, id => double.NegativeInfinity);
            double maxStep = 0;
            Until(() =>
            {
                var holding = path.Where(id => belts[id].HasCargo).ToList();
                bool inHoist = hosts.Any(h => h.Behavior.HasCargo);
                Check(holding.Count + (inHoist ? 1 : 0) == 1, $"{from}→{to} 途中应始终只有一份货，现在在 {string.Join(",", holding)}{(inHoist ? " + 提升机" : "")}");
                if (holding.Count == 1)
                {
                    int id = holding[0];
                    if (visited.LastOrDefault() != id) visited.Add(id);
                    double position = belts[id].Position;
                    if (!double.IsNegativeInfinity(last[id]))
                    {
                        Check(position >= last[id], $"{id} 上货不倒退");
                        maxStep = Math.Max(maxStep, position - last[id]);
                    }
                    last[id] = position;
                }
                return belts[to].State == 2;
            }, $"{from}→{to} 到终点", 120);
            Check(visited.SequenceEqual(path), $"{from}→{to} 应依次经过 {string.Join("→", path)}，实际 {string.Join("→", visited)}");
            Check(maxStep <= StepMs / 1000.0 + 1e-9, $"每拍最多走 {StepMs / 1000.0} 格，实际 {maxStep}");
            Check(belts[to].Instruction == no && belts[to].HasCargo && !belts[from].HasCargo, "到位时终点有货、起点无货");
            // 上位口径：只有终点报一次完成；终点报完成前先报过运行；货没到位前不能“有货 + 非运行”
            foreach (int id in path)
            {
                Check(frames[id].Count(f => f.State == 2) == (id == to ? 1 : 0), $"{id} 报完成的次数");
                Check(frames[id].Any(f => f.State == 1 && f.No == no), $"{id} 应报过运行 + 指令号");
            }
            Check(frames[to].SkipWhile(f => f.State != 1).TakeWhile(f => f.State != 2).All(f => f.State == 1), $"{to} 到位前一直报运行");
            bool acked = false;
            line.Update(belts[to], () => acked = belts[to].Ack());
            Check(acked && belts[to].State == 0 && belts[to].HasCargo, "应答后回空闲、有货保持");
        }

        // 1. 入库：12011 有货 → 穿梭车 → 12008 → 12007 → 15001 → 22031 → 四向车
        line.Update(belts[12011], () => belts[12011].HasCargo = true);
        Rgv(2, 12011, 1);
        Check(rgv.State == 2 && !belts[12011].HasCargo, "穿梭车取走 12011 的货");
        RgvAck();
        Rgv(3, 12008, 2);
        Check(rgv.State == 2 && belts[12008].HasCargo, "穿梭车把货放到 12008");
        RgvAck();
        Convey(12008, 22031, 101, 12008, 12007, 22031);
        Check(hoist.Behavior.CurrentLayer == 2 && !hoist.Behavior.PalletRun && hoist.Behavior.State == 0, "托盘送完，提升机停在 2 层空闲");
        Car(GalaxisShuttle.LiftTask, "02-02-03");
        Check(!belts[22031].HasCargo && car.Cargo && car.PeekCargo() is { Placeholder: false }, "四向车取走 22031 的货");

        // 2. 出库：四向车放到 22032 → 15002 → 12005 → 12006 → 穿梭车
        Car(GalaxisShuttle.LowerTask, "02-04-02");
        Check(belts[22032].HasCargo && belts[22032].State == 0 && !car.Cargo && car.PalletStatus == 0, "四向车把货放到 22032，等上位指令");
        Convey(22032, 12006, 102, 22032, 12005, 12006);
        Rgv(2, 12006, 3);
        Check(rgv.State == 2 && !belts[12006].HasCargo, "穿梭车取走 12006 的货");
        RgvAck();

        // 12015 入库口：直接经 12014 停靠等穿梭车取货
        line.Update(belts[12015], () => belts[12015].HasCargo = true);
        Convey(12015, 12014, 103, 12015, 12014);
        Check(belts[12014].HasCargo && belts[12014].State == 0, "货到 12014 后应停在 12014 等穿梭车取货");
        Rgv(2, 12014, 4);
        Check(rgv.State == 2 && rgv.Fork1Loaded && !belts[12014].HasCargo, "穿梭车从 12014 取走货");
        RgvAck();
        Rgv(3, 12008, 5);
        RgvAck();
        line.Update(belts[12008], () => { belts[12008].HasCargo = false; });

        // 2b. 补全物理路线回归：1F 15004、3F 15002/15004 及 1F/3F 外侧含移载机双向线
        void ConveyAndClear(int from, int to, ushort no, params int[] path)
        {
            line.Update(belts[from], () => belts[from].HasCargo = true);
            Convey(from, to, no, path);
            line.Update(belts[to], () => belts[to].HasCargo = false);
        }
        ConveyAndClear(22034, 12002, 201, 22034, 12001, 12002);
        ConveyAndClear(22032, 32006, 202, 22032, 32005, 32006);
        ConveyAndClear(22034, 32002, 203, 22034, 32001, 32002);
        ConveyAndClear(12017, 12014, 204, 12017, 12016, 12015, 12014);
        ConveyAndClear(12015, 12017, 205, 12015, 12016, 12017);
        ConveyAndClear(12011, 12013, 206, 12011, 12012, 12013);
        ConveyAndClear(32017, 32015, 207, 32017, 32016, 32015);
        ConveyAndClear(32015, 32017, 208, 32015, 32016, 32017);
        ConveyAndClear(32011, 32012, 209, 32011, 32012);
        ConveyAndClear(32012, 32011, 210, 32012, 32011);
        ConveyAndClear(32013, 32014, 211, 32013, 32014);
        ConveyAndClear(32014, 32013, 212, 32014, 32013);

        // 3. 空口、满口：四向车空顶不凭空有货；口上有货时放不下、货留在车上；穿梭车报故障
        Car(GalaxisShuttle.LiftTask, "02-02-03");
        Check(!car.Cargo, "口上没货，四向车顶升后应无货");
        Car(GalaxisShuttle.LowerTask, "02-02-03");
        Car(GalaxisShuttle.LiftTask, "02-05-05");
        line.Update(belts[22032], () => belts[22032].HasCargo = true);
        Car(GalaxisShuttle.LowerTask, "02-04-02");
        Check(car.Cargo && belts[22032].HasCargo, "口上有货，四向车的货应留在车上");
        Rgv(2, 12011, 5);
        Check(rgv.State == 33 && !belts[12011].HasCargo, "穿梭车取空口应报故障 33");

        // 4. 提升机互斥：等车进梯期间托盘在口外等；运托盘期间 WCS 的取车命令不丢，送完接着执行
        rgvHost.ManualCommand(SingleShuttle.BuildCommandFrame(ProtocolCatalog.Current.SingleShuttle, flag: 4, cmd: 0, taskNo: 0, target: 0, onlineStop: 1));
        void Lift(int type, int number, int destination)
        {
            if (type == 3) hoist.Behavior.OnByteWrite(8, 5);
            var frame = ProtocolCatalog.Current.PlcElevator.Command.Encode(new Fields { ["header"] = 1L, ["type"] = (long)type, ["number"] = (long)number, ["destination"] = (long)destination });
            for (int i = 1; i <= 7; i++) hoist.Behavior.OnByteWrite(i, frame[i]);
            hoist.Behavior.OnByteWrite(0, 1);
        }
        Lift(2, 11, 12031);
        Until(() => hoist.Behavior.State == 2, "取车到 1 层");
        hoist.Behavior.OnByteWrite(0, 2);
        line.Update(belts[12008], () => belts[12008].HasCargo = true);
        line.Update(belts[12008], () => belts[12008].Start(6, 103, 32031));
        for (int i = 0; i < 200; i++) Tick();
        Check(belts[12007].HasCargo && belts[12007].State == 0 && !hoist.Behavior.PalletRun, "等车进梯期间，托盘停在 12007 等");
        hoist.Behavior.OnByteWrite(9, 6);
        Until(() => hoist.Behavior.HasCargo, "车用完，托盘进提升机");
        var feedback = new Fields();
        hoist.Behavior.Fill(feedback);
        Check(feedback.Int("state") == 1 && feedback.Int("cabinOccupied") == 1 && feedback.Int("atLayer") == 0 && feedback.Int("allowEnter") == 0
              && feedback.Int("instruction") == 11, "运托盘期间报运行、有物、不到位、不允许进，任务号不动");
        Lift(2, 12, 12031);
        Until(() => belts[32031].State == 2, "托盘到 32031");
        Until(() => hoist.Behavior.State == 2 && hoist.Behavior.Instruction == 12 && hoist.Behavior.CurrentLayer == 1, "期间收到的取车命令补执行");

        foreach (var h in hosts) h.Dispose();
        Check(world.Engine.Instances.Count == 0, "没有遗留的规则实例");
        Check(!logs.Any(l => l.Contains("出错")), "规则没有报错：" + logs.FirstOrDefault(l => l.Contains("出错")));
        Console.WriteLine($"{projectName} 全流程货流通过：入库、出库逐节连续移动，提升机换层、车线交接、互斥、空口满口。");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("货流检查未通过：" + message);
    }
}

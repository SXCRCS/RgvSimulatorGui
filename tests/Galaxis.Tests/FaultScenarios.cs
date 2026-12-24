using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.World;
using Kean.Tools.RgvSimulatorGui.World.Factories;

/// <summary>异常场景：交接途中清货、长时间占用、提升机故障复位、空帧、空车送货、清空规则实例。用项目真实配置，不连 OPC / RCS</summary>
internal static class FaultScenarios
{
    public static void Run(string root, string projectName)
    {
        CargoRemovedDuringTransfer(root, projectName);
        DownstreamOccupiedForHours(root, projectName);
        HoistFaultDuringPalletRun(root, projectName);
        CargoRemovedWhileWaitingHoist(root, projectName);
        ClearPendingDuringPalletRun(root, projectName);
        InvalidConveyorFrames(root, projectName);
        ShuttleWithoutCargo(root, projectName);
        RgvHandoff(root, projectName);
        Console.WriteLine($"{projectName} 异常场景通过：途中清货、长时间占用、提升机故障复位、空帧、空车送货、清空规则。");
    }

    /// <summary>跨节交接途中源上的货被清掉：下一节不能凭空多出一托，两节都回空闲、能接新指令</summary>
    private static void CargoRemovedDuringTransfer(string root, string projectName)
    {
        using var rig = new Rig(root, projectName);
        rig.Send(12008, 7, 22031);
        rig.Until(() => rig.Belts[12008].InTransfer, "12008 开始交接");
        rig.Line.Update(rig.Belts[12008], () => rig.Belts[12008].TrySetField("hasCargo", 0, out _));
        rig.Go(10);
        foreach (int id in new[] { 12008, 12007 })
        {
            var belt = rig.Belts[id];
            Check(!belt.HasCargo && belt.State == 0 && belt.Instruction == 0 && !belt.InTransfer && !belt.Reserved, $"途中清货后 {id} 应回到空闲无货");
        }
        rig.Send(12008, 8, 22031);
        rig.Until(() => rig.Belts[22031].State == 2, "清货后重新下发的货走到终点");
    }

    /// <summary>下游占用几小时：空出来后照样交过去</summary>
    private static void DownstreamOccupiedForHours(string root, string projectName)
    {
        using var rig = new Rig(root, projectName);
        rig.Belts[12007].HasCargo = true;
        rig.Send(12008, 7, 22031);
        rig.Go(3 * 3600, 1000);
        rig.Belts[12007].HasCargo = false;
        rig.Belts[22031].HasCargo = true;
        rig.Until(() => rig.Belts[12007].HasCargo && rig.Belts[12007].WaitingDownstream, "占用 3 小时后空出来，货交到 12007");
        rig.Go(3 * 3600, 1000);
        Check(!rig.Hoist.PalletRun, "目标口占着时不应占用提升机");
        rig.Belts[22031].HasCargo = false;
        rig.Until(() => rig.Belts[22031].State == 2 && rig.Belts[22031].Instruction == 7, "目标口空出来后经提升机送到");
    }

    /// <summary>运托盘途中提升机故障：停在原地，复位后接着走完；途中手改层也不卡死</summary>
    private static void HoistFaultDuringPalletRun(string root, string projectName)
    {
        using var rig = new Rig(root, projectName);
        rig.Send(12008, 7, 112031);
        rig.Until(() => rig.Hoist.HasCargo && rig.Hoist.CurrentLayer >= 3, "载货升到 3 层");
        rig.Hoist.TrySetField("state", 30, out _);
        int layer = rig.Hoist.CurrentLayer;
        rig.Go(300);
        Check(rig.Hoist.CurrentLayer == layer && rig.Hoist.HasCargo && rig.Hoist.State == 30, "故障 5 分钟内应停在原层、货还在轿厢");
        rig.Hoist.OnByteWrite(0, 4);
        rig.Until(() => rig.Hoist.CurrentLayer > layer, "复位后接着往上走");
        rig.Hoist.TrySetField("layer", 2, out _);
        rig.Until(() => rig.Belts[112031].State == 2 && rig.Belts[112031].Instruction == 7, "复位、改层后仍送到 11 层");
        Check(!rig.Hoist.PalletRun && !rig.Hoist.HasCargo && rig.Hoist.ReportedState == 0, "送完提升机应空闲");
    }

    /// <summary>等目标口期间本节货被清掉：不再等，之后目标口空出来也不占用提升机</summary>
    private static void CargoRemovedWhileWaitingHoist(string root, string projectName)
    {
        using var rig = new Rig(root, projectName);
        rig.Belts[22031].HasCargo = true;
        rig.Send(12008, 7, 22031);
        rig.Until(() => rig.Belts[12007].WaitingDownstream && rig.Belts[12007].HasCargo, "货停在 12007 等目标口");
        rig.Belts[12007].ClearFeedback();
        rig.Belts[22031].ClearFeedback();
        rig.Go(5);
        Check(!rig.Hoist.PalletRun && !rig.Belts[22031].Reserved && rig.World.Engine.RunningInstanceCount == 0, "货没了，不应再叫提升机、预约目标口");
    }

    /// <summary>运托盘途中清空规则：提升机不再报运行，目标口解除预约</summary>
    private static void ClearPendingDuringPalletRun(string root, string projectName)
    {
        using var rig = new Rig(root, projectName);
        rig.Send(12008, 7, 112031);
        rig.Until(() => rig.Hoist.HasCargo && rig.Hoist.CurrentLayer >= 3, "载货升到 3 层");
        var cleared = rig.World.Engine.ClearPendingAsync();
        rig.Go(0.05);
        Check(cleared.IsCompletedSuccessfully && cleared.Result.Contains("instances=1"), "下一拍应清完并返回清了什么");
        Check(!rig.Hoist.PalletRun && rig.Hoist.ReportedState == 0 && !rig.Belts[112031].Reserved && rig.World.Engine.ReservationCount == 0,
            "清空后提升机应释放、目标口应解除预约");
    }

    /// <summary>空帧、清除帧、没有指令号的帧都不算指令，不能占住输送线；WCS 写入走排队，下一拍生效</summary>
    private static void InvalidConveyorFrames(string root, string projectName)
    {
        using var rig = new Rig(root, projectName);
        var belt = rig.Belts[12008];
        foreach (var (header, type, number, destination) in new[] { (0, 0, 0, 0), (4, 0, 0, 0), (1, 6, 0, 22031), (0, 6, 7, 22031) })
        {
            rig.Line.Write(belt, Command(header, type, number, destination));
            rig.Go(0.1);
            Check(belt.State == 0 && belt.Instruction == 0 && !belt.WaitingDownstream, $"标志位 {header}、指令号 {number} 的帧不应启动输送线");
        }
        belt.HasCargo = true;
        rig.Line.Write(belt, Command(1, 6, 7, 22031));
        rig.Until(() => rig.Belts[22031].State == 2 && rig.Belts[22031].Instruction == 7, "之后的正式指令照常执行");
        rig.Belts[12008].HasCargo = true;
        rig.Line.Write(rig.Belts[22031], Command(1, 6, 8, 12008));
        rig.Go(0.1);
        Check(rig.Logs.Any(l => l.Contains("22031") && l.Contains("不接收")), "拒收要记原因");
    }

    /// <summary>单工位穿梭车：空车送货报故障、站台不多出货；空取模拟不动站台的货</summary>
    private static void ShuttleWithoutCargo(string root, string projectName)
    {
        using var rig = new Rig(root, projectName);
        var shuttle = new SingleShuttle(11001) { World = rig.World, ForkMs = 500, AcceptHoldMs = 200 };
        shuttle.TrySetStation(12008);
        void Command(int command)
        {
            shuttle.OnWrite(new Fields { ["flag"] = 1L, ["command"] = (long)command, ["taskNo"] = 5L, ["target"] = 12008L });
            for (int i = 0; i < 40; i++) shuttle.Tick(TimeSpan.FromMilliseconds(50));
        }

        Command(3);
        Check(shuttle.State == 33 && !rig.Belts[12008].HasCargo, "空车送货应报故障 33，站台不能多出货");
        shuttle.ClearFault();
        rig.Belts[12008].HasCargo = true;
        shuttle.EmptyPick = true;
        Command(2);
        Check(shuttle.State == 2 && !shuttle.Fork1Loaded && rig.Belts[12008].HasCargo, "空取应报完成、车上无货、站台的货还在");
    }

    /// <summary>16 字节 RGV：和站台交接走同一套逻辑；故障后货没了再送货，不能凭空多出货</summary>
    private static void RgvHandoff(string root, string projectName)
    {
        using var rig = new Rig(root, projectName);
        var rgv = new PlcRgv { DeviceId = 11009, World = rig.World, RunMs = 200 };
        void Command(int type, int destination)
        {
            rgv.OnWrite(new Fields { ["header"] = 1L, ["type"] = (long)type, ["number"] = 3L, ["destination"] = (long)destination });
        }
        void Go()
        {
            for (int i = 0; i < 20; i++) rgv.Tick(TimeSpan.FromMilliseconds(50));
        }

        rig.Belts[12008].HasCargo = true;
        Command(2, 12008);
        Go();
        Check(rgv.State == 2 && rgv.HasCargo && !rig.Belts[12008].HasCargo, "RGV 应把站台的货取走");
        rgv.OnWrite(new Fields { ["header"] = 2L });
        Command(3, 12008);
        rgv.Invoke("clearCargo");
        Go();
        Check(rgv.State == 33 && !rig.Belts[12008].HasCargo, "RGV 送货时车上没货应报故障 33，站台不能多出货");
    }

    /// <summary>时钟：一个回调一直抛异常，不影响别的回调，同样的错不刷屏但要记下来</summary>
    public static void ClockErrors()
    {
        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var clock = new SimClock { Log = logs.Enqueue };
        using var ticked = new CountdownEvent(5);
        clock.Add(_ => throw new InvalidOperationException("测试异常"));
        clock.Add(_ => { if (!ticked.IsSet) ticked.Signal(); });
        Check(ticked.Wait(TimeSpan.FromSeconds(10)), "别的回调应继续推进");
        Check(logs.Count == 1 && logs.TryPeek(out var log) && log.Contains("测试异常"), $"同样的错只记一次，实际 {logs.Count} 次");
        Console.WriteLine("时钟推进出错：记日志、不刷屏、不影响别的设备 OK");
    }

    private static byte[] Command(int header, int type, int number, int destination) => ProtocolCatalog.Current.PlcConveyor.Command.Encode(
        new Fields { ["header"] = (long)header, ["type"] = (long)type, ["number"] = (long)number, ["destination"] = (long)destination });

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("异常场景检查未通过：" + message);
    }

    /// <summary>一套项目的输送线 + 提升机，手动推进时钟</summary>
    private sealed class Rig : IDisposable
    {
        private const int StepMs = 50;
        private readonly List<OpcByteHost<PlcElevator>> _hosts;

        public Rig(string root, string projectName)
        {
            var project = SimProject.Load(Path.Combine(root, "config", projectName, "project.json"), offline: true);
            Check(project.Errors.Count == 0, $"{projectName} 加载无错：" + string.Join("；", project.Errors));
            World = project.OpenWorld(null, Logs.Add);
            var context = DeviceContext.For(project, null, Logs.Add);
            Line = PlcConveyorFactory.CreateLine(context,
                project.Devices.Where(d => d.Behavior == "PlcConveyor").Select(d => PlcConveyorFactory.SpecOf(context, d)), runMs: 1000);
            Belts = Line.Devices.ToDictionary(d => d.DeviceId);
            Line.Start();
            _hosts = project.Devices.Where(d => d.Behavior == "PlcElevator").Select(d => PlcElevatorFactory.Create(context, d)).ToList();
            foreach (var host in _hosts) World.Register(host);
            Hoist = _hosts.Single(h => h.Device == 15001).Behavior;
        }

        public SimWorld World { get; }
        public Dictionary<int, PlcConveyor> Belts { get; }
        public ConveyorLine Line { get; }
        public PlcElevator Hoist { get; }
        public List<string> Logs { get; } = new();

        public void Send(int from, int number, int destination)
        {
            Belts[from].HasCargo = true;
            Line.Write(Belts[from], Command(1, 6, number, destination));
        }

        public void Go(double seconds, int stepMs = StepMs)
        {
            var elapsed = TimeSpan.FromMilliseconds(stepMs);
            for (double ms = 0; ms < seconds * 1000; ms += stepMs)
            {
                Line.Advance(elapsed);
                foreach (var host in _hosts) host.Advance(elapsed);
                World.Engine.Advance(elapsed);
            }
        }

        public void Until(Func<bool> done, string what)
        {
            for (int ms = 0; ms < 120_000; ms += StepMs)
            {
                if (done()) return;
                Go(StepMs / 1000.0);
            }
            throw new Exception($"异常场景没走到：{what}。最近日志：{string.Join(" | ", Logs.TakeLast(12))}；等待：{string.Join(" | ", World.Engine.Instances)}");
        }

        public void Dispose()
        {
            Line.Dispose();
            foreach (var host in _hosts) host.Dispose();
        }
    }
}

using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.World;

/// <summary>四向车在输送线口放货：走真实的规则和推进顺序（事件排队，本拍末尾才分派），线口要收到货</summary>
internal static class CarPortDrop
{
    public static void Run()
    {
        Drop("01-09-02", portFull: false, portGets: true, carKeeps: false, "空线口：货交给线口，车变空");
        Drop("01-09-02", portFull: true, portGets: true, carKeeps: true, "线口已有货：不收，货留在车上");
        Drop("01-08-10", portFull: false, portGets: false, carKeeps: false, "普通货位：车变空，线口不变");
        Console.WriteLine("CarPortDrop: 四向车线口放货 OK");
    }

    private static void Drop(string at, bool portFull, bool portGets, bool carKeeps, string what)
    {
        var rules = RuleSet.Load(new[] { Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "config", "rules", "standard.json")) }, new List<string>());
        var errors = new List<string>();
        string file = Path.GetTempFileName();
        File.WriteAllText(file, CellMap.Header + "\n01-08-10,1,8,10,179,\n01-09-02,1,9,2,196,12034\n");
        var map = CellMap.Load(file, new Dictionary<int, int?>(), Array.Empty<int>(), errors);
        File.Delete(file);
        if (errors.Count > 0) throw new Exception(string.Join("；", errors));
        var world = new SimWorld(map, Array.Empty<Dock>(), rules, _ => { });
        var port = new PlcConveyor { DeviceId = 12034, HasCargo = portFull, Table = ProtocolCatalog.Current.PlcConveyor };
        using var line = new ConveyorLine(new[] { port }, SimClock.Shared, world, _ => { });
        line.Start();
        var car = new GalaxisShuttle(1, null) { StepMs = 200, ActionMs = 300 };
        if (!car.TrySetPosition($"{at[..2]}-{at[6..]}-{at[3..5]}") || car.CellCode != at) throw new Exception("车没放到 " + at);
        car.Cargo = true;
        car.PalletStatus = 1;
        using var host = new TcpDeviceHost<GalaxisShuttle>(1, ProtocolCatalog.Current.GalaxisShuttle, car, "127.0.0.1", 6100, null, null) { World = world };
        world.Register(host);
        host.InjectTask(new Fields { ["taskNo"] = 1, ["taskType"] = GalaxisShuttle.LowerTask });
        for (int i = 0; i < 40; i++) host.Advance(TimeSpan.FromMilliseconds(50));
        if (car.PalletStatus != 0 && !carKeeps) throw new Exception($"{what}：托板没放下");
        if (port.HasCargo != portGets) throw new Exception($"{what}：线口有货 = {port.HasCargo}");
        if (car.Cargo != carKeeps) throw new Exception($"{what}：车上有货 = {car.Cargo}");
    }
}

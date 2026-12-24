using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kean.Tools.RgvSimulatorGui;
using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.World;
using Opc.Ua.Configuration;

if (args.Length < 2 || args[0] is not ("--check" or "--serve"))
{
    Console.Error.WriteLine("Usage: RgvSimulatorCli (--check | --serve) <project.json> [<project.json> ...]");
    return 2;
}

try
{
    ProtocolCatalog.Current = ProtocolCatalog.Load();
    var plans = args.Skip(1).Select(Load).ToArray();
    if (plans.SelectMany(x => x.Project.Devices).Where(x => x.Behavior != null).GroupBy(x => x.Id).Any(x => x.Count() != 1))
        throw new InvalidDataException("A simulated device ID is present in more than one selected project.");
    if (plans.SelectMany(x => x.OpcPorts).GroupBy(x => x.Key).Any(x => x.Count() != 1))
        throw new InvalidDataException("Select only one project for each configured OPC listen port.");
    if (plans.SelectMany(x => x.Cars).GroupBy(x => (x.Link.Port, x.Wire)).Any(x => x.Count() != 1))
        throw new InvalidDataException("The selected projects reuse a Galaxis wire address on the same port.");
    if (plans.SelectMany(x => x.OpcPorts).Select(x => x.Key).Intersect(plans.SelectMany(x => x.Cars).Select(x => x.Link.Port)).Any())
        throw new InvalidDataException("The OPC listener cannot share the Galaxis backend port.");
    VerifyFormalConveyorScope(plans);
    foreach (var plan in plans)
    {
        Console.WriteLine($"Configuration accepted: {Path.GetFileName(plan.Project.FilePath)}; {plan.Cars.Length} Galaxis, {plan.Belts.Sum(x => x.Count())} conveyor(s), {plan.Project.Devices.Count(x => x.Behavior == "PlcRgv")} PlcRgv from RCS database, {plan.Project.Devices.Count(x => x.Behavior == "PlcElevator")} elevator(s), {plan.Project.Devices.Count(x => x.Behavior == "SingleShuttle")} single shuttle(s), {plan.Project.Devices.Count(x => x.Behavior == null)} device record(s) without a simulator behavior, {plan.Project.Warnings.Count} warning(s).");
        foreach (var warning in plan.Project.Warnings)
            Console.WriteLine($"  warning: {warning}");
    }
    foreach (var plan in plans.Where(p => p.Cars.Length != 0))
        Log($"Galaxis shelf stock initialized: {plan.LoadedShelfCount} occupied cell(s) from the RCS database and project layout.");
    if (args[0] == "--check") return 0;

    using var shutdown = new CancellationTokenSource();
    Console.CancelKeyPress += OnCancel;
    using var term = OperatingSystem.IsLinux()
        ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal => { signal.Cancel = true; shutdown.Cancel(); }) : null;
    var stops = new Stack<Action>();
    try
    {
        foreach (var plan in plans)
        {
            shutdown.Token.ThrowIfCancellationRequested();
            var p = plan.Project;
            p.World = new SimWorld(p.Map, p.Docks, p.RuleSet, Log) { Routes = p.Routes };
            SimClock.Shared.Add(p.World.Engine.Advance);
            stops.Push(() => SimClock.Shared.Remove(p.World.Engine.Advance));
            foreach (var port in plan.OpcPorts)
            {
                shutdown.Token.ThrowIfCancellationRequested();
                await StartOpc(p, port, stops);
            }
            foreach (var car in plan.Cars)
            {
                shutdown.Token.ThrowIfCancellationRequested();
                StartGalaxis(p, car, plan.ShelfStock, stops);
            }
        }
        Console.WriteLine("Simulator started. Ctrl+C stops the selected project(s).");
        await Task.Delay(Timeout.Infinite, shutdown.Token);
    }
    catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
    finally
    {
        Console.CancelKeyPress -= OnCancel;
        while (stops.TryPop(out var stop))
            try { stop(); } catch (Exception ex) { Console.Error.WriteLine($"Simulator cleanup: {ex.GetType().Name}"); }
    }
    return 0;

    void OnCancel(object sender, ConsoleCancelEventArgs e) { e.Cancel = true; shutdown.Cancel(); }
}
catch (Exception ex)
{
    // Database/OPC library exceptions may include a connection string. Do not echo them.
    Console.Error.WriteLine(ex is InvalidDataException ? ex.Message : $"Simulator startup failed: {ex.GetType().Name}.");
    return 1;
}

static void Log(string message) => Console.WriteLine(message);

static Plan Load(string path)
{
    var file = Path.GetFullPath(path);
    var input = SimProject.Load(file, offline: true);
    if (string.IsNullOrWhiteSpace(input.AppsettingsPath) || !File.Exists(input.AppsettingsPath))
        throw new InvalidDataException("The project must reference an existing RCS appsettings.json.");
    var settings = JsonNode.Parse(File.ReadAllText(input.AppsettingsPath), documentOptions: new JsonDocumentOptions
    { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
    var connection = settings?["Database"]?["Default"]?["ConnectionString"]?.GetValue<string>();
    if (string.IsNullOrWhiteSpace(connection) || !LocalDatabase(connection))
        throw new InvalidDataException("The simulator requires the same-machine RCS test database (loopback). No remote connection was opened.");
    var formalScope = ReadFormalConveyorScope(settings);
    var project = SimProject.Load(file, readDatabase: true);   // 项目配置成"快照优先"的也读库
    if (!project.Ok || !project.FromDatabase)
        throw new InvalidDataException($"RCS project load failed or used a fallback snapshot ({project.Errors.Count} validation error(s), {project.Warnings.Count} warning(s)). Check the selected profile and the read-only DB config.");
    var devices = project.Devices.Where(x => x.Behavior != null).ToArray();
    if (devices.Length == 0) throw new InvalidDataException("The RCS project selected no configured devices.");
    var unsupported = devices.Where(x => x.Behavior is not ("GalaxisShuttle" or "PlcConveyor" or "PlcRgv" or "PlcElevator" or "SingleShuttle" or "Passive"))
        .Select(x => x.Behavior).Distinct().Order().ToArray();
    if (unsupported.Length > 0)
        throw new InvalidDataException("No Linux host is configured for project behavior(s): " + string.Join(", ", unsupported) + ". No device was started.");
    if (devices.GroupBy(x => x.Id).Any(x => x.Count() != 1))
        throw new InvalidDataException("Duplicate physical device IDs in one configured project.");
    var opcDevices = devices.Where(x => x.Behavior is "PlcConveyor" or "SingleShuttle").Select(x => (Device: x, Address: Endpoint(x.Endpoint, true)))
        .GroupBy(x => x.Address.Port, x => x.Device).ToArray();
    var lanes = opcDevices.SelectMany(g => g.Where(x => x.Behavior == "PlcConveyor").Select(x => (Port: g.Key, Device: x)))
        .GroupBy(x => x.Port, x => x.Device).ToArray();
    foreach (var port in opcDevices)
    {
        foreach (var d in port)
            if (project.OpcNamespace != 3 || string.IsNullOrWhiteSpace(d.ReadNode) || string.IsNullOrWhiteSpace(d.WriteNode)
                || ProtocolCatalog.Current.Find(d.Protocol) == null)
                throw new InvalidDataException($"OPC device {d.Id} ({d.Behavior}) does not have the expected RCS namespace, protocol or configured OPC nodes.");
        var duplicates = port.SelectMany(d => new[] { (d.Id, Node: d.ReadNode), (d.Id, Node: d.WriteNode) })
            .GroupBy(d => d.Node, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() != 1).ToArray();
        if (duplicates.Length > 0)
            throw new InvalidDataException($"OPC port {port.Key} has {duplicates.Length} shared node name(s) across {duplicates.SelectMany(g => g).Select(x => x.Id).Distinct().Count()} devices; these are not independent targets and will not be started.");
    }
    foreach (var d in devices.Where(x => x.Behavior == "PlcRgv"))
    {
        if (project.OpcNamespace != 3 || string.IsNullOrWhiteSpace(d.ReadNode) || string.IsNullOrWhiteSpace(d.WriteNode)
            || ProtocolCatalog.Current.Find(d.Protocol) == null)
            throw new InvalidDataException($"PlcRgv {d.Id} does not have the expected RCS namespace, protocol or configured OPC nodes.");
        var addr = Endpoint(d.Endpoint, true);
        if (!lanes.Any(g => g.Key == addr.Port))
            throw new InvalidDataException($"PlcRgv {d.Id} is on OPC port {addr.Port} but no PlcConveyor shares that port; hang it on the conveyor OPC server.");
    }
    foreach (var d in devices.Where(x => x.Behavior == "PlcElevator"))
    {
        if (project.OpcNamespace != 3 || string.IsNullOrWhiteSpace(d.ReadNode) || string.IsNullOrWhiteSpace(d.WriteNode)
            || ProtocolCatalog.Current.Find(d.Protocol) == null)
            throw new InvalidDataException($"PlcElevator {d.Id} does not have the expected RCS namespace, protocol or configured OPC nodes.");
        var addr = Endpoint(d.Endpoint, true);
        if (!lanes.Any(g => g.Key == addr.Port))
            throw new InvalidDataException($"PlcElevator {d.Id} is on OPC port {addr.Port} but no PlcConveyor shares that port; hang it on the conveyor OPC server.");
        if (!d.Params.Any(p => p.Key.StartsWith("conveyor", StringComparison.OrdinalIgnoreCase) && int.TryParse(p.Value?.ToString(), out _)))
            throw new InvalidDataException($"PlcElevator {d.Id} has no conveyor{{layer}} target mapping.");
    }
    var occupied = new HashSet<int>();
    var cars = devices.Where(d => d.Behavior == "GalaxisShuttle").Select(d =>
    {
        if (ProtocolCatalog.Current.Find(d.Protocol) == null || !byte.TryParse(d.Params?["tcpNo"]?.ToString() ?? d.Id.ToString(CultureInfo.InvariantCulture), out var wire) ||
            !project.Start.TryGetValue(d.Id, out var cellCode) || !occupied.Add(cellCode) || !project.Map.TryGetCell(cellCode, 0, out var cell))
            throw new InvalidDataException($"Galaxis {d.Id} needs a real protocol, wire address, and unique starting cell from the selected project.");
        return new Car(d, Endpoint(d.Endpoint, false), wire, $"{cell.Tier}-{cell.Row}-{cell.Bay}");
    }).ToArray();
    var (stock, loadedCount) = PrepareShelfStock(project, settings, cars.Length != 0);
    return new Plan(project, cars, lanes, opcDevices, formalScope, stock, loadedCount);
}

static (GalaxisShelfStock Stock, int Count) PrepareShelfStock(SimProject project, JsonNode settings, bool hasGalaxis)
{
    var stock = new GalaxisShelfStock();
    if (!hasGalaxis) return (stock, 0);

    // Same source and occupied value used by the RCS kernel's SiteMapRepository.
    List<Dictionary<string, object>> occupied;
    try
    {
        occupied = RcsDatabase.FromAppsettings(project.AppsettingsPath)
            .Select("SELECT cell_code, f_x, f_y, f_z FROM WCS_CELL WHERE cell_status = 1");
    }
    catch (Exception ex)
    {
        throw new InvalidDataException("Galaxis shelf inventory could not be read from the local RCS database; no simulator endpoint was started.", ex);
    }

    var wire = settings?["Kernel"]?["Galaxis"];
    var swap = wire?["SwapXY"] is { } swapValue && bool.Parse(swapValue.ToString());
    int Offset(string key) => wire?[key] is { } offset
        ? int.Parse(offset.ToString(), CultureInfo.InvariantCulture) : 0;
    var ox = Offset("OffsetX");
    var oy = Offset("OffsetY");
    var oz = Offset("OffsetZ");
    int count = 0;
    foreach (var row in occupied)
    {
        var code = row["cell_code"]?.ToString()?.Trim();
        if (string.IsNullOrEmpty(code) || !project.Map.TryGetCell(code, out var cell)) continue;
        if (row["f_x"] is null || row["f_y"] is null || row["f_z"] is null)
            throw new InvalidDataException($"Occupied Galaxis shelf {code} has incomplete RCS coordinates.");
        var x = Convert.ToInt32(row["f_x"], CultureInfo.InvariantCulture);
        var y = Convert.ToInt32(row["f_y"], CultureInfo.InvariantCulture);
        var z = Convert.ToInt32(row["f_z"], CultureInfo.InvariantCulture);
        if (x != cell.Bay || y != cell.Row || z != cell.Tier)
            throw new InvalidDataException($"Occupied Galaxis shelf {code} does not match the project layout coordinates.");
        // Mirrors Kernel:Galaxis / GalaxisWireMap.ToCar; stock keys are vehicle coordinates.
        var point = checked(((swap ? y : x) + ox, (swap ? x : y) + oy, z + oz));
        if (stock.TryPut(point)) count++;
    }
    return (stock, count);
}

static int[] ReadFormalConveyorScope(JsonNode settings)
{
    var section = settings?["Simulation"]?["Conveyors"];
    if (!ReadFlag(section, "UseStandardConnection")) return null;
    if (ReadFlag(section, "Enabled") || ReadFlag(section, "OrdersEnabled"))
        throw new InvalidDataException("Select the formal WCS conveyor connection or the temporary validation transport, not both.");
    var rawIds = section["DeviceIds"]?.ToString();
    if (string.IsNullOrWhiteSpace(rawIds))
        throw new InvalidDataException("The formal WCS conveyor connection requires a nonempty explicit DeviceIds list.");
    var values = rawIds.Split(',', StringSplitOptions.TrimEntries);
    var ids = new HashSet<int>();
    foreach (var value in values)
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0 || !ids.Add(id))
            throw new InvalidDataException("The formal WCS conveyor DeviceIds list must contain distinct positive numeric IDs.");
    return ids.Order().ToArray();
}

static bool ReadFlag(JsonNode section, string key)
{
    var node = section?[key];
    if (node == null) return false;
    if (bool.TryParse(node.ToString(), out var enabled)) return enabled;
    throw new InvalidDataException($"RCS Simulation:Conveyors:{key} must be a boolean.");
}

static void VerifyFormalConveyorScope(Plan[] plans)
{
    var formal = plans.Where(x => x.FormalConveyorScope != null).ToArray();
    if (formal.Length == 0) return;
    var appsettings = formal[0].Project.AppsettingsPath;
    if (formal.Length != plans.Length || plans.Any(x => x.Project.AppsettingsPath != appsettings))
        throw new InvalidDataException("All supplied profiles in a formal WCS simulator session must use the same RCS appsettings file.");
    var expected = formal[0].FormalConveyorScope;
    if (formal.Any(x => !expected.SequenceEqual(x.FormalConveyorScope)))
        throw new InvalidDataException("The RCS conveyor scope changed while the profiles were being loaded. Run the check again.");
    var actual = plans.SelectMany(p => p.Belts.SelectMany(b => b.Select(d => d.Id))).Order().ToArray();
    if (!expected.SequenceEqual(actual))
        throw new InvalidDataException($"The formal WCS conveyor scope and database-backed simulator selection differ: {expected.Except(actual).Count()} missing, {actual.Except(expected).Count()} outside scope. No device was started.");
    Console.WriteLine($"Formal WCS conveyor scope: {actual.Length} devices match this RCS appsettings file.");
}

static bool LocalDatabase(string connection)
{
    var parsed = new DbConnectionStringBuilder { ConnectionString = connection };
    foreach (var key in new[] { "Server", "Data Source", "Host", "Addr", "Address", "Network Address" })
        if (parsed.TryGetValue(key, out var entry))
        {
            var host = Convert.ToString(entry).Trim();
            if (host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) host = host[4..];
            var sql = host.Split(',');
            return sql.Length <= 2 && (sql.Length == 1 || ushort.TryParse(sql[1], out _)) && Loopback(sql[0].Trim());
        }
    return false;
}

static bool Loopback(string host) => host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
    (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));

static Uri Endpoint(string endpoint, bool opc)
{
    if (string.IsNullOrWhiteSpace(endpoint)) throw new InvalidDataException("A configured device has no transport endpoint.");
    var scheme = opc ? "opc.tcp" : "tcp";
    if (!endpoint.Contains("://", StringComparison.Ordinal)) endpoint = $"{scheme}://{endpoint}";
    if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var link) || link.Scheme != scheme || !Loopback(link.Host) ||
        link.Port is < 1 or > 65535 || !string.IsNullOrEmpty(link.UserInfo) || link.AbsolutePath is not ("" or "/") ||
        !string.IsNullOrEmpty(link.Query) || !string.IsNullOrEmpty(link.Fragment))
        throw new InvalidDataException($"The {scheme} endpoint must be an explicit loopback address and port. No device was started.");
    return link;
}

static void StartGalaxis(SimProject project, Car c, GalaxisShelfStock stock, Stack<Action> stops)
{
    var p = project.ParamsOf("GalaxisShuttle");
    var mm = Math.Clamp(Number(p, "mmPerCell", 1000), 1, 60000);
    var speed = Math.Clamp(Number(p, "speedMmPerSec", 1000), 50, 10000);
    var step = p?["speedMmPerSec"] == null ? 1000 : (int)Math.Round(mm * 1000.0 / speed);
    var beat = Math.Clamp(Number(p, "heartbeatMs", 500), 100, 10000);
    var device = new GalaxisShuttle(c.Device.Id, Log)
    {
        ShelfStock = stock,
        StepMs = Math.Clamp(Number(p, "stepMs", step), 10, 60000),
        ActionMs = Math.Clamp(Number(p, "actionMs", Number(p, "workMs", 1500)), 0, 60000),
        AcceptHoldMs = Math.Max(beat * 2, 600), MmPerCell = mm,
        RecoverToleranceMm = Math.Clamp(Number(p, "recoverToleranceMm", 100), 0, 60000)
    };
    // When conveyors share this process/world, station cells (cell.device) put/take on PlcConveyor instead of plain shelf stock.
    if (project.World != null && project.Map != null)
    {
        device.TryStationPut = cell =>
        {
            // Galaxis SwapXY car cell: X=row, Y=bay, Z=tier → map (tier,bay,row)
            if (!project.Map.TryGetCell(cell.Z, cell.Y, cell.X, out var mapCell) || mapCell.Device is not int portId)
                return false;
            var handle = project.World.Find(portId);
            if (handle == null || handle.Kind != DeviceKind.Conveyor) return false;
            bool ok = false;
            handle.Mutate(b =>
            {
                if (b is not PlcConveyor belt || !belt.CanTake(DeviceKind.Car)) return;
                belt.TakeCargo(new Cargo { Destination = portId, Instruction = 1, Action = 1 }, DeviceKind.Car, afterTransfer: false);
                stock.Clear(cell);
                ok = true;
            });
            return ok;
        };
        device.TryStationTake = cell =>
        {
            if (!project.Map.TryGetCell(cell.Z, cell.Y, cell.X, out var mapCell) || mapCell.Device is not int portId)
                return null;
            var handle = project.World.Find(portId);
            if (handle == null || handle.Kind != DeviceKind.Conveyor) return null;
            bool? took = null;
            handle.Mutate(b =>
            {
                if (b is not PlcConveyor belt) return;
                if (!belt.CanGive(DeviceKind.Car)) { took = false; return; }
                belt.GiveCargo(DeviceKind.Car);
                stock.Clear(cell);
                took = true;
            });
            return took;
        };
    }
    if (!device.TrySetPosition(c.Cell)) throw new InvalidDataException($"Galaxis {c.Device.Id} rejected its configured starting cell.");
    var host = new TcpDeviceHost<GalaxisShuttle>(c.Device.Id, ProtocolCatalog.Current.Find(c.Device.Protocol),
        device, c.Link.DnsSafeHost, c.Link.Port, SimClock.Shared, Log, project.Name, c.Wire)
    { HeartbeatMs = beat, LostTimeoutMs = Math.Clamp(Number(p, "lostTimeoutMs", 3000), 500, 600000), World = project.World };
    stops.Push(host.Dispose);
    host.Start();
    project.World?.Register(host);
    stops.Push(() => project.World?.Unregister(c.Device.Id));
}

static async Task StartOpc(SimProject p, IGrouping<int, ProjectDevice> port, Stack<Action> stops)
{
    var devices = port.Where(d => d.Behavior == "PlcConveyor").Select(d =>
    {
        int next = 0;
        if (d.Params.TryGetPropertyValue("next", out var nextNode) && int.TryParse(nextNode?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fromParams))
            next = fromParams;
        else if (p.Routes != null && !p.Routes.IsEmpty)
        {
            // Prefer a unique outbound neighbor from conveyorRoutes when params.next is absent.
            var outs = p.Routes.Neighbors(d.Id).Select(n => n.After).Where(a => a != 0).Distinct().ToArray();
            if (outs.Length == 1) next = outs[0];
        }
        return new PlcConveyor
        {
            DeviceId = d.Id, Server = d.Server, ReadTag = d.Params["readTag"].GetValue<string>(), WriteTag = d.Params["writeTag"].GetValue<string>(),
            NodeTemplate = d.NodeTemplate ?? Kean.Tools.RgvSimulatorGui.Transport.OpcNodeName.Legacy,
            Table = ProtocolCatalog.Current.Find(d.Protocol),
            Next = next,
            Project = p.Name,
            RunMs = Math.Clamp(Number(p.ParamsOf("PlcConveyor"), "runMs", 1500), 250, 60000),
            TakeAwayMs = Number(p.ParamsOf("PlcConveyor")?["takeAwayMs"] as System.Text.Json.Nodes.JsonObject, d.Id.ToString(), 0)
        };
    }).ToList();
    // Scanners / safety doors are passive raw frames on the same OPC server.  The GUI already
    // carries them; the headless host must expose them too so scanner->Apply can be tested.
    var passives = p.Devices
        .Where(d => d.Behavior == "Passive" && Endpoint(d.Endpoint, true).Port == port.Key)
        .Where(d => !string.IsNullOrWhiteSpace(d.Params?["readTag"]?.ToString()))
        .GroupBy(d => (d.Server, ReadTag: d.Params["readTag"].ToString(), d.NodeTemplate))
        .Select(g => new PassiveHost(
            p.Name,
            g.Key.Server,
            g.Key.ReadTag,
            g.Select(d => (d.Id, d.Params["writeTag"]?.ToString())).ToList(),
            Log,
            g.Key.NodeTemplate))
        .ToList();
    // Standard 16-byte RGVs that share this OPC port (same S7 connection_1) hang as extra nodes on the conveyor server.
    var rgvDevices = p.Devices.Where(d => d.Behavior == "PlcRgv" && Endpoint(d.Endpoint, true).Port == port.Key).ToArray();
    var rgvHosts = new List<OpcDeviceHost<PlcRgv>>();
    foreach (var d in rgvDevices)
    {
        var table = ProtocolCatalog.Current.Find(d.Protocol) ?? throw new InvalidDataException($"PlcRgv {d.Id} protocol missing.");
        var behavior = new PlcRgv
        {
            DeviceId = d.Id,
            Table = table,
            Project = p.Name,
            RunMs = Math.Clamp(Number(p.ParamsOf("PlcRgv"), "runMs", 800), 50, 60000),
            Log = Log,
            World = p.World
        };
        var host = new OpcDeviceHost<PlcRgv>(d.Id, table, behavior,
            d.Server, d.Params["readTag"].GetValue<string>(), d.Params["writeTag"].GetValue<string>(),
            SimClock.Shared, Log, p.Name, d.NodeTemplate)
        { World = p.World };
        rgvHosts.Add(host);
        stops.Push(host.Dispose);
        p.World?.Register(host);
        stops.Push(() => p.World?.Unregister(d.Id));
    }
    // 同一 OPC 端口上的标准提升机：读 DB2 整块，写 DB1 的 16 个单字节节点。
    var elevatorHosts = ElevatorHosts.Build(p, p.Devices.Where(d => d.Behavior == "PlcElevator" && Endpoint(d.Endpoint, true).Port == port.Key), Log, SimClock.Shared);
    foreach (var host in elevatorHosts)
    {
        stops.Push(host.Dispose);
        p.World?.Register(host);
        stops.Push(() => p.World?.Unregister(host.Device));
    }
    var shuttleParams = p.ParamsOf("SingleShuttle");
    var stationMap = SingleShuttle.ParseStations(shuttleParams);
    var shuttleHosts = port.Where(d => d.Behavior == "SingleShuttle").Select(d =>
    {
        var shuttle = new SingleShuttle(d.Id, Log, stationMap)
        {
            World = p.World,
            SpeedMmPerSec = Math.Clamp(Number(shuttleParams, "speedMmPerSec", 1500), 10, 50000),
            ForkMs = Math.Clamp(Number(shuttleParams, "forkMs", 1500), 0, 60000),
            AcceptHoldMs = Math.Clamp(Number(shuttleParams, "acceptHoldMs", 250), 0, 10000),
            ReportStepMm = Math.Clamp(Number(shuttleParams, "reportStepMm", 50), 1, 10000)
        };
        if (int.TryParse(d.Params?["park"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int park) && park > 0)
            shuttle.TrySetStation(park);
        var host = new OpcDeviceHost<SingleShuttle>(d.Id, ProtocolCatalog.Current.Find(d.Protocol) ?? ProtocolCatalog.Current.SingleShuttle,
            shuttle, d.Server, d.Params["readTag"].GetValue<string>(), d.Params["writeTag"].GetValue<string>(),
            SimClock.Shared, Log, p.Name, d.NodeTemplate) { World = p.World };
        return host;
    }).ToList();
    var extra = rgvHosts.Select(h => h.Endpoint)
        .Concat(elevatorHosts.SelectMany(h => h.Endpoints))
        .Concat(shuttleHosts.Select(h => h.Endpoint))
        .Concat(passives.SelectMany(h => h.Endpoints))
        .ToList();
    var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    if (string.IsNullOrWhiteSpace(data)) throw new InvalidDataException("No per-user data directory is available for OPC certificates.");
    var pki = Path.Combine(data, "RgvSimulator", "opc", port.Key.ToString(CultureInfo.InvariantCulture));
    Directory.CreateDirectory(pki);
    var config = ConveyorOpcServer.BuildConfiguration(port.Key, pki);
    var security = config.SecurityConfiguration;
    security.ApplicationCertificate.StorePath = Path.Combine(pki, "own");
    security.TrustedIssuerCertificates.StorePath = Path.Combine(pki, "issuers");
    security.TrustedPeerCertificates.StorePath = Path.Combine(pki, "trusted");
    security.RejectedCertificateStore.StorePath = Path.Combine(pki, "rejected");
    var instance = new ApplicationInstance { ApplicationName = config.ApplicationName, ApplicationType = Opc.Ua.ApplicationType.Server, ApplicationConfiguration = config };
    await config.Validate(Opc.Ua.ApplicationType.Server);
    if (!await instance.CheckApplicationInstanceCertificate(false, 2048) || config.ApplicationUri != ConveyorOpcServer.ApplicationUriValue)
        throw new InvalidDataException("The local simulator OPC certificate could not be validated. Check its per-user certificate directory.");
    var server = new ConveyorOpcServer(devices, extra);
    stops.Push(server.Dispose);
    server.Start(config);
    stops.Push(server.Stop);
    if (server.NodeManager?.ConveyorNamespaceIndex != p.OpcNamespace)
        throw new InvalidDataException("The local OPC server namespace does not match the RCS project.");
    var line = new ConveyorLine(devices, d => server.NodeManager.PushReadValue(d), SimClock.Shared, p.World, Log);
    stops.Push(line.Dispose);
    server.NodeManager.CommandReceived += (d, frame) =>
    {
        if (frame == null || frame.Length == 0) return;
        var table = d.Table.Command;
        var fields = table.Decode(frame);
        if (fields.Int("header") == 2 || (fields.Int("header") == 1 && frame.Length >= table.FrameBytes - 2))
            line.Update(d, () => d.OnWrite(fields));
    };
    foreach (var d in devices) server.NodeManager.PushReadValue(d);
    line.Start();
    foreach (var host in rgvHosts)
    {
        host.Attach(server.NodeManager);
        Log($"PlcRgv {host.Device} attached on OPC port {port.Key} ({host.ReadNodeId})");
    }
    foreach (var host in elevatorHosts)
    {
        host.Attach(server.NodeManager);
        Log($"PlcElevator {host.Device} attached on OPC port {port.Key} ({host.ReadNodeId}, {host.WriteEndpoints.Count} byte nodes)");
    }
    foreach (var host in shuttleHosts)
    {
        stops.Push(() => { host.World?.Unregister(host.Device); host.Dispose(); });
        host.Attach(server.NodeManager);
        p.World?.Register(host);
    }
    foreach (var passive in passives)
    {
        passive.World = p.World;
        passive.Attach(server.NodeManager);
        p.World?.Register(passive);
        stops.Push(() => { p.World?.Unregister(passive.Device); passive.Dispose(); });
    }
    // Optional loopback control port: SIM_CONTROL_PORT=9310 enables cargo inject for headless conveyor verification.
    if (int.TryParse(Environment.GetEnvironmentVariable("SIM_CONTROL_PORT"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var controlPort)
        && controlPort is >= 1 and <= 65535)
    {
        var control = new ControlServer(controlPort, async req =>
        {
            var op = req["op"]?.ToString();
            if (op == "ping") return null;
            if (op == "rules")
            {
                var engine = p.World?.Engine;
                if (engine == null) return "DATA:no world";
                var insts = engine.Instances;
                return "DATA:" +
                    $"events={engine.PendingEventCount};instances={engine.RunningInstanceCount};reservations={engine.ReservationCount};" +
                    string.Join(" | ", insts.Select(i => $"{i.Id}:{i.Rule}@{i.Device}:{i.Step}:{i.Waiting}"));
            }
            if (op == "clear-rules")
            {
                var engine = p.World?.Engine;
                return "DATA:" + (engine == null ? "no world" : engine.ClearPending());
            }
            if (op is "scanner" or "scannerstatus")
            {
                if (!int.TryParse(req["device"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var scannerId))
                    return "device required";
                var passive = passives.FirstOrDefault(h => h.Members.Any(m => m.Id == scannerId));
                if (passive == null) return $"passive device {scannerId} not on this OPC port";
                if (op == "scanner")
                {
                    var barcode = req["barcode"]?.ToString() ?? "";
                    var flag = int.TryParse(req["flag"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var f)
                        ? f : (barcode.Length > 0 ? 1 : 0);
                    var text = Encoding.ASCII.GetBytes(barcode);
                    passive.Update(b =>
                    {
                        Array.Clear(b.Data, 0, b.Data.Length);
                        b.Data[0] = (byte)Math.Clamp(flag, 0, 255);
                        Array.Copy(text, 0, b.Data, 6, Math.Min(text.Length, b.Data.Length - 6));
                    });
                    return null;
                }
                string snapshot = null;
                passive.Read(b => snapshot = $"flag={b.Data[0]};barcode={Encoding.ASCII.GetString(b.Data, 6, Math.Min(21, b.Data.Length - 6)).TrimEnd('\0', ' ')}");
                return "DATA:" + snapshot;
            }
            if (op == "status")
            {
                if (!int.TryParse(req["device"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var statusId))
                    return "device required";
                var statusDev = devices.FirstOrDefault(d => d.DeviceId == statusId);
                if (statusDev == null) return $"conveyor {statusId} not on this OPC port";
                string snapshot = line.Read(() =>
                    $"state={statusDev.State};cargo={statusDev.HasCargo};dest={statusDev.Destination};instr={statusDev.Instruction};note={statusDev.Note};next={statusDev.Next};waiting={statusDev.WaitingForCargo};transfer={statusDev.InTransfer};reserved={statusDev.Reserved};waitDown={statusDev.WaitingDownstream};runLeft={statusDev.RunLeftMs}");
                // ControlServer only returns ok/error; encode snapshot in error channel with prefix DATA:
                return "DATA:" + snapshot;
            }
            if (op is not ("inject" or "ack" or "command" or "reset"))
                return $"unknown op {op}";
            if (!int.TryParse(req["device"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                return "device required";
            var target = devices.FirstOrDefault(d => d.DeviceId == id);
            if (target == null) return $"conveyor {id} not on this OPC port";
            if (op == "inject")
            {
                var cargoText = req["cargo"]?.ToString();
                bool cargo = string.IsNullOrEmpty(cargoText) || cargoText is "1" or "true" or "True";
                int dest = int.TryParse(req["destination"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var dst) ? dst : id;
                int instr = int.TryParse(req["instruction"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 1;
                line.Update(target, () =>
                {
                    target.HasCargo = cargo;
                    target.Destination = dest;
                    target.Instruction = (ushort)Math.Clamp(instr, 0, 65535);
                    target.Action = 1;
                    target.State = 0;
                    target.WaitingDownstream = false;
                    target.Note = null;
                });
                return null;
            }
            if (op == "reset")
            {
                // Test-only: clear a finished conveyor completely (including the private
                // "waiting for cargo" flag) before the next WMS order reuses it.
                line.Update(target, () => target.ResetLineToIdle());
                return null;
            }
            if (op == "ack")
            {
                bool ok = false;
                line.Update(target, () => ok = target.Ack());
                return ok ? null : "not in completed state";
            }
            int type = int.TryParse(req["type"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : 1;
            int number = int.TryParse(req["number"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var num) ? num : 1;
            int destination = int.TryParse(req["destination"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var destinationId) ? destinationId : target.DeviceId;
            string reason = null;
            line.Update(target, () => reason = target.Start(type, number, destination));
            return reason;
        });
        control.Start();
        stops.Push(control.Dispose);
        Log($"Conveyor control listening on 127.0.0.1:{controlPort}");
    }
}

static int Number(JsonObject root, string field, int fallback) =>
    int.TryParse(root?[field]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;

sealed record Car(ProjectDevice Device, Uri Link, byte Wire, string Cell);
sealed record Plan(SimProject Project, Car[] Cars, IGrouping<int, ProjectDevice>[] Belts, IGrouping<int, ProjectDevice>[] OpcPorts, int[] FormalConveyorScope, GalaxisShelfStock ShelfStock, int LoadedShelfCount);

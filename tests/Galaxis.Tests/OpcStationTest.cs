using System.Net;
using System.Net.Sockets;
using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.Transport;
using Kean.Tools.RgvSimulatorGui.World;
using Kean.Tools.RgvSimulatorGui.World.Factories;
using Opc.Ua;
using Opc.Ua.Client;

/// <summary>真起一台 OPC 服务器（本机空闲端口），用 OPC 客户端读写：输送线、穿梭车、扫码器挂在同一台 PLC 上</summary>
internal static class OpcStationTest
{
    private const string Plc = "S7 connection_1";

    public static async Task RunAsync()
    {
        string pki = Path.Combine(Path.GetTempPath(), "rgv-sim-test-pki");
        var world = new SimWorld(null, null, null, null);
        var context = new DeviceContext(null, SimClock.Shared, _ => { }, null);
        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var fleet = new DeviceFleet(SimClock.Shared, logs.Enqueue, _ => pki);

        // 12001、12002 共用一个写标签；扫码器读写同一个标签
        var line = new ConveyorLine(new[]
        {
            Belt(12001, "DB2.0,b,10", "DB1.0,b,10"), Belt(12002, "DB2.10,b,10", "DB1.0,b,10"), Belt(12003, "DB2.20,b,10", null)
        }, SimClock.Shared, world, logs.Enqueue);
        var shuttle = SingleShuttleFactory.Create(context, 11001, new OpcAddress(Plc, "DB2.100,b,16", "DB1.100,b,16"), new SingleShuttleOptions(), park: 12010);
        var scanner = new PassiveHost(null, Plc, "DB2.200,b,30", new[] { (13001, "DB2.200,b,30") }, null);
        var station = await fleet.StartAsync(OpcServerIdentities.Conveyor, null, manual: true, FreePort(), new IOpcHost[] { line, shuttle, scanner });
        Check(station != null, "服务器应能起来：" + string.Join(" | ", logs));
        Check(station.Namespace == 3, $"命名空间应落在 3，实际 {station.Namespace}");
        Check(fleet.Of<ConveyorLine>().Single().Host == line && fleet.Of<PassiveHost>().Count() == 1, "按种类能取到设备");

        using (var session = await ConnectAsync(station.Endpoint, pki))
        {
            Check(Read(session, "DB2.100,b,16").Length == 16 && Read(session, "DB2.200,b,30").Length == 30, "各设备的读节点长度跟读标签走");

            line.Update(line.Devices[0], () => line.Devices[0].HasCargo = true);
            line.Update(line.Devices[1], () => line.Devices[1].HasCargo = true);
            var command = ProtocolCatalog.Current.PlcConveyor.Command.Encode(new Fields { ["header"] = 1L, ["type"] = 1L, ["number"] = 9L, ["destination"] = 12001L });
            Write(session, "DB1.0,b,10", command);
            await Until(() => Read(session, "DB2.0,b,10")[1] == 2, "12001 应报完成");
            Check(line.Read(() => line.Devices[1].Instruction) == 9 || logs.Any(l => l.Contains("12002")), "共用写标签的另一节也应收到命令");

            Write(session, "DB1.0,b,10", ProtocolCatalog.Current.PlcConveyor.Command.Encode(new Fields { ["header"] = 2L }));
            await Until(() => Read(session, "DB2.0,b,10")[1] == 0, "应答后应回空闲");
            await Until(() => Read(session, "DB1.0,b,10").All(b => b == 0), "应答后写区应清零");

            Write(session, "DB1.100,b,16", SingleShuttle.BuildCommandFrame(ProtocolCatalog.Current.SingleShuttle, 1, 7, 5, 12004));
            await Until(() => Read(session, "DB2.100,b,16")[1] == 1, "穿梭车应开始执行");

            Write(session, "DB2.200,b,30", new byte[] { 2 });
            await Until(() => Read(session, "DB2.200,b,30")[0] == 2, "扫码器读写同一个标签，应能写进去");
        }
        fleet.StopAll();
        Check(!fleet.Any && world.Find(12001) == null, "停掉后设备应注销");
        Console.WriteLine("OPC 服务器：多种设备共用一台、共用写标签、扫码器同标签读写、应答清写区 OK");
    }

    private static PlcConveyor Belt(int id, string read, string write) => new()
    {
        DeviceId = id, Server = Plc, ReadTag = read, WriteTag = write, RunMs = 200, Table = ProtocolCatalog.Current.PlcConveyor
    };

    private static async Task<ISession> ConnectAsync(string endpoint, string pki)
    {
        var config = new ApplicationConfiguration
        {
            ApplicationName = "RgvSimTestClient",
            ApplicationUri = "urn:kean:sim:test:client",
            ApplicationType = ApplicationType.Client,
            SecurityConfiguration = new SecurityConfiguration
            {
                ApplicationCertificate = new CertificateIdentifier { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(pki, "client"), SubjectName = "CN=RgvSimTestClient" },
                TrustedIssuerCertificates = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(pki, "issuers") },
                TrustedPeerCertificates = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(pki, "trusted") },
                RejectedCertificateStore = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(pki, "rejected") },
                AutoAcceptUntrustedCertificates = true
            },
            TransportQuotas = new TransportQuotas { OperationTimeout = 15000 },
            ClientConfiguration = new ClientConfiguration()
        };
        await config.Validate(ApplicationType.Client);
        config.CertificateValidator.CertificateValidation += (_, args) => args.Accept = true;
        var description = CoreClientUtils.SelectEndpoint(config, endpoint, useSecurity: false);
        return await Session.Create(config, new ConfiguredEndpoint(null, description, EndpointConfiguration.Create(config)), false, "test", 60000, null, null);
    }

    private static NodeId Node(string tag) => new($"{Plc}.{tag}", 3);

    private static byte[] Read(ISession session, string tag) => (byte[])session.ReadValue(Node(tag)).Value;

    private static void Write(ISession session, string tag, byte[] frame)
    {
        session.Write(null, new WriteValueCollection
        {
            new WriteValue { NodeId = Node(tag), AttributeId = Attributes.Value, Value = new DataValue(new Variant(frame)) }
        }, out var results, out _);
        Check(StatusCode.IsGood(results[0]), $"写 {tag} 失败：{results[0]}");
    }

    private static async Task Until(Func<bool> done, string what)
    {
        for (int i = 0; i < 100; i++)
        {
            if (done()) return;
            await Task.Delay(50);
        }
        throw new Exception("OPC 检查没等到：" + what);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("OPC 检查未通过：" + message);
    }
}

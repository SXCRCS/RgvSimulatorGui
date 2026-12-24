using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Protocol;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace Kean.Tools.RgvSimulatorGui.World.Factories
{
    /// <summary>单工位穿梭车的仿真参数（project.json 的 params.SingleShuttle / 界面参数框）</summary>
    internal sealed record SingleShuttleOptions(int SpeedMmPerSec = 1500, int ForkMs = 1500, int ReportStepMm = 50, int AcceptHoldMs = 250)
    {
        public Dictionary<int, uint> Stations { get; init; }

        public static SingleShuttleOptions From(JsonObject parameters) => new(
            parameters.Int("speedMmPerSec", 1500, 10, 50000),
            parameters.Int("forkMs", 1500, 0, 60000),
            parameters.Int("reportStepMm", 50, 1, 10000),
            parameters.Int("acceptHoldMs", 250, 0, 10000)) { Stations = SingleShuttle.ParseStations(parameters) };
    }

    /// <summary>单工位穿梭车（16 字节，DB1 下行 / DB2 上行）</summary>
    internal static class SingleShuttleFactory
    {
        /// <summary>初始位置：params.SingleShuttle.initialPositions[设备号]（坐标）优先，其次设备参数 park（站台号），都没有用行为类缺省</summary>
        public static OpcDeviceHost<SingleShuttle> Create(DeviceContext context, ProjectDevice device)
        {
            var parameters = context.Project.ParamsOf("SingleShuttle");
            var host = Create(context, device.Id, OpcAddress.Of(device), SingleShuttleOptions.From(parameters), device.Params.Int("park", 0),
                device.Table(ProtocolCatalog.Current.SingleShuttle));
            int initial = (parameters?["initialPositions"] as JsonObject).Int(device.Id.ToString(), 0);
            if (initial > 0)
            {
                host.Update(s => s.SetPosition((uint)initial));
            }
            return host;
        }

        public static OpcDeviceHost<SingleShuttle> Create(DeviceContext context, int device, OpcAddress address, SingleShuttleOptions options,
            int park, ProtocolTable table = null)
        {
            var behavior = new SingleShuttle(device, context.Log, options.Stations)
            {
                World = context.World,
                SpeedMmPerSec = options.SpeedMmPerSec,
                ForkMs = options.ForkMs,
                ReportStepMm = options.ReportStepMm,
                AcceptHoldMs = options.AcceptHoldMs
            };
            behavior.TrySetStation(park);
            return new OpcDeviceHost<SingleShuttle>(device, table ?? ProtocolCatalog.Current.SingleShuttle, behavior,
                address.Server, address.ReadTag, address.WriteTag, context.Clock, context.Log, context.TraceProject, address.NodeTemplate) { World = context.World };
        }
    }
}

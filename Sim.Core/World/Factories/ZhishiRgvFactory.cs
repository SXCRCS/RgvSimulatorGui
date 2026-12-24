using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Protocol;
using System.IO;
using System.Text.Json.Nodes;

namespace Kean.Tools.RgvSimulatorGui.World.Factories
{
    /// <summary>智世四向车的仿真参数（project.json 的 params.ZhishiRgv / 界面参数框）</summary>
    internal sealed record ZhishiRgvOptions(int StepMs = 1000, int WorkMs = 1500, int BusyHoldMs = 600)
    {
        public static ZhishiRgvOptions From(JsonObject parameters) => new(
            parameters.Int("stepMs", 1000, 10, 60000),
            parameters.Int("workMs", 1500, 0, 60000),
            parameters.Int("busyHoldMs", 600));
    }

    /// <summary>智世四向车（Modbus）</summary>
    internal static class ZhishiRgvFactory
    {
        public static ModbusDeviceHost<ZhishiRgv> Create(DeviceContext context, ProjectDevice device, ModbusAddress address, Cell start) =>
            Create(context, device.Id, address, ZhishiRgvOptions.From(context.Project.ParamsOf("ZhishiRgv")), start.Code,
                device.Table(ProtocolCatalog.Current.ZhishiRgv));

        /// <param name="location">初始码值，必须在货位地图上</param>
        public static ModbusDeviceHost<ZhishiRgv> Create(DeviceContext context, int device, ModbusAddress address, ZhishiRgvOptions options, int location,
            ProtocolTable table = null)
        {
            if (context.Map?.TryLocate(location, 0, out _) != true)
            {
                throw new InvalidDataException($"初始码值 {location} 不在货位地图上");
            }
            table ??= ProtocolCatalog.Current.ZhishiRgv;
            var behavior = new ZhishiRgv(device, context.Map, context.Log)
            {
                StepMs = options.StepMs,
                WorkMs = options.WorkMs,
                BusyHoldMs = options.BusyHoldMs
            };
            behavior.SetLocation(location);
            // yzc 智世车：写入覆盖 update 才交给行为类受理
            return new ModbusDeviceHost<ZhishiRgv>(device, table, behavior, address.CreateSlave(device, table, context.TraceProject), "update",
                context.Clock, context.Log, context.TraceProject) { World = context.World };
        }
    }
}

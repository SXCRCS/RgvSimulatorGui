using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Protocol;
using System.Text.Json.Nodes;

namespace Kean.Tools.RgvSimulatorGui.World.Factories
{
    /// <summary>世仓四向车的仿真参数（project.json 的 params.ShicangRgv / 界面参数框）</summary>
    internal sealed record ShicangRgvOptions(int StepMs = 1000, int WorkMs = 1500, int AcceptHoldMs = 300, int BufferHoldMs = 500)
    {
        public static ShicangRgvOptions From(JsonObject parameters) => new(
            parameters.Int("stepMs", 1000, 50, 60000),
            parameters.Int("workMs", 1500, 0, 60000),
            parameters.Int("acceptHoldMs", 300),
            parameters.Int("bufferHoldMs", 500));
    }

    /// <summary>世仓四向车（OPC，DB552 / DB553）</summary>
    internal static class ShicangRgvFactory
    {
        public static OpcDeviceHost<ShicangRgv> Create(DeviceContext context, ProjectDevice device, Cell start) =>
            Create(context, device.Id, OpcAddress.Of(device), ShicangRgvOptions.From(context.Project.ParamsOf("ShicangRgv")),
                (start.Tier, start.Bay, start.Row), device.Table(ProtocolCatalog.Current.ShicangRgv));

        public static OpcDeviceHost<ShicangRgv> Create(DeviceContext context, int device, OpcAddress address, ShicangRgvOptions options,
            (int Tier, int Bay, int Row) start, ProtocolTable table = null)
        {
            var behavior = new ShicangRgv(device, context.Log, context.Map)
            {
                StepMs = options.StepMs,
                WorkMs = options.WorkMs,
                AcceptHoldMs = options.AcceptHoldMs,
                BufferHoldMs = options.BufferHoldMs
            };
            behavior.SetPosition(start.Tier, start.Bay, start.Row);
            return new OpcDeviceHost<ShicangRgv>(device, table ?? ProtocolCatalog.Current.ShicangRgv, behavior,
                address.Server, address.ReadTag, address.WriteTag, context.Clock, context.Log, context.TraceProject, address.NodeTemplate) { World = context.World };
        }
    }
}

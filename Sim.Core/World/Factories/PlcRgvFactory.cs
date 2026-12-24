using Kean.Tools.RgvSimulatorGui.Behaviors;

namespace Kean.Tools.RgvSimulatorGui.World.Factories
{
    /// <summary>16 字节标准 RGV</summary>
    internal static class PlcRgvFactory
    {
        public static OpcDeviceHost<PlcRgv> Create(DeviceContext context, ProjectDevice device)
        {
            var table = device.Table();
            var address = OpcAddress.Of(device);
            var behavior = new PlcRgv
            {
                DeviceId = device.Id,
                Table = table,
                Project = context.TraceProject,
                RunMs = context.Project.ParamsOf("PlcRgv").Int("runMs", 800, 50, 60000),
                Log = context.Log,
                World = context.World
            };
            return new OpcDeviceHost<PlcRgv>(device.Id, table, behavior, address.Server, address.ReadTag, address.WriteTag,
                context.Clock, context.Log, context.TraceProject, address.NodeTemplate) { World = context.World };
        }
    }
}

using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Protocol;
using System;
using System.Collections.Generic;
using System.IO;

namespace Kean.Tools.RgvSimulatorGui.World.Factories
{
    /// <summary>标准提升机：读 DB2 整块，写 DB1 单字节节点</summary>
    internal static class PlcElevatorFactory
    {
        public static OpcByteHost<PlcElevator> Create(DeviceContext context, ProjectDevice device)
        {
            var parameters = context.Project.ParamsOf("PlcElevator");
            var table = device.Table();
            var address = OpcAddress.Of(device);
            var targets = new Dictionary<int, int>();
            foreach (var (key, value) in device.Params)
            {
                if (key.StartsWith("conveyor", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(key.AsSpan("conveyor".Length), out int layer)
                    && int.TryParse(value?.ToString(), out int conveyor))
                {
                    targets[conveyor] = layer;
                }
            }
            if (targets.Count == 0)
            {
                throw new InvalidDataException("没有 conveyor{层} 参数");
            }
            var behavior = new PlcElevator(device.Id, table, context.TraceProject, targets,
                parameters.Int("layerMs", 1500, 1, 600000),
                device.Params.Int("startLayer", parameters.Int("startLayer", 1)),
                context.Log, context.World);
            return new OpcByteHost<PlcElevator>(device.Id, table, behavior, address.Server, address.ReadTag, address.WriteTag,
                context.Clock, context.Log, context.TraceProject, address.NodeTemplate) { World = context.World };
        }
    }
}

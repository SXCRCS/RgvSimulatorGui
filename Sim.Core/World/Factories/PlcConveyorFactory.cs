using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.Transport;
using System.Text.Json.Nodes;

namespace Kean.Tools.RgvSimulatorGui.World.Factories
{
    /// <summary>输送线一节的设备表数据（项目设备清单、界面参数、剪贴板导入都先变成它）</summary>
    internal sealed record ConveyorSpec(int DeviceId, OpcAddress Address, int Next = 0, int TakeAwayMs = 0, ProtocolTable Table = null);

    /// <summary>PLC 输送线（字段表 plc-conveyor-10b）</summary>
    internal static class PlcConveyorFactory
    {
        public const int DefaultRunMs = 1500, MinRunMs = 250, MaxRunMs = 60000;

        public static int RunMsOf(JsonObject parameters) => parameters.Int("runMs", DefaultRunMs, MinRunMs, MaxRunMs);

        /// <summary>
        /// 下一节只认设备参数 next；没配时怎么走由线路表（conveyorRoutes）和交互规则决定。
        /// 终点清货时间在 params.PlcConveyor.takeAwayMs 里按设备号配
        /// </summary>
        public static ConveyorSpec SpecOf(DeviceContext context, ProjectDevice device) => new(
            device.Id,
            OpcAddress.Of(device, needWrite: false),
            device.Params.Int("next", 0),
            (context.Project.ParamsOf("PlcConveyor")?["takeAwayMs"] as JsonObject).Int(device.Id.ToString(), 0),
            device.Table(ProtocolCatalog.Current.PlcConveyor));

        public static PlcConveyor Create(DeviceContext context, ConveyorSpec spec, int runMs) => new()
        {
            DeviceId = spec.DeviceId,
            Project = context.TraceProject,
            Server = spec.Address.Server,
            ReadTag = spec.Address.ReadTag,
            WriteTag = spec.Address.WriteTag,
            NodeTemplate = spec.Address.NodeTemplate ?? OpcNodeName.Legacy,
            Next = spec.Next,
            RunMs = runMs,
            TakeAwayMs = spec.TakeAwayMs,
            Table = spec.Table ?? ProtocolCatalog.Current.PlcConveyor
        };

        /// <summary>同一台 PLC 上的输送线合成一组</summary>
        public static ConveyorLine CreateLine(DeviceContext context, System.Collections.Generic.IEnumerable<ConveyorSpec> specs, int runMs) =>
            new(System.Linq.Enumerable.Select(specs, s => Create(context, s, runMs)), context.Clock, context.World, context.Log);
    }
}

using Kean.Tools.RgvSimulatorGui.Behaviors;
using System.Collections.Generic;
using System.Linq;

namespace Kean.Tools.RgvSimulatorGui.World.Factories
{
    /// <summary>被动设备（扫码器、安全门）：同一个读节点的几台合成一个宿主（几台安全门共用一个读标签）</summary>
    internal static class PassiveFactory
    {
        public static IEnumerable<PassiveHost> Create(DeviceContext context, IEnumerable<ProjectDevice> devices) =>
            devices.Where(d => !string.IsNullOrWhiteSpace((string)d.Params["readTag"]))
                .GroupBy(d => (d.Server, ReadTag: (string)d.Params["readTag"], d.NodeTemplate))
                .Select(node => new PassiveHost(context.TraceProject, node.Key.Server, node.Key.ReadTag,
                    node.Select(d => (d.Id, (string)d.Params["writeTag"])).ToList(), context.Log, node.Key.NodeTemplate) { World = context.World });
    }
}

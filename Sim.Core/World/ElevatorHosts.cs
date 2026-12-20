using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Protocol;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>按 project.json 的 Elevator 设备建标准提升机 OPC 宿主（读 DB2 整块，写 DB1 单字节节点）。</summary>
    internal static class ElevatorHosts
    {
        public static List<OpcByteHost<PlcElevator>> Build(SimProject project, IEnumerable<ProjectDevice> devices, Action<string> log, SimClock clock = null)
        {
            var hosts = new List<OpcByteHost<PlcElevator>>();
            if (project == null || devices == null)
            {
                return hosts;
            }
            var parameters = project.ParamsOf("PlcElevator");
            int layerMs = Math.Clamp(ParamInt(parameters, "layerMs", 1500), 1, 600000);
            int startLayer = ParamInt(parameters, "startLayer", 1);
            foreach (var device in devices.Where(d => d.Behavior == "PlcElevator"))
            {
                if (ProtocolCatalog.Current?.Find(device.Protocol) is not { } table)
                {
                    log?.Invoke($"[{project.Name}] 提升机 {device.Id} 的字段表「{device.Protocol}」不存在，不建");
                    continue;
                }
                string readTag = (string)device.Params["readTag"];
                string writeTag = (string)device.Params["writeTag"];
                if (string.IsNullOrWhiteSpace(readTag) || string.IsNullOrWhiteSpace(writeTag))
                {
                    log?.Invoke($"[{project.Name}] 提升机 {device.Id} 缺少 readTag / writeTag，不建");
                    continue;
                }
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
                    log?.Invoke($"[{project.Name}] 提升机 {device.Id} 没有 conveyor{{层}} 参数，不建");
                    continue;
                }
                int initialLayer = ParamInt(device.Params, "startLayer", startLayer);
                try
                {
                    var behavior = new PlcElevator(device.Id, table, project.Name, targets, layerMs, initialLayer, log, project.World);
                    var host = new OpcByteHost<PlcElevator>(device.Id, table, behavior, device.Server, readTag, writeTag,
                        clock ?? SimClock.Shared, log, project.Name, device.NodeTemplate)
                    {
                        World = project.World
                    };
                    hosts.Add(host);
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[{project.Name}] 提升机 {device.Id} 建 OPC 宿主失败：{ex.Message}");
                }
            }
            return hosts;
        }

        private static int ParamInt(JsonObject parameters, string name, int fallback)
        {
            var value = parameters?[name];
            return value is JsonValue && int.TryParse(value.ToString(), out int result) ? result : fallback;
        }
    }
}

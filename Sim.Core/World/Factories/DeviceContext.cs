using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.Transport;
using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text.Json.Nodes;

namespace Kean.Tools.RgvSimulatorGui.World.Factories
{
    /// <summary>建一台设备要的公共依赖</summary>
    /// <param name="Project">归属项目：用它的地图、交互层、参数；null = 没有项目</param>
    /// <param name="TraceProject">报文追踪文件名里的项目名；null = 不带项目名</param>
    internal sealed record DeviceContext(SimProject Project, SimClock Clock, Action<string> Log, string TraceProject)
    {
        public SimWorld World => Project?.World;

        public CellMap Map => Project?.Map;

        public static DeviceContext For(SimProject project, SimClock clock, Action<string> log) => new(project, clock, log, project?.Name);
    }

    /// <summary>一台设备在 OPC 上的地址：连接名、读标签（PLC→WCS）、写标签（WCS→PLC，可以没有）、节点名模板</summary>
    internal sealed record OpcAddress(string Server, string ReadTag, string WriteTag, string NodeTemplate = null)
    {
        public string ReadNodeId => OpcNodeName.Of(NodeTemplate, Server, ReadTag);

        public string WriteNodeId => OpcNodeName.Of(NodeTemplate, Server, WriteTag);

        public static OpcAddress Of(ProjectDevice device, bool needWrite = true)
        {
            string read = (string)device.Params["readTag"], write = (string)device.Params["writeTag"];
            if (string.IsNullOrWhiteSpace(read) || needWrite && string.IsNullOrWhiteSpace(write))
            {
                throw new InvalidDataException("缺少 readTag / writeTag");
            }
            return new OpcAddress(device.Server, read, write, device.NodeTemplate);
        }
    }

    /// <summary>Modbus 从站的监听地址和站号</summary>
    internal sealed record ModbusAddress(IPAddress Ip, int Port, byte Unit)
    {
        /// <summary>建从站并挂上报文追踪（还没开始监听）</summary>
        public ModbusTcpSlave CreateSlave(int device, ProtocolTable table, string traceProject)
        {
            var slave = new ModbusTcpSlave(Port, Unit, Ip);
            slave.AttachTrace(Trace.DeviceTracer.Create(device, table, traceProject));
            return slave;
        }
    }

    /// <summary>读 project.json / 设备表里的参数</summary>
    internal static class DeviceParams
    {
        /// <summary>整数参数（数字、数字字符串都行）；没有或不是整数用缺省值</summary>
        public static int Int(this JsonObject parameters, string name, int fallback) =>
            parameters?[name] is JsonValue value && int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : fallback;

        /// <summary>整数参数，超出范围取边界</summary>
        public static int Int(this JsonObject parameters, string name, int fallback, int min, int max) =>
            Math.Clamp(parameters.Int(name, fallback), min, max);

        /// <summary>设备用的字段表：behaviors 里写的 protocol；没写用 fallback，都没有就报错</summary>
        public static ProtocolTable Table(this ProjectDevice device, ProtocolTable fallback = null) =>
            ProtocolCatalog.Current.Find(device.Protocol) ?? fallback ?? throw new InvalidDataException($"字段表「{device.Protocol}」不存在");
    }
}

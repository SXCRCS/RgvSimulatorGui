using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Protocol;
using System.IO;

namespace Kean.Tools.RgvSimulatorGui.World.Factories
{
    /// <summary>通用握手型设备（行为由 config/behaviors 描述，如合肥提升机），OPC、Modbus 都可以</summary>
    internal static class HandshakeFactory
    {
        public static OpcDeviceHost<Handshake> CreateOpc(DeviceContext context, ProjectDevice device)
        {
            var (behavior, table) = Behavior(context, device);
            var address = OpcAddress.Of(device, needWrite: false);
            return new OpcDeviceHost<Handshake>(device.Id, table, behavior, address.Server, address.ReadTag, address.WriteTag,
                context.Clock, context.Log, context.TraceProject, address.NodeTemplate) { World = context.World };
        }

        public static ModbusDeviceHost<Handshake> CreateModbus(DeviceContext context, ProjectDevice device, ModbusAddress address)
        {
            var (behavior, table) = Behavior(context, device);
            // yzc 写入覆盖行为配置的 trigger 字段才算新命令
            return new ModbusDeviceHost<Handshake>(device.Id, table, behavior, address.CreateSlave(device.Id, table, context.TraceProject), behavior.Spec.Trigger,
                context.Clock, context.Log, context.TraceProject) { World = context.World };
        }

        private static (Handshake Behavior, ProtocolTable Table) Behavior(DeviceContext context, ProjectDevice device)
        {
            if (!HandshakeSpec.Current.TryGetValue(device.Spec ?? "", out var spec) || ProtocolCatalog.Current.Find(spec.Protocol) is not { } table)
            {
                throw new InvalidDataException($"行为配置「{device.Spec}」没有");
            }
            return (new Handshake(device.Id, spec, table, device.Params, context.Project.ParamsOf(spec.Name), context.Log), table);
        }
    }
}

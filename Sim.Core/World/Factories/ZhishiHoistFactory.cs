using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Protocol;
using System.Linq;

namespace Kean.Tools.RgvSimulatorGui.World.Factories
{
    /// <summary>智世提升机（Modbus，协议 V2.3）</summary>
    internal static class ZhishiHoistFactory
    {
        public static ModbusDeviceHost<ZhishiHoist> Create(DeviceContext context, ProjectDevice device, ModbusAddress address) =>
            Create(context, device.Id, address, context.Map?.Tiers.DefaultIfEmpty(1).Max() ?? 1, 1, device.Table(ProtocolCatalog.Current.ZhishiHoist));

        public static ModbusDeviceHost<ZhishiHoist> Create(DeviceContext context, int device, ModbusAddress address, int layers, int startLayer,
            ProtocolTable table = null)
        {
            table ??= ProtocolCatalog.Current.ZhishiHoist;
            // yzc 提升机是扫描型：不按写入触发（triggerField = null），每个扫描周期自己读写区
            return new ModbusDeviceHost<ZhishiHoist>(device, table, new ZhishiHoist(device, layers, startLayer, context.Log),
                address.CreateSlave(device, table, context.TraceProject), null, context.Clock, context.Log, context.TraceProject) { World = context.World };
        }
    }
}

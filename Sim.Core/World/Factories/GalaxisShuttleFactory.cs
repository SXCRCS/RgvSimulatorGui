using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using System;
using System.IO;
using System.Text.Json.Nodes;

namespace Kean.Tools.RgvSimulatorGui.World.Factories
{
    /// <summary>GALAXIS 穿梭板的仿真参数（project.json 的 params.GalaxisShuttle / 界面参数框）</summary>
    internal sealed record GalaxisOptions(int StepMs = 1000, int ActionMs = 1500, int HeartbeatMs = 500, int LostTimeoutMs = 3000, int RecoverToleranceMm = 100)
    {
        public int MmPerCell { get; init; } = 1000;

        public static GalaxisOptions From(JsonObject parameters)
        {
            int mmPerCell = parameters.Int("mmPerCell", 1000, 1, 60000);
            // 旧项目仅配置了速度，按一格的标称长度折算一次
            int step = parameters?["speedMmPerSec"] == null ? 1000
                : (int)Math.Round(mmPerCell * 1000.0 / parameters.Int("speedMmPerSec", 1000, 50, 10000));
            return new GalaxisOptions(
                parameters.Int("stepMs", step, 10, 60000),
                parameters.Int("actionMs", parameters.Int("workMs", 1500), 0, 60000),
                parameters.Int("heartbeatMs", 500, 100, 10000),
                parameters.Int("lostTimeoutMs", 3000, 500, 600000),
                parameters.Int("recoverToleranceMm", 100, 0, 60000)) { MmPerCell = mmPerCell };
        }

        /// <summary>用到车上（运行中改参数也走这里）</summary>
        public void Apply(TcpDeviceHost<GalaxisShuttle> host)
        {
            host.HeartbeatMs = HeartbeatMs;
            host.LostTimeoutMs = LostTimeoutMs;
            host.Update(car =>
            {
                car.StepMs = StepMs;
                car.ActionMs = ActionMs;
                car.MmPerCell = MmPerCell;
                car.RecoverToleranceMm = RecoverToleranceMm;
                car.AcceptHoldMs = Math.Max(2 * HeartbeatMs, 600);   // 接收成功（结果 1）至少保持两个心跳
            });
        }
    }

    /// <summary>GALAXIS（华德）穿梭板：车是客户端，去连 RCS 的 TCP 服务端</summary>
    internal static class GalaxisShuttleFactory
    {
        /// <param name="wireDevice">报文里的车上设备号（1–255）</param>
        /// <param name="position">初始坐标 层-排-列</param>
        /// <param name="stock">货格库存；null = 不模拟货格</param>
        public static TcpDeviceHost<GalaxisShuttle> Create(DeviceContext context, int device, int wireDevice, (string Host, int Port) rcs, GalaxisOptions options,
            string position, GalaxisShelfStock stock = null, ProtocolTable table = null)
        {
            var car = new GalaxisShuttle(device, context.Log)
            {
                ShelfStock = stock,
                IsStation = cell => IsStation(context, cell)
            };
            if (!car.TrySetPosition(position))
            {
                throw new InvalidDataException($"初始坐标「{position}」不是层-排-列");
            }
            var host = new TcpDeviceHost<GalaxisShuttle>(device, table ?? ProtocolCatalog.Current.GalaxisShuttle, car, rcs.Host, rcs.Port,
                context.Clock, context.Log, context.TraceProject, wireDevice) { World = context.World };
            options.Apply(host);
            return host;
        }

        /// <summary>这一格是不是在跑的输送线口。车坐标 X = 排、Y = 列、Z = 层</summary>
        private static bool IsStation(DeviceContext context, (int X, int Y, int Z) cell) =>
            context.Map?.TryGetCell(cell.Z, cell.Y, cell.X, out var mapCell) == true
            && mapCell.Device is int port && context.World?.Find(port)?.Kind == DeviceKind.Conveyor;
    }
}

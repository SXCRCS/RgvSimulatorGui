using Kean.Tools.RgvSimulatorGui.Behaviors;

namespace Kean.Tools.RgvSimulatorGui.Interactions
{
    /// <summary>
    /// 轨道车（单工位穿梭车、16 字节 RGV）和站台输送线直接交接：车的取放动作本身就含交接，不经规则引擎。
    /// 在车的锁里调用；锁序是车 → 输送线，和规则引擎一致。
    /// </summary>
    internal static class StationHandoff
    {
        /// <summary>站台交接不了时车报的故障码（协议没定义具体码）</summary>
        public const byte FaultCode = 33;

        public enum Result
        {
            Done,

            /// <summary>站台不在本机模拟：站台上有没有货无从得知，由各车按自己的协议决定怎么报</summary>
            NotSimulated,

            /// <summary>站台不是输送线，或当前不能取 / 放</summary>
            Refused
        }

        /// <summary>从站台取货</summary>
        public static Result Pick(SimWorld world, int station, out Cargo cargo)
        {
            Cargo picked = null;
            var result = Exchange(world, station, holder =>
            {
                if (!holder.CanGive(DeviceKind.Car))
                {
                    return false;
                }
                picked = holder.GiveCargo(DeviceKind.Car);
                return true;
            });
            cargo = picked;
            return result;
        }

        /// <summary>把货放到站台</summary>
        public static Result Drop(SimWorld world, int station, Cargo cargo) => Exchange(world, station, holder =>
        {
            if (!holder.CanTake(DeviceKind.Car))
            {
                return false;
            }
            holder.TakeCargo(cargo, DeviceKind.Car, afterTransfer: false);
            return true;
        });

        private static Result Exchange(SimWorld world, int station, System.Func<ICargoHolder, bool> exchange)
        {
            if (world?.Find(station) is not { } handle)
            {
                return Result.NotSimulated;
            }
            if (handle.Kind != DeviceKind.Conveyor)
            {
                return Result.Refused;
            }
            bool done = false;
            handle.Mutate(b => done = b is ICargoHolder holder && exchange(holder));
            if (!done)
            {
                return Result.Refused;
            }
            handle.Commit();
            return Result.Done;
        }
    }
}

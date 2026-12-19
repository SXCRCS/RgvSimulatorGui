using System.Collections.Generic;

namespace Kean.Tools.RgvSimulatorGui.Behaviors
{
    /// <summary>
    /// 纯仿真普通货格，一次手工建车共用一份。只记录格上是否有托盘，
    /// 不代表业务库存、接收回执或货物身份。不回调车，避免反向取得设备锁。
    /// </summary>
    internal sealed class GalaxisShelfStock
    {
        private readonly HashSet<(int X, int Y, int Z)> _occupied = new();

        public bool Has((int X, int Y, int Z) cell)
        {
            lock (_occupied) return _occupied.Contains(cell);
        }

        public bool TryTake((int X, int Y, int Z) cell)
        {
            lock (_occupied) return _occupied.Remove(cell);
        }

        public bool TryPut((int X, int Y, int Z) cell)
        {
            lock (_occupied) return _occupied.Add(cell);
        }

        /// <summary>Clear a cell without requiring it to be occupied (station/conveyor take-away).</summary>
        public bool Clear((int X, int Y, int Z) cell)
        {
            lock (_occupied) return _occupied.Remove(cell);
        }
    }
}

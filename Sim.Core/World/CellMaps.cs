namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>
    /// 码值定位的地图（智世车用）：码值 ⇄ 货位，按方向走一格。
    /// 同一码值可能对应多格（轿厢多层共用一张码）：反查时按车的实际层取。
    /// </summary>
    internal interface ICodeMap
    {
        /// <summary>码值所在的层（1 起）；共用码优先取 preferTier</summary>
        bool TryLocate(int code, int preferTier, out int tier);

        /// <summary>在 tier 层沿 direction（1 X+、2 X-、3 Y-、4 Y+）走一格；走不通返回 false</summary>
        bool TryStep(int code, int tier, int direction, out int next);

        /// <summary>货位编码「层-列-行」；不在图上返回 "?"</summary>
        string CellText(int code, int tier);
    }

    /// <summary>层列排定位的地图（世仓车用）</summary>
    internal interface IGridMap
    {
        bool Contains(int tier, int bay, int row);
    }

    /// <summary>重庆码表（<see cref="RgvTrack"/>，阶段 3 换成 cells.csv 导入的地图）</summary>
    internal sealed class RgvTrackMap : ICodeMap
    {
        private readonly RgvTrack _track = new();

        public bool TryLocate(int code, int preferTier, out int tier)
        {
            tier = 0;
            if (!_track.TryLocate(code, out int t, out _, out _))
            {
                return false;
            }
            tier = t + 1;
            return true;
        }

        public bool TryStep(int code, int tier, int direction, out int next) => _track.TryStep(code, direction, out next);

        public string CellText(int code, int tier) => _track.TryGetCellCode(code, out var text) ? text : "?";
    }
}

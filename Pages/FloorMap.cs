using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Controls;

namespace Kean.Tools.RgvSimulatorGui.Pages
{
    /// <summary>车页右侧的小地图：显示选中车所在那一层（没选中时取车最多的一层），货位点取自车所属项目的货位地图</summary>
    internal sealed class FloorMap
    {
        /// <param name="Cell">位置文本「层-列-排」</param>
        public sealed record Car(object Tag, CellMap Map, string Cell, bool Fault, bool HasCargo = false, string Label = "");

        private readonly MiniMap _map;
        private readonly TextBlock _title, _info;
        private readonly Dictionary<(CellMap Map, int Tier), IReadOnlyList<(int Bay, int Row)>> _cells = new();

        public FloorMap(MiniMap map, TextBlock title, TextBlock info, DataGrid grid)
        {
            _map = map;
            _title = title;
            _info = info;
            map.CarClicked += car =>
            {
                grid.SelectedItem = car;
                grid.ScrollIntoView(car);
            };
        }

        public void Show(IEnumerable<Car> cars, object selected)
        {
            var placed = cars.Select(c => (Car: c, Ok: TryParseCell(c.Cell, out int tier, out int bay, out int row), tier, bay, row)).Where(c => c.Ok).ToList();
            if (placed.Count == 0)
            {
                _map.SetData(Array.Empty<(int, int)>(), Array.Empty<MapCar>());
                _title.Text = "地图";
                _info.Text = "";
                return;
            }
            var pick = placed.FirstOrDefault(c => ReferenceEquals(c.Car.Tag, selected));
            if (pick.Car == null)
            {
                pick = placed.GroupBy(c => c.tier).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().First();
            }
            var onFloor = placed.Where(c => c.tier == pick.tier)
                .Select(c => new MapCar(c.Car.Tag, c.bay, c.row, c.Car.Fault, ReferenceEquals(c.Car.Tag, selected), c.Car.HasCargo, c.Car.Label))
                .ToList();
            _map.SetData(CellsOf(pick.Car.Map, pick.tier), onFloor);
            _title.Text = $"{pick.tier} 层地图";
            _info.Text = $"{onFloor.Count} / {placed.Count} 台";
        }

        private IReadOnlyList<(int Bay, int Row)> CellsOf(CellMap map, int tier)
        {
            if (map == null)
            {
                return Array.Empty<(int, int)>();
            }
            if (!_cells.TryGetValue((map, tier), out var cells))
            {
                if (_cells.Keys.Any(k => k.Map != map))
                {
                    _cells.Clear();   // 换了项目，旧地图不再留着
                }
                _cells[(map, tier)] = cells = map.Cells.Where(c => c.Tier == tier).Select(c => (c.Bay, c.Row)).Distinct().ToList();
            }
            return cells;
        }

        private static bool TryParseCell(string text, out int tier, out int bay, out int row)
        {
            tier = bay = row = 0;
            var parts = (text ?? "").Split('-');
            return parts.Length == 3 && int.TryParse(parts[0], out tier) && int.TryParse(parts[1], out bay) && int.TryParse(parts[2], out row);
        }
    }
}

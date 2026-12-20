using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Controls;
using Kean.Tools.RgvSimulatorGui.World;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>深色导航的状态灯、设备页顶部的实时指标条、四向车页的小地图</summary>
    public partial class MainWindow
    {
        /// <summary>界面定时器 250 ms 一拍</summary>
        private const double TicksPerSecond = 4;

        private readonly ObservableCollection<KpiVm> _kpis = new();
        private string _kpiPage;
        private readonly RateHistory _carRate = new(), _hfflRate = new(), _conveyorRate = new(), _galaxisRate = new(), _shuttleRate = new();
        private readonly List<double> _hoistPlatform = new();
        private double _carRateNow, _hfflRateNow, _conveyorRateNow, _galaxisRateNow, _shuttleRateNow;
        private readonly Dictionary<(string Project, int Tier), IReadOnlyList<(int Bay, int Row)>> _mapCells = new();

        private void InitDashboard()
        {
            foreach (var strip in new[] { CarKpis, HfflKpis, GalaxisKpis, ShuttleKpis, HoistKpis, ConveyorKpis })
            {
                strip.ItemsSource = _kpis;
            }
            CarMiniMap.CarClicked += tag => SelectInGrid(CarGrid, tag);
            HfflMiniMap.CarClicked += tag => SelectInGrid(HfflGrid, tag);
            GalaxisMiniMap.CarClicked += tag => SelectInGrid(GalaxisGrid, tag);

            static void SelectInGrid(DataGrid grid, object item)
            {
                grid.SelectedItem = item;
                grid.ScrollIntoView(item);
            }
        }

        /// <summary>每拍采一次写入计数（换成每秒速率），切页时也能看到之前的走势</summary>
        private void SampleRates()
        {
            _carRateNow = _carRate.Sample(_cars.Sum(c => (long)c.Writes), TicksPerSecond);
            _hfflRateNow = _hfflRate.Sample(_hfflCars.Sum(c => (long)c.Writes), TicksPerSecond);
            _conveyorRateNow = _conveyorRate.Sample(_conveyors.Sum(c => (long)c.Writes), TicksPerSecond);
            _galaxisRateNow = _galaxisRate.Sample(_galaxisHosts.Sum(h => (long)h.AcksReceived), TicksPerSecond);
            _shuttleRateNow = _shuttleRate.Sample(_singleShuttles.Sum(s => (long)s.Writes), TicksPerSecond);
            var hoist = SelectedHoist ?? _hoists.FirstOrDefault();
            _hoistPlatform.Add(hoist?.PlatformPos ?? 0);
            if (_hoistPlatform.Count > 80)
            {
                _hoistPlatform.RemoveAt(0);
            }
        }

        /// <summary>刷新当前页的指标条和小地图</summary>
        private void RefreshDashboard()
        {
            if (CarKpis == null)
            {
                return;
            }
            var spec = KpisFor(_page);
            if (spec == null)
            {
                return; // 字段表、联动规则、设置页没有指标条
            }
            if (_kpiPage != _page || _kpis.Count != spec.Count)
            {
                _kpiPage = _page;
                _kpis.Clear();
                for (int i = 0; i < spec.Count; i++)
                {
                    _kpis.Add(new KpiVm { IsAccent = i == 0, IsSpark = i == spec.Count - 1 });
                }
            }
            for (int i = 0; i < spec.Count; i++)
            {
                var (label, value, unit, tone) = spec[i];
                _kpis[i].Label = label;
                _kpis[i].Value = value;
                _kpis[i].Unit = unit;
                _kpis[i].Tone = tone;
            }
            _kpis[^1].Plot(_page switch
            {
                "car" => _carRate.Values,
                "hffl" => _hfflRate.Values,
                "galaxis" => _galaxisRate.Values,
                "shuttle" => _shuttleRate.Values,
                "hoist" => _hoistPlatform,
                _ => _conveyorRate.Values
            });

            if (_page == "car")
            {
                RefreshMap(CarMiniMap, CarMapTitle, CarMapInfo,
                    _cars.Select(c => ((object)c, c.Project, c.CellCode, c.HasFault)), CarGrid.SelectedItem);
            }
            else if (_page == "galaxis")
            {
                RefreshMap(GalaxisMiniMap, GalaxisMapTitle, GalaxisMapInfo,
                    _galaxisCars.Select(c => ((object)c, c.Project, c.CellCode, c.HasFault)), GalaxisGrid.SelectedItem);
            }
            else if (_page == "hffl")
            {
                RefreshMap(HfflMiniMap, HfflMapTitle, HfflMapInfo,
                    _hfflCars.Select(c => ((object)c, c.Project, c.Position, c.HasFault)), HfflGrid.SelectedItem);
            }
        }

        /// <summary>每页 6 格：第 1 格主色强调，最后 1 格带走势曲线</summary>
        private List<(string Label, string Value, string Unit, string Tone)> KpisFor(string page)
        {
            static string Tone(int n, string tone) => n > 0 ? tone : "";
            switch (page)
            {
                case "car":
                {
                    int n = _cars.Count, connected = _cars.Count(c => c.IsConnected), work = _cars.Count(c => c.Work), fault = _cars.Count(c => c.HasFault);
                    string ports = n == 0 ? "—" : _cars.Min(c => c.Port) == _cars.Max(c => c.Port) ? $"{_cars.Min(c => c.Port)}" : $"{_cars.Min(c => c.Port)}-{_cars.Max(c => c.Port)}";
                    return new()
                    {
                        ("车辆", $"{n}", "台", ""),
                        ("已连接", $"{connected}", $"/ {n}", Tone(connected, "ok")),
                        ("work 中", $"{work}", "", Tone(work, "run")),
                        ("告警", $"{fault}", "", Tone(fault, "bad")),
                        ("端口", ports, "", ""),
                        ("写入 / 秒", $"{_carRateNow:0.#}", "", "")
                    };
                }
                case "hffl":
                {
                    int n = _hfflCars.Count, subscribed = _hfflCars.Count(c => c.IsConnected), running = _hfflCars.Count(c => c.StateKind == "run"), fault = _hfflCars.Count(c => c.HasFault);
                    int sessions = _opcGroups.Sum(g => g.Server.SessionCount);
                    return new()
                    {
                        ("车辆", $"{n}", "台", ""),
                        ("已订阅", $"{subscribed}", $"/ {n}", Tone(subscribed, "ok")),
                        ("执行中", $"{running}", "", Tone(running, "run")),
                        ("故障", $"{fault}", "", Tone(fault, "bad")),
                        ("OPC 会话", $"{sessions}", "", Tone(sessions, "ok")),
                        ("命令 / 秒", $"{_hfflRateNow:0.#}", "", "")
                    };
                }
                case "galaxis":
                {
                    int n = _galaxisCars.Count, connected = _galaxisCars.Count(c => c.IsConnected), running = _galaxisCars.Count(c => c.StateKind == "run");
                    int fault = _galaxisCars.Count(c => c.HasFault), lost = _galaxisCars.Count(c => c.RcsLost);
                    return new()
                    {
                        ("穿梭板", $"{n}", "台", ""),
                        ("已连接", $"{connected}", $"/ {n}", Tone(connected, "ok")),
                        ("执行中", $"{running}", "", Tone(running, "run")),
                        ("异常", $"{fault}", "", Tone(fault, "bad")),
                        ("失联", $"{lost}", "", Tone(lost, "bad")),
                        ("心跳回复 / 秒", $"{_galaxisRateNow:0.#}", "", "")
                    };
                }
                case "hoist" when _elevators.Count > 0:
                {
                    int n = _elevators.Count, connected = _elevators.Count(h => h.IsConnected), running = _elevators.Count(h => h.IsRunning);
                    int cars = _elevators.Count(h => h.HasCar), fault = _elevators.Count(h => h.HasFault);
                    return new()
                    {
                        ("提升机", $"{n}", "台", ""),
                        ("已连接", $"{connected}", $"/ {n}", Tone(connected, "ok")),
                        ("运行中", $"{running}", "", Tone(running, "run")),
                        ("轿厢有车", $"{cars}", "", Tone(cars, "ok")),
                        ("故障", $"{fault}", "", Tone(fault, "bad"))
                    };
                }
                case "shuttle":
                {
                    int n = _singleShuttles.Count, subscribed = _singleShuttles.Count(s => s.IsConnected), running = _singleShuttles.Count(s => s.StateKind == "run");
                    int fault = _singleShuttles.Count(s => s.HasFault || s.OnlineStop);
                    int sessions = _shuttleGroups.Sum(g => g.Server.SessionCount)
                                   + _conveyorGroups.Where(g => g.SingleShuttles.Count > 0).Sum(g => g.Server.SessionCount)
                                   + _opcGroups.Where(g => g.SingleShuttles.Count > 0).Sum(g => g.Server.SessionCount);
                    return new()
                    {
                        ("穿梭车", $"{n}", "台", ""),
                        ("已订阅", $"{subscribed}", $"/ {n}", Tone(subscribed, "ok")),
                        ("执行中", $"{running}", "", Tone(running, "run")),
                        ("故障 / 停车", $"{fault}", "", Tone(fault, "bad")),
                        ("OPC 会话", $"{sessions}", "", Tone(sessions, "ok")),
                        ("命令 / 秒", $"{_shuttleRateNow:0.#}", "", "")
                    };
                }
                case "hoist":
                {
                    int n = _hoists.Count, connected = _hoists.Count(h => h.IsConnected), task = _hoists.Count(h => h.CurrentTaskCode != 0);
                    int warn = _hoists.Count(h => h.WarnType != 0), stopped = _hoists.Count(h => h.SysStatus is 2 or 3);
                    var shown = SelectedHoist ?? _hoists.FirstOrDefault();
                    return new()
                    {
                        ("提升机", $"{n}", "台", ""),
                        ("已连接", $"{connected}", $"/ {n}", Tone(connected, "ok")),
                        ("有任务", $"{task}", "", Tone(task, "run")),
                        ("报警", $"{warn}", "", Tone(warn, "bad")),
                        ("暂停 / 急停", $"{stopped}", "", Tone(stopped, "bad")),
                        (shown == null ? "平台位置" : $"{shown.Device} 平台", shown == null ? "—" : $"{shown.PlatformPos}", "mm", "")
                    };
                }
                case "conveyor":
                {
                    int n = _conveyors.Count, running = _conveyors.Count(c => c.State == 1), cargo = _conveyors.Count(c => c.HasCargo), fault = _conveyors.Count(c => c.StateKind == "fault");
                    int sessions = _conveyorGroups.Sum(g => g.Server.SessionCount);
                    return new()
                    {
                        ("输送线", $"{n}", "节", ""),
                        ("运行中", $"{running}", "", Tone(running, "run")),
                        ("有货", $"{cargo}", "", Tone(cargo, "ok")),
                        ("故障", $"{fault}", "", Tone(fault, "bad")),
                        ("OPC 会话", $"{sessions}", "", Tone(sessions, "ok")),
                        ("写入 / 秒", $"{_conveyorRateNow:0.#}", "", "")
                    };
                }
                default:
                    return null;
            }
        }

        /// <summary>
        /// 小地图：显示选中车所在那一层（没选中时取车最多的一层）。
        /// 位置文本是「层-列-排」（世仓车的 Position、智世车的货位编码都是这个格式），货位点取自项目的货位地图。
        /// </summary>
        private void RefreshMap(MiniMap map, TextBlock title, TextBlock info,
            IEnumerable<(object Tag, string Project, string Cell, bool Fault)> cars, object selected)
        {
            var placed = cars
                .Select(c => (c.Tag, c.Project, c.Fault, Ok: TryParseCell(c.Cell, out var tier, out var bay, out var row), tier, bay, row))
                .Where(c => c.Ok)
                .ToList();
            if (placed.Count == 0)
            {
                map.SetData(Array.Empty<(int, int)>(), Array.Empty<MapCar>());
                title.Text = "地图";
                info.Text = "";
                return;
            }
            var pick = placed.FirstOrDefault(c => ReferenceEquals(c.Tag, selected));
            if (pick.Tag == null)
            {
                pick = placed.GroupBy(c => c.tier).OrderByDescending(g => g.Count()).First().First();
            }
            int floor = pick.tier;
            var project = Projects.FirstOrDefault(p => pick.Project.StartsWith(p.Name, StringComparison.OrdinalIgnoreCase));
            var key = (project?.Name ?? "", floor);
            if (!_mapCells.TryGetValue(key, out var cells))
            {
                cells = project?.Map?.Cells.Where(c => c.Tier == floor).Select(c => (c.Bay, c.Row)).Distinct().ToList()
                        ?? (IReadOnlyList<(int, int)>)Array.Empty<(int, int)>();
                _mapCells[key] = cells;
            }
            var onFloor = placed.Where(c => c.tier == floor)
                .Select(c => new MapCar(c.Tag, c.bay, c.row, c.Fault, ReferenceEquals(c.Tag, selected)))
                .ToList();
            map.SetData(cells, onFloor);
            title.Text = $"{floor} 层地图";
            info.Text = $"{onFloor.Count} / {placed.Count} 台";

            static bool TryParseCell(string text, out int tier, out int bay, out int row)
            {
                tier = bay = row = 0;
                var parts = (text ?? "").Split('-');
                return parts.Length == 3 && int.TryParse(parts[0], out tier) && int.TryParse(parts[1], out bay) && int.TryParse(parts[2], out row);
            }
        }

        /// <summary>
        /// 导航上的状态灯：灰 = 没启动，绿 = 有客户端连着，黄 = 在跑但没人连，青 = 有设备在动，红 = 有故障。
        /// </summary>
        private void RefreshNavLeds()
        {
            NavLed.Set(CarNavLed, _cars.Count == 0 ? "off"
                : _cars.Any(c => c.HasFault) ? "bad"
                : _cars.Any(c => c.IsConnected) ? "ok" : "warn");
            NavLed.Set(HfflNavLed, _hfflCars.Count == 0 ? "off"
                : _hfflCars.Any(c => c.HasFault) ? "bad"
                : _hfflCars.Any(c => c.StateKind == "run") ? "run"
                : _hfflCars.Any(c => c.IsConnected) ? "ok" : "warn");
            NavLed.Set(GalaxisNavLed, _galaxisCars.Count == 0 ? "off"
                : _galaxisCars.Any(c => c.HasFault || c.RcsLost) ? "bad"
                : _galaxisCars.Any(c => c.StateKind == "run") ? "run"
                : _galaxisCars.All(c => c.IsConnected) ? "ok" : "warn");
            NavLed.Set(ShuttleNavLed, _singleShuttles.Count == 0 ? "off"
                : _singleShuttles.Any(s => s.HasFault || s.OnlineStop) ? "bad"
                : _singleShuttles.Any(s => s.StateKind == "run") ? "run"
                : _singleShuttles.Any(s => s.IsConnected) ? "ok" : "warn");
            NavLed.Set(HoistNavLed, _elevators.Count > 0
                ? _elevators.Any(h => h.HasFault) ? "bad"
                    : _elevators.Any(h => h.IsRunning) ? "run"
                    : _elevators.Any(h => h.IsConnected) ? "ok" : "warn"
                : _hoists.Count == 0 ? "off"
                : _hoists.Any(h => h.WarnType != 0) ? "bad"
                : _hoists.Any(h => h.IsConnected) ? "ok" : "warn");
            NavLed.Set(ConveyorNavLed, _conveyorGroups.Count == 0 ? "off"
                : _conveyors.Any(c => c.StateKind == "fault") ? "bad"
                : _conveyors.Any(c => c.State == 1) ? "run"
                : _conveyorGroups.Any(g => g.Server.SessionCount > 0) ? "ok" : "warn");
            NavLed.Set(ScannerNavLed, _scanners.Count == 0 ? "off"
                : _scanners.Any(s => s.Flag == 1) ? "run"
                : _scanners.Any(s => s.IsConnected) ? "ok" : "warn");
            bool anyDevice = _cars.Count > 0 || _hfflCars.Count > 0 || _galaxisCars.Count > 0 || _singleShuttles.Count > 0 || _scanners.Count > 0 || _hoists.Count > 0 || _conveyorGroups.Count > 0;
            NavLed.Set(FieldNavLed, anyDevice ? "ok" : "off");
            var worlds = Worlds().ToList();
            NavLed.Set(RuleNavLed, worlds.Count == 0 ? "off" : worlds.Any(w => w.Engine.Instances.Count > 0) ? "run" : "ok");
        }
    }
}

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Button = System.Windows.Controls.Button;

namespace Kean.Tools.RgvSimulatorGui.Pages
{
    /// <summary>
    /// 输送线页（内嵌 OPC UA 服务器）：业务列优先、行级语义着色、搜索与状态/楼层筛选、
    /// 多点位「走空延迟自动置有货」引擎、底部「选中点位操作」面板。
    /// </summary>
    public partial class ConveyorPage : DevicePage
    {
        private readonly ObservableCollection<ConveyorVm> _conveyors = new();
        private readonly ListCollectionView _view;
        private readonly RateHistory _rate = new();
        private double _rateNow;
        private List<ConveyorSpec> _imported;   // 剪贴板导入的设备表；null = 按参数生成
        private string _stateFilter = "all";
        private string _floorFilter = "全楼层";
        private string _lastOrderKey = "";
        private bool _updatingFilterUi;
        private bool _pinSortApplied;
        private bool _kpiClicksBound;

        internal AutoCargoFeeder AutoFeeder { get; }

        internal ConveyorPage(PageServices services) : base(services, new NavItemVm("输送线", "未启动"))
        {
            InitializeComponent();
            AutoFeeder = new AutoCargoFeeder(services.Fleet.Clock, Log);
            AutoFeedMasterToggle.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
                new Binding(nameof(AutoCargoFeeder.MasterEnabled)) { Source = AutoFeeder, Mode = BindingMode.TwoWay });
            AutoFeedDefaultDelayBox.Text = AutoFeedRuleVm.FormatDelay(AutoFeeder.DefaultDelaySeconds);
            AutoFeedChips.ItemsSource = AutoFeeder.Rules;
            AutoFeedDetailList.ItemsSource = AutoFeeder.Rules;
            AutoFeeder.Changed += OnAutoFeedChanged;

            ConveyorKpis.ItemsSource = Kpis;
            _view = (ListCollectionView)CollectionViewSource.GetDefaultView(_conveyors);
            _view.Filter = item => item is ConveyorVm vm && vm.Matches(SearchKeyword, _stateFilter, _floorFilter);
            ConveyorGrid.ItemsSource = _view;
            ConveyorGrid.SelectionChanged += (_, _) => OnSelected();
            ConveyorGrid.Sorting += OnConveyorGridSorting;
            ConveyorFloorBox.ItemsSource = new[] { "全楼层" };
        }

        internal IReadOnlyList<ConveyorVm> Items => _conveyors;

        private string SearchKeyword => (ConveyorSearchBox?.Text ?? "").Trim();

        private ConveyorVm Selected => ConveyorGrid.SelectedItem as ConveyorVm;

        private bool IsRunning => Fleet.Of<ConveyorLine>().Any();

        private List<OpcStation> Stations => Fleet.Of<ConveyorLine>().Select(r => r.Station).Distinct().ToList();

        internal override bool HasDevices => _conveyors.Count > 0;

        internal override string OpsTabTitle => "选中点位操作";

        internal override void OnFleetChanged()
        {
            var running = Fleet.Of<ConveyorLine>().ToList();
            var lines = running.Select(r => r.Host).ToList();
            if (!lines.SequenceEqual(_conveyors.Select(c => c.Line).Where(l => l != null).Distinct()))
            {
                _conveyors.Clear();
                foreach (var item in running
                    .SelectMany(r => r.Host.Devices.Select(d => (Device: d, Line: r.Host, r.Label)))
                    .OrderBy(x => x.Device.DeviceId)
                    .ThenBy(x => x.Label, NaturalComparer.Instance))
                {
                    _conveyors.Add(new ConveyorVm(item.Device, item.Line, Log) { Project = item.Label });
                }
                ShowPreview();
                RebuildFloorOptions();
                AutoFeeder.BindConveyors(_conveyors);
                SelectFirst(ConveyorGrid);
            }
            RefreshState();
            SyncAutoFeedIndicators();
            RefreshView(force: true);
        }

        private void RebuildFloorOptions()
        {
            var floors = new List<string> { "全楼层" };
            floors.AddRange(_conveyors
                .GroupBy(c => c.FloorGroup)
                .OrderBy(g => g.Min(c => c.FloorNumber))
                .ThenBy(g => g.Key, NaturalComparer.Instance)
                .Select(g => g.Key));
            string keep = _floorFilter;
            _updatingFilterUi = true;
            ConveyorFloorBox.ItemsSource = floors;
            ConveyorFloorBox.SelectedItem = floors.Contains(keep) ? keep : "全楼层";
            _floorFilter = (ConveyorFloorBox.SelectedItem as string) ?? "全楼层";
            _updatingFilterUi = false;
        }

        private void RefreshState()
        {
            bool running = IsRunning;
            ConveyorStartBtn.IsEnabled = !running;
            ConveyorStopBtn.IsEnabled = running;
            ConveyorEmptyHint.Visibility = VisibleIf(_conveyors.Count == 0);
            ConveyorClearImportBtn.Visibility = VisibleIf(_imported != null);
            ConveyorSourceText.Text = _imported != null
                ? $"设备表：剪贴板导入的 {_imported.Count} 台（启动时使用；上面的设备号/台数参数不生效）"
                : "设备表：按上面的参数生成（标签 = DB{写DB}.{偏移}，每台 10 字节）";
            Nav.Badge = _conveyors.Count > 0 ? _conveyors.Count.ToString() : "";
            OnAutoFeedChanged();
        }

        private void OnAutoFeedChanged()
        {
            int count = AutoFeeder.Rules.Count;
            AutoFeedChips.Visibility = VisibleIf(count > 0);
            AutoFeedDetailsToggle.Content = $"明细 ({count})";
            Nav.IsAutoFeedActive = AutoFeeder.MasterEnabled;
            SyncAutoFeedIndicators();
            UpdateOpsPanel();
        }

        private void SyncAutoFeedIndicators()
        {
            var map = AutoFeeder.Rules.ToDictionary(r => r.DeviceId);
            foreach (var vm in _conveyors)
            {
                if (map.TryGetValue(vm.DeviceId, out var rule))
                {
                    vm.SetAutoFeedState(true, rule.ShortStatus, rule.StateKind, rule.SortOrder);
                }
                else
                {
                    vm.SetAutoFeedState(false, null, null, double.MaxValue);
                }
            }
        }

        private void OnSelected()
        {
            UpdateOpsPanel();
        }

        private void UpdateOpsPanel()
        {
            var vm = Selected;
            ConveyorOpsPanel.IsEnabled = vm != null;
            if (vm == null)
            {
                ConveyorOpsTitle.Text = "选中点位操作（先在上表选中一行）";
                OpsAutoFeedBtn.Content = "加入自动放货";
                return;
            }
            ConveyorOpsTitle.Text = $"输送线 {vm.DeviceId} · {vm.StateText} · {(vm.HasCargo ? "有货" : "空")} · {vm.ReadTag} / {vm.WriteTag}";
            OpsAutoFeedBtn.Content = AutoFeeder.TryGetRule(vm.DeviceId, out _) ? "移出自动放货" : "加入自动放货";
            if (!OpsDb2Box.IsKeyboardFocusWithin)
            {
                OpsDb2Box.Text = vm.ReadAreaText;
            }
            if (!OpsDb1Box.IsKeyboardFocusWithin)
            {
                OpsDb1Box.Text = vm.WriteAreaText;
            }
        }

        internal override void OnTick()
        {
            AutoFeeder.RefreshUi();
            SyncAutoFeedIndicators();
            Nav.IsAutoFeedActive = AutoFeeder.MasterEnabled;
            _rateNow = _rate.Sample(_conveyors.Sum(c => (long)c.Writes), TicksPerSecond);
            if (!IsRunning)
            {
                Nav.Status = _imported != null ? $"未启动 · 已导入 {_imported.Count} 台" : "未启动";
                Nav.Led = "off";
                return;
            }
            int sessions = Stations.Sum(s => s.SessionCount), running = _conveyors.Count(c => c.State == 1);
            Nav.Status = $"{_conveyors.Count} 节 · {running} 运行 · {_conveyors.Count(c => c.HasCargo)} 有货"
                + (AutoFeeder.MasterEnabled ? " · 自动" : "");
            Nav.Led = _conveyors.Any(c => c.StateKind == "fault") ? "bad" : running > 0 ? "run" : sessions > 0 ? "ok" : "warn";
        }

        internal override void Render()
        {
            foreach (var conveyor in _conveyors)
            {
                conveyor.Refresh();
            }
            AutoFeeder.RefreshUi();
            SyncAutoFeedIndicators();
            var stations = Stations;
            int n = _conveyors.Count, running = _conveyors.Count(c => c.State == 1), cargo = _conveyors.Count(c => c.HasCargo);
            int fault = _conveyors.Count(c => c.StateKind == "fault");
            int feedCount = AutoFeeder.Rules.Count;
            ConveyorEndpointText.Text = stations.Count == 0
                ? "未启动"
                : string.Join("；", stations.Select(s => $"OPC {s.Description}"));
            ShowKpis(_rate.Values,
                ("输送线", $"{n}", "节", ""),
                ("有货", $"{cargo}", "", Tone(cargo, "ok")),
                ("运行中", $"{running}", "", Tone(running, "run")),
                ("故障", $"{fault}", "", Tone(fault, "bad")),
                ("自动放货", $"{AutoFeeder.EnabledCount}", $"/ {feedCount}", AutoFeeder.MasterEnabled ? "run" : ""),
                ("写入 / 秒", $"{_rateNow:0.#}", "", ""));
            if (!_kpiClicksBound)
            {
                BindKpiClicks(
                    (() => SetStateFilter("all"), "显示全部输送线"),
                    (() => SetStateFilter("cargo"), "只看有货的输送线"),
                    (() => SetStateFilter("run"), "只看运行或等待的输送线"),
                    (() => SetStateFilter("fault"), "只看故障输送线"),
                    (() => SetStateFilter("autofeed"), "只看已加入自动放货的点位"),
                    (null, null));
                _kpiClicksBound = true;
            }
            SetActiveKpi(_stateFilter switch
            {
                "cargo" => 1,
                "run" => 2,
                "fault" => 3,
                "autofeed" => 4,
                _ => -1
            });
            UpdateOpsPanel();
            RefreshViewIfNeeded();
        }

        // ===== 筛选与置顶排序 =====

        private void SetStateFilter(string filter)
        {
            _stateFilter = filter;
            _updatingFilterUi = true;
            FilterAll.IsChecked = filter == "all";
            FilterCargo.IsChecked = filter == "cargo";
            FilterRun.IsChecked = filter == "run";
            FilterFault.IsChecked = filter == "fault";
            FilterAutoFeed.IsChecked = filter == "autofeed";
            _updatingFilterUi = false;
            RefreshView(force: true);
        }

        private void OnStateFilterChecked(object sender, RoutedEventArgs e)
        {
            if (_updatingFilterUi || sender is not RadioButton { Tag: string tag })
            {
                return;
            }
            _stateFilter = tag;
            RefreshView(force: true);
        }

        private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => RefreshView(force: true);

        private void OnFloorChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingFilterUi)
            {
                return;
            }
            _floorFilter = (ConveyorFloorBox.SelectedItem as string) ?? "全楼层";
            RefreshView(force: true);
        }

        private void OnConveyorGridSorting(object sender, DataGridSortingEventArgs e)
        {
            if (ConveyorPinActiveToggle?.IsChecked == true)
            {
                _updatingFilterUi = true;
                ConveyorPinActiveToggle.IsChecked = false;
                _updatingFilterUi = false;
                _pinSortApplied = false;
            }
        }

        private void OnFilterChanged(object sender, RoutedEventArgs e)
        {
            if (_updatingFilterUi || _view == null)
            {
                return;
            }
            if (ConveyorPinActiveToggle?.IsChecked == true)
            {
                foreach (var col in ConveyorGrid.Columns)
                {
                    col.SortDirection = null;
                }
                _view.SortDescriptions.Clear();
                _view.SortDescriptions.Add(new SortDescription(nameof(ConveyorVm.SortPriority), ListSortDirection.Ascending));
                _view.SortDescriptions.Add(new SortDescription(nameof(ConveyorVm.DeviceId), ListSortDirection.Ascending));
                _pinSortApplied = true;
            }
            else if (_pinSortApplied)
            {
                _view.SortDescriptions.Clear();
                _pinSortApplied = false;
            }
            RefreshView(force: true);
        }

        private void OnDebugColsChanged(object sender, RoutedEventArgs e)
        {
            if (ColDb2 == null)
            {
                return;
            }
            var vis = VisibleIf(ConveyorDebugColsToggle.IsChecked == true);
            ColDb2.Visibility = ColDb1.Visibility = ColWrites.Visibility = ColReadTag.Visibility = ColWriteTag.Visibility = ColServer.Visibility = ColProject.Visibility = vis;
        }

        private void OnParamsToggleChanged(object sender, RoutedEventArgs e)
        {
            if (ConveyorParamsCard != null)
            {
                ConveyorParamsCard.Visibility = VisibleIf(ConveyorParamsToggle.IsChecked == true);
            }
        }

        private void RefreshViewIfNeeded()
        {
            bool dynamicMode = ConveyorPinActiveToggle.IsChecked == true || _stateFilter != "all";
            if (!dynamicMode)
            {
                return;
            }
            if (Keyboard.FocusedElement is TextBox)
            {
                return; // 正在表格内输入时不重排
            }
            string key = string.Join(",", _conveyors.Select(c => $"{c.DeviceId}:{c.SortPriority}:{c.HasCargo}:{c.StateKind}:{c.IsAutoFeed}"));
            if (key != _lastOrderKey)
            {
                _lastOrderKey = key;
                RefreshView(force: true);
            }
        }

        private void RefreshView(bool force)
        {
            if (_view == null)
            {
                return;
            }
            if (force)
            {
                if (ConveyorPinActiveToggle?.IsChecked == true && !_pinSortApplied)
                {
                    foreach (var col in ConveyorGrid.Columns)
                    {
                        col.SortDirection = null;
                    }
                    _view.SortDescriptions.Clear();
                    _view.SortDescriptions.Add(new SortDescription(nameof(ConveyorVm.SortPriority), ListSortDirection.Ascending));
                    _view.SortDescriptions.Add(new SortDescription(nameof(ConveyorVm.DeviceId), ListSortDirection.Ascending));
                    _pinSortApplied = true;
                }
                _view.Refresh();
                _lastOrderKey = string.Join(",", _conveyors.Select(c => $"{c.DeviceId}:{c.SortPriority}:{c.HasCargo}:{c.StateKind}:{c.IsAutoFeed}"));
            }
            int shown = _view.Cast<object>().Count();
            ConveyorFilterCountText.Text = shown == _conveyors.Count ? $"共 {_conveyors.Count} 节" : $"显示 {shown} / {_conveyors.Count} 节";
        }

        // ===== 自动放货控件 =====

        private void OnAutoFeedDefaultDelayCommit(object sender, RoutedEventArgs e) => CommitDefaultDelay();

        private void OnAutoFeedDefaultDelayKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                CommitDefaultDelay();
                e.Handled = true;
            }
        }

        private void CommitDefaultDelay()
        {
            if (double.TryParse((AutoFeedDefaultDelayBox.Text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
            {
                AutoFeeder.DefaultDelaySeconds = sec;
            }
            AutoFeedDefaultDelayBox.Text = AutoFeedRuleVm.FormatDelay(AutoFeeder.DefaultDelaySeconds);
        }

        private void OnAutoFeedPresetClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: string tag } && double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
            {
                AutoFeeder.DefaultDelaySeconds = sec;
                AutoFeedDefaultDelayBox.Text = AutoFeedRuleVm.FormatDelay(AutoFeeder.DefaultDelaySeconds);
            }
        }

        private void OnAutoFeedAddKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                AddFromInput();
                e.Handled = true;
            }
        }

        private void OnAutoFeedAddClick(object sender, RoutedEventArgs e) => AddFromInput();

        private void AddFromInput()
        {
            string raw = (AutoFeedAddBox.Text ?? "").Trim();
            var ids = raw.Split(new[] { ',', '，', ' ', ';', '；', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s.Trim(), out int id) ? id : 0)
                .Where(id => id > 0)
                .ToList();
            if (ids.Count == 0)
            {
                Log("[自动放货] 请输入输送线设备号（支持逗号分隔多个，如 12015,32015）");
                return;
            }
            AutoFeeder.AddPoints(ids);
            AutoFeedAddBox.Text = "";
        }

        private void OnAutoFeedAddSelectedClick(object sender, RoutedEventArgs e)
        {
            if (Selected is not { } vm)
            {
                Log("[自动放货] 请先在表格中选中一行输送线");
                return;
            }
            if (AutoFeeder.AddPoints(new[] { vm.DeviceId }) == 0)
            {
                Log($"[自动放货] 点位 {vm.DeviceId} 已在列表中");
            }
        }

        private void OnAutoFeedTriggerAllClick(object sender, RoutedEventArgs e) => AutoFeeder.TriggerNow();

        private void OnAutoFeedTriggerOneClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: int deviceId })
            {
                AutoFeeder.TriggerNow(deviceId);
            }
        }

        private void OnAutoFeedRemoveClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: int deviceId })
            {
                AutoFeeder.RemovePoint(deviceId);
            }
        }

        private void OnAutoFeedChipClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: int deviceId } && _conveyors.FirstOrDefault(c => c.DeviceId == deviceId) is { } vm)
            {
                if (!_view.Contains(vm))
                {
                    SetStateFilter("all");
                    ConveyorSearchBox.Text = "";
                }
                Select(ConveyorGrid, vm);
            }
        }

        private void OnAutoFeedDetailsToggleChanged(object sender, RoutedEventArgs e)
        {
            if (AutoFeedDetailsPanel != null)
            {
                AutoFeedDetailsPanel.Visibility = VisibleIf(AutoFeedDetailsToggle.IsChecked == true);
            }
        }

        private void OnAutoFeedApplyDefaultAllClick(object sender, RoutedEventArgs e)
        {
            CommitDefaultDelay();
            AutoFeeder.ApplyDelayToAll(AutoFeeder.DefaultDelaySeconds);
        }

        private void OnAutoFeedClearAllClick(object sender, RoutedEventArgs e) => AutoFeeder.ClearAll();

        private void OnRuleDelayKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && sender is TextBox box)
            {
                box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                e.Handled = true;
            }
        }

        private void OnOpsAutoFeedToggleClick(object sender, RoutedEventArgs e)
        {
            if (Selected is not { } vm)
            {
                return;
            }
            if (AutoFeeder.TryGetRule(vm.DeviceId, out _))
            {
                AutoFeeder.RemovePoint(vm.DeviceId);
            }
            else
            {
                AutoFeeder.AddPoints(new[] { vm.DeviceId });
            }
        }

        // ===== 启停 =====

        private async void OnConveyorStartClick(object sender, RoutedEventArgs e) => await StartAsync();

        private void OnConveyorStopClick(object sender, RoutedEventArgs e) => Stop();

        private int RunMs => ParseInt(ConveyorRunBox, PlcConveyorFactory.DefaultRunMs, PlcConveyorFactory.MinRunMs, PlcConveyorFactory.MaxRunMs);

        private ConveyorTable.Defaults Defaults => new((ConveyorServerBox.Text ?? "").Trim(), ParseInt(ConveyorOffsetBox, 0, 0, int.MaxValue), ParseInt(ConveyorDbBox, 1, 1, 999));

        private List<ConveyorSpec> Generated =>
            ConveyorTable.Generate(Defaults, ParseInt(ConveyorStartIdBox, 12001, 1, 999999), ParseInt(ConveyorCountBox, 23, 1, 500));

        private async Task StartAsync()
        {
            var specs = Imported ?? Generated;
            if (specs.Any(s => s.Address.Server.Length == 0))
            {
                Log("连接名不能为空（对应 appsettings 的 Connections:OpcUa:{名字}）");
                return;
            }
            Stop();
            var project = ManualProject("PlcConveyor");
            var line = PlcConveyorFactory.CreateLine(ManualContext(project), specs, RunMs);
            ConveyorStartBtn.IsEnabled = false;
            await Fleet.StartAsync(OpcServerIdentities.Conveyor, project, manual: true, ParseInt(ConveyorPortBox, 55100, 1, 65535), new IOpcHost[] { line });
        }

        private void Stop()
        {
            if (Fleet.Stop(OpcServerIdentities.Conveyor) > 0)
            {
                Log("输送线 OPC 服务器已停止");
            }
        }

        // ===== 设备表导入 / 导出 =====

        /// <summary>导入的设备表；没启动时表格里改过的“下一节”一起带上</summary>
        private List<ConveyorSpec> Imported => _imported == null || IsRunning ? _imported
            : _imported.Zip(_conveyors, (spec, row) => spec with { Next = row.Device.Next }).ToList();

        /// <summary>没在跑时，把导入的设备表先列出来给人核对</summary>
        private void ShowPreview()
        {
            if (IsRunning)
            {
                return;
            }
            _conveyors.Clear();
            foreach (var spec in _imported ?? new List<ConveyorSpec>())
            {
                _conveyors.Add(new ConveyorVm(PlcConveyorFactory.Create(ManualContext(null), spec, RunMs), null, Log));
            }
        }

        private async void OnConveyorPasteClick(object sender, RoutedEventArgs e)
        {
            string text;
            try
            {
                text = Clipboard.GetText();
            }
            catch (System.Runtime.InteropServices.ExternalException ex)
            {
                Log($"剪贴板被别的程序占用：{ex.Message}");
                return;
            }
            var parsed = ConveyorTable.Parse(text, Defaults);
            if (parsed.Specs.Count == 0)
            {
                Log("剪贴板里没有设备行。先在 Excel 里复制这几列：设备号 / 连接名 / 读标签 / 写标签（第一列要是设备号，后三列可省）");
                return;
            }
            bool restart = IsRunning;
            _imported = parsed.Specs;
            Log($"已导入 {parsed.Specs.Count} 台输送线"
                + (parsed.Duplicates.Count > 0 ? $"（跳过设备号重复的 {string.Join("、", parsed.Duplicates)}）" : "")
                + (parsed.Shared > 0 ? $"（{parsed.Shared} 台和前面共用节点，正常）" : "")
                + (restart ? "，正在用新表重启 OPC 服务器……" : "，点「启动」开 OPC 服务器"));
            ShowPreview();
            RebuildFloorOptions();
            RefreshState();
            RefreshView(force: true);
            if (restart)
            {
                await StartAsync();
            }
        }

        private void OnConveyorClearImportClick(object sender, RoutedEventArgs e)
        {
            _imported = null;
            ShowPreview();
            RebuildFloorOptions();
            RefreshState();
            RefreshView(force: true);
            Log("已丢掉导入的设备表，下次启动按参数生成" + (IsRunning ? "（当前运行中的服务器不受影响）" : ""));
        }

        private void OnConveyorExportClick(object sender, RoutedEventArgs e)
        {
            var specs = _conveyors.Count > 0
                ? _conveyors.Select(c => new ConveyorSpec(c.DeviceId, new OpcAddress(c.Server, c.ReadTag, c.WriteTag))).ToList()
                : Generated;
            var dialog = new Microsoft.Win32.SaveFileDialog { FileName = "输送线设备表.csv", Filter = "CSV 文件|*.csv" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            {
                return;
            }
            try
            {
                System.IO.File.WriteAllText(dialog.FileName, ConveyorTable.ToCsv(specs), new System.Text.UTF8Encoding(true));
                Log($"已导出 {specs.Count} 台到 {dialog.FileName}");
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                Log($"导出失败：{ex.Message}（文件被 Excel 占用？）");
            }
        }

        // ===== 选中的一节 / 右键菜单 / 底部原始报文 =====

        private void OnConveyorActionClick(object sender, RoutedEventArgs e) => Act(Selected, (sender as Button)?.Tag as string);

        private void OnContextActionClick(object sender, RoutedEventArgs e)
        {
            if (Selected is not { } vm || sender is not MenuItem { Tag: string tag })
            {
                return;
            }
            switch (tag)
            {
                case "autofeed":
                    OnOpsAutoFeedToggleClick(sender, e);
                    break;
                case "cleardb1":
                    ClearZone(vm, feedback: false);
                    break;
                case "cleardb2":
                    ClearZone(vm, feedback: true);
                    break;
                default:
                    Act(vm, tag);
                    break;
            }
        }

        private void Act(ConveyorVm vm, string tag)
        {
            if (vm?.Line == null)
            {
                Log("先启动输送线，并在表里选中一行");
                return;
            }
            var device = vm.Device;
            switch (tag)
            {
                case "fault":
                    vm.Update(device.Fault);
                    Log($"输送线{device.DeviceId} 置故障（状态 30）");
                    break;
                case "clear":
                    vm.Update(device.ClearFault);
                    Log($"输送线{device.DeviceId} 清故障，回到空闲");
                    break;
                case "load":
                    vm.Update(() => device.HasCargo = !device.HasCargo);
                    Log($"输送线{device.DeviceId} 有货 → {(device.HasCargo ? "有" : "无")}");
                    break;
            }
            vm.Refresh();
            UpdateOpsPanel();
        }

        private void OnConveyorClearZoneClick(object sender, RoutedEventArgs e)
        {
            if (Selected is { } vm && sender is Button { Tag: string tag })
            {
                ClearZone(vm, feedback: tag == "db2");
            }
        }

        private void ClearZone(ConveyorVm vm, bool feedback)
        {
            if (vm?.Line is not { } line)
            {
                Log("先启动输送线，并在表里选中一行");
                return;
            }
            if (feedback)
            {
                vm.Update(vm.Device.ClearFeedback);
            }
            else
            {
                line.ClearWriteArea(vm.Device);
            }
            vm.Refresh();
            UpdateOpsPanel();
            Log($"输送线{vm.DeviceId}：已清除{(feedback ? "DB2（反馈区 PLC→WCS）" : "DB1（写区 WCS→PLC）")}");
        }

        private void OnOpsDb2KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                OnOpsWriteDb2Click(sender, e);
                e.Handled = true;
            }
        }

        private void OnOpsDb1KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                OnOpsWriteDb1Click(sender, e);
                e.Handled = true;
            }
        }

        private void OnOpsWriteDb2Click(object sender, RoutedEventArgs e)
        {
            if (Selected is { } vm)
            {
                vm.ReadAreaText = OpsDb2Box.Text;
                vm.Refresh();
                UpdateOpsPanel();
            }
        }

        private void OnOpsWriteDb1Click(object sender, RoutedEventArgs e)
        {
            if (Selected is { } vm)
            {
                vm.WriteAreaText = OpsDb1Box.Text;
                vm.Refresh();
                UpdateOpsPanel();
            }
        }

        // ===== --scenario / --control =====

        internal override string ScenarioKey => "conveyors";

        internal override Task ApplyScenarioAsync(JsonObject conveyors)
        {
            ConveyorPortBox.Text = Text(conveyors["port"], 55100);
            ConveyorServerBox.Text = Text(conveyors["server"], "S7 connection_19");
            ConveyorStartIdBox.Text = Text(conveyors["startId"], 12001);
            ConveyorCountBox.Text = Text(conveyors["count"], 23);
            ConveyorRunBox.Text = Text(conveyors["runMs"], 1500);
            return StartAsync();
        }

        internal override IReadOnlyCollection<string> InjectPrefixes => new[] { "conveyor" };

        /// <summary>args.device 指定哪一节</summary>
        internal override string Inject(string name, JsonObject args)
        {
            int device = (int?)args?["device"] ?? 0;
            if (_conveyors.FirstOrDefault(c => c.DeviceId == device) is not { } vm)
            {
                return $"没有输送线 {device}";
            }
            switch (name)
            {
                case "conveyor.cargo": vm.HasCargo = (bool?)args["on"] ?? true; break;
                case "conveyor.fault": Act(vm, "fault"); break;
                case "conveyor.clearFault": Act(vm, "clear"); break;
                default: return Unsupported(name);
            }
            return null;
        }
    }
}

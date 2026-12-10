using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Kean.Infrastructure.Network;
using Kean.Tools.RgvSimulatorGui.Rfid;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// RFID 读写器页：读写器取 RCS appsettings 的 Connections:Rfid，模拟器连现场真机，点「读卡」看读到的标签。
    /// 读卡用的是 RCS 的 RfidReaderClient（源码链接），流程同 RCS：停止 → 连续读 → 第一张或超时 → 停止。
    /// </summary>
    public partial class MainWindow
    {
        private readonly ObservableCollection<RfidVm> _rfids = new();

        private RfidVm SelectedRfid => RfidGrid.SelectedItem as RfidVm;

        private void InitRfid()
        {
            RfidGrid.ItemsSource = _rfids;
            RfidGrid.SelectionChanged += (_, __) => RefreshRfidStatus();
        }

        private void TickRfid()
        {
            foreach (var vm in _rfids)
            {
                vm.Refresh();
            }
        }

        private void RefreshRfidStatus()
        {
            RfidReadBtn.IsEnabled = SelectedRfid != null;
            RfidReadAllBtn.IsEnabled = _rfids.Count > 0;
            RfidEmptyHint.Visibility = _rfids.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RefreshRfidNavStatus()
        {
            RfidNavStatus.Text = _rfids.Count == 0 ? "未配置" : $"{_rfids.Count} 台 · {_rfids.Count(r => r.IsConnected)} 已连";
        }

        private string RfidLedState() => _rfids.Count == 0 ? "off"
            : _rfids.Any(r => r.Reading) ? "run"
            : _rfids.All(r => r.IsConnected) ? "ok" : "warn";

        /// <summary>按已加载项目的 Connections:Rfid 建读写器并连接（项目加载完自动调；没配就不建）</summary>
        private void StartRfid()
        {
            StopRfid();
            foreach (var project in Projects)
            {
                foreach (var (name, field) in project.RfidReaders)
                {
                    int colon = field.LastIndexOf(':');
                    string host = colon > 0 ? field[..colon] : field;
                    int port = colon > 0 && int.TryParse(field[(colon + 1)..], out int p) ? p : 8160;
                    var tester = new RfidReaderTester(name, host, port, Log);
                    string entries = string.Join(",", project.RfidEntriesOf(name));
                    _rfids.Add(new RfidVm(tester, field, entries) { Project = project.Name });
                    tester.Connect();
                    Log($"RFID {name}（入口 {(entries.Length > 0 ? entries : "—")}）：连 {field}");
                }
            }
            if (_rfids.Count > 0)
            {
                RfidGrid.SelectedIndex = 0;
            }
            RefreshStatus();
        }

        private void StopRfid()
        {
            foreach (var vm in _rfids)
            {
                vm.Tester.Dispose();
            }
            _rfids.Clear();
            RefreshStatus();
        }

        private async void OnRfidReadClick(object sender, RoutedEventArgs e)
        {
            if (SelectedRfid is RfidVm vm)
            {
                await ReadRfidAsync(new[] { vm });
            }
        }

        private async void OnRfidReadAllClick(object sender, RoutedEventArgs e) => await ReadRfidAsync(_rfids.ToList());

        private async Task ReadRfidAsync(IReadOnlyList<RfidVm> readers)
        {
            var protocol = (RfidProtocolBox.SelectedItem as ComboBoxItem)?.Tag as string == "6C" ? RfidTagProtocol.Epc : RfidTagProtocol.Gjb;
            var antennas = (RfidAntennaBox.Text ?? "1").Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s, out int n) ? n : 0).ToList();
            int timeout = Math.Clamp(ParseInt(RfidTimeoutBox.Text, 2000), 200, 30000);
            RfidReadBtn.IsEnabled = RfidReadAllBtn.IsEnabled = false;
            try
            {
                // 各台并行读；同一台的读卡在客户端里串行
                await Task.WhenAll(readers.Select(async vm =>
                {
                    if (vm.Tester.Busy)
                    {
                        return;
                    }
                    // 读到第一张后再收 300 ms，看天线前一共有几张
                    var outcome = await vm.Tester.ReadAsync(protocol, antennas, timeout, window: 300);
                    vm.Record(outcome);
                    Log(outcome.Success
                        ? $"RFID {vm.Device} 读到 {outcome.Text}（天线 {outcome.Antenna}，RSSI {outcome.Rssi}，{outcome.Elapsed} ms）" + (outcome.All.Count > 1 ? $"，天线前共 {outcome.All.Count} 张：{string.Join(",", outcome.All)}" : "")
                        : $"RFID {vm.Device} 没读到：{outcome.Message}");
                }));
            }
            finally
            {
                RefreshRfidStatus();
            }
        }
    }
}

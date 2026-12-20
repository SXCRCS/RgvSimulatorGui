using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 扫码器页：被动设备（OPC UA 30 字节，读写同一节点）。
    /// 只列项目里 Type=Scanner 的被动宿主；页面只做手动报码模拟，真实 PLC 的报码仍由设备自己上送。
    /// </summary>
    public partial class MainWindow
    {
        private readonly ObservableCollection<ScannerVm> _scanners = new();

        private ScannerVm SelectedScanner => ScannerGrid.SelectedItem as ScannerVm;

        private void InitScanner()
        {
            ScannerGrid.ItemsSource = _scanners;
            ScannerPicker.ItemsSource = _scanners;
            WirePicker(ScannerPicker, ScannerGrid);
            ScannerGrid.SelectionChanged += (_, __) => UpdateScannerButtons();
        }

        private int ScannerSessions(PassiveHost host) =>
            (_conveyorGroups.FirstOrDefault(g => g.Passives.Contains(host))?.Server.SessionCount
             ?? _opcGroups.FirstOrDefault(g => g.Passives.Contains(host))?.Server.SessionCount) ?? 0;

        /// <summary>项目里 Type=Scanner 的被动宿主同步成表格行；宿主换了就重建（重新加载项目后旧宿主会作废）</summary>
        private void SyncScannerRows()
        {
            var scannerIds = new HashSet<int>(Projects
                .SelectMany(p => p.Devices)
                .Where(d => string.Equals(d.Type, "Scanner", StringComparison.OrdinalIgnoreCase))
                .Select(d => d.Id));
            var wanted = new List<(PassiveHost Host, int Device)>();
            foreach (var (_, host) in AllPassives())
            {
                foreach (var (device, _) in host.Members)
                {
                    if (scannerIds.Contains(device))
                    {
                        wanted.Add((host, device));
                    }
                }
            }
            bool same = wanted.Count == _scanners.Count
                && wanted.Zip(_scanners, (want, vm) => ReferenceEquals(want.Host, vm.Host) && want.Device == vm.Device).All(x => x);
            if (same)
            {
                return;
            }
            string keep = SelectedScanner?.PickText;
            _scanners.Clear();
            foreach (var (host, device) in wanted)
            {
                _scanners.Add(new ScannerVm(host, device, Log, () => ScannerSessions(host)));
            }
            ScannerPicker.SelectedItem = _scanners.FirstOrDefault(s => s.PickText == keep) ?? _scanners.FirstOrDefault();
            UpdateScannerButtons();
        }

        private void UpdateScannerButtons()
        {
            bool has = _scanners.Count > 0;
            ScannerScanBtn.IsEnabled = has && SelectedScanner != null;
            ScannerClearBtn.IsEnabled = ScannerScanBtn.IsEnabled;
            ScannerEmptyHint.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>同步按钮 / 空表提示，定时器每拍也会调</summary>
        private void RefreshScannerStatus()
        {
            SyncScannerRows();
            UpdateScannerButtons();
        }

        private void RefreshScannerRows()
        {
            if (ScannerPage?.Visibility != Visibility.Visible)
            {
                return;
            }
            foreach (var scanner in _scanners)
            {
                scanner.Refresh();
            }
        }

        private void RefreshScannerNavStatus()
        {
            ScannerNavStatus.Text = _scanners.Count == 0
                ? "未启动"
                : $"{_scanners.Count} 台 · {_scanners.Count(s => s.IsConnected)} 已连";
            ScannerEndpointText.Text = _scanners.Count == 0
                ? "扫码器"
                : "运行中 · " + string.Join("；", _scanners.Select(s => s.TagSummary).Distinct());
        }

        private void OnScannerScanClick(object sender, RoutedEventArgs e)
        {
            if (SelectedScanner is not { } scanner)
            {
                Log("先选一台扫码器");
                return;
            }
            string error = scanner.SimulateScan(ScannerBarcodeBox.Text);
            if (error != null)
            {
                Log($"扫码器 {scanner.Device} 模拟扫码失败：{error}");
            }
            RefreshScannerRows();
            UpdateScannerButtons();
        }

        private void OnScannerClearClick(object sender, RoutedEventArgs e)
        {
            if (SelectedScanner is not { } scanner)
            {
                Log("先选一台扫码器");
                return;
            }
            scanner.Clear();
            RefreshScannerRows();
            UpdateScannerButtons();
        }
    }
}

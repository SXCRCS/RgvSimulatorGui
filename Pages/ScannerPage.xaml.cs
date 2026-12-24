using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Button = System.Windows.Controls.Button;

namespace Kean.Tools.RgvSimulatorGui.Pages
{
    /// <summary>
    /// 扫码器页：被动设备（OPC UA 30 字节，读写同一节点）。
    /// 只列项目里 Type=Scanner 的被动设备；页面只做手动报码模拟，真实 PLC 的报码仍由设备自己上送。
    /// </summary>
    public partial class ScannerPage : DevicePage
    {
        private readonly ObservableCollection<ScannerVm> _scanners = new();
        private readonly List<double> _trend = new();

        internal ScannerPage(PageServices services) : base(services, new NavItemVm("扫码器", "未启动", "扫码器（被动设备，OPC UA 30 字节，DB2 读写同一节点）：输入条码后点「模拟扫码」写 b0=1"))
        {
            InitializeComponent();
            ScannerKpis.ItemsSource = Kpis;
            ScannerGrid.ItemsSource = ScannerPicker.ItemsSource = _scanners;
            WirePicker(ScannerPicker, ScannerGrid);
            ScannerGrid.SelectionChanged += (_, _) => ScannerScanBtn.IsEnabled = ScannerClearBtn.IsEnabled = Selected != null;
        }

        internal IReadOnlyList<ScannerVm> Items => _scanners;

        private ScannerVm Selected => ScannerGrid.SelectedItem as ScannerVm;

        internal override bool HasDevices => _scanners.Count > 0;

        internal override void OnFleetChanged()
        {
            var wanted = Fleet.Of<PassiveHost>()
                .SelectMany(r => r.Host.Members.Where(m => IsScanner(r.Station.Project, m.Id)).Select(m => (r.Host, m.Id, r.Station)))
                .OrderBy(w => w.Id)
                .ToList();
            if (wanted.Select(w => (w.Host, w.Id)).SequenceEqual(_scanners.Select(s => (s.Host, s.Device))))
            {
                return;
            }
            _scanners.Clear();
            foreach (var (host, device, station) in wanted)
            {
                _scanners.Add(new ScannerVm(host, device, Log, () => station.SessionCount));
            }
            Nav.Badge = _scanners.Count > 0 ? _scanners.Count.ToString() : "";
            SelectFirst(ScannerGrid);
            ScannerEmptyHint.Visibility = VisibleIf(_scanners.Count == 0);

            static bool IsScanner(SimProject project, int device) =>
                project?.Devices.Any(d => d.Id == device && string.Equals(d.Type, "Scanner", StringComparison.OrdinalIgnoreCase)) == true;
        }

        internal override void OnTick()
        {
            _trend.Add(_scanners.Count(s => s.Flag == 1));
            if (_trend.Count > 80)
            {
                _trend.RemoveAt(0);
            }
            Nav.Status = _scanners.Count == 0 ? "未启动" : $"{_scanners.Count} 台 · {_scanners.Count(s => s.IsConnected)} 已连";
            Nav.Led = _scanners.Count == 0 ? "off"
                : _scanners.Any(s => s.Flag == 1) ? "run"
                : _scanners.Any(s => s.IsConnected) ? "ok" : "warn";
        }

        internal override void Render()
        {
            foreach (var scanner in _scanners)
            {
                scanner.Refresh();
            }
            int n = _scanners.Count, linked = _scanners.Count(s => s.IsConnected);
            int reporting = _scanners.Count(s => s.Flag == 1), acked = _scanners.Count(s => s.Flag == 2);
            ScannerEndpointText.Text = n == 0 ? "OPC UA 30B · 未启动" : $"{n} 台运行中";
            ShowKpis(_trend,
                ("扫码器", $"{n}", "台", ""),
                ("已连接", $"{linked}", $"/ {n}", Tone(linked, "ok")),
                ("报码中", $"{reporting}", "", Tone(reporting, "run")),
                ("已应答", $"{acked}", "", Tone(acked, "ok")));
        }

        private void OnScannerScanClick(object sender, RoutedEventArgs e)
        {
            if (Selected is not { } scanner)
            {
                Log("先选一台扫码器");
                return;
            }
            if (scanner.SimulateScan(ScannerBarcodeBox.Text) is { } error)
            {
                Log($"扫码器 {scanner.Device} 模拟扫码失败：{error}");
                return;
            }
            if (ScannerAutoIncToggle.IsChecked == true)
            {
                ScannerBarcodeBox.Text = IncrementBarcode(ScannerBarcodeBox.Text);
            }
            Render();
        }

        private static string IncrementBarcode(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
            int end = text.Length;
            int start = end;
            while (start > 0 && char.IsDigit(text[start - 1]))
            {
                start--;
            }
            if (start == end)
            {
                return text;
            }
            string num = text[start..end];
            if (!long.TryParse(num, out long val))
            {
                return text;
            }
            return text[..start] + (val + 1).ToString().PadLeft(num.Length, '0');
        }

        private void OnScannerClearClick(object sender, RoutedEventArgs e)
        {
            if (Selected is not { } scanner)
            {
                Log("先选一台扫码器");
                return;
            }
            scanner.Clear();
            Render();
        }
    }
}

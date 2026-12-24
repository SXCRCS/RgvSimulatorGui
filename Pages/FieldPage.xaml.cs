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
using System.Windows.Data;
using Kean.Tools.RgvSimulatorGui.Protocol;

namespace Kean.Tools.RgvSimulatorGui.Pages
{
    /// <summary>字段表页：按协议字段表列出一台在跑设备的全部字段，可手改的直接改。读写都走 Core 的 <see cref="IFieldAccess"/>，新增设备种类不用改这里</summary>
    public partial class FieldPage : AppPage
    {
        private static readonly Dictionary<string, string> BehaviorNames = new()
        {
            [nameof(ZhishiRgv)] = "智世车",
            [nameof(ShicangRgv)] = "世仓车",
            [nameof(GalaxisShuttle)] = "穿梭板",
            [nameof(SingleShuttle)] = "单工位穿梭车",
            [nameof(PlcRgv)] = "RGV",
            [nameof(ZhishiHoist)] = "提升机",
            [nameof(PlcElevator)] = "标准提升机",
            [nameof(PlcConveyor)] = "输送线",
            [nameof(Passive)] = "被动设备"
        };

        /// <summary>下拉框的一项</summary>
        private sealed record Source(string Label, IFieldAccess Device)
        {
            public override string ToString() => Label;
        }

        // 反馈、命令分两栏：两个列表各自按搜索框过滤
        private readonly ObservableCollection<FieldRowVm> _feedbackRows = new();
        private readonly ObservableCollection<FieldRowVm> _commandRows = new();
        private Source _source;
        private bool _editing;        // 正在编辑单元格时不回显，免得把输入顶回去

        internal FieldPage(PageServices services) : base(services, new NavItemVm("字段表", "按协议字段看 / 改", "按字段表自动列出每台在跑设备的全部字段，可手改的字段直接改"))
        {
            InitializeComponent();
            FeedbackList.ItemsSource = _feedbackRows;
            CommandList.ItemsSource = _commandRows;
            foreach (var rows in new[] { _feedbackRows, _commandRows })
            {
                bool isFeedback = ReferenceEquals(rows, _feedbackRows);
                CollectionViewSource.GetDefaultView(rows).Filter = item => item is FieldRowVm row
                    && row.Matches(Keyword, isFeedback && OnlyEditable, OnlyNonZero);
            }
        }

        private string Keyword => (FieldSearchBox?.Text ?? "").Trim();

        private bool OnlyEditable => FieldEditableOnlyToggle?.IsChecked == true;

        private bool OnlyNonZero => FieldNonZeroToggle?.IsChecked == true;

        private static readonly string[] BehaviorOrder =
        {
            nameof(PlcConveyor),
            nameof(GalaxisShuttle),
            nameof(SingleShuttle),
            nameof(PlcElevator),
            nameof(ZhishiHoist),
            nameof(ZhishiRgv),
            nameof(ShicangRgv),
            nameof(PlcRgv),
            nameof(Passive)
        };

        private static int BehaviorRank(string behavior)
        {
            int idx = Array.IndexOf(BehaviorOrder, behavior);
            return idx >= 0 ? idx : BehaviorOrder.Length;
        }

        /// <summary>设备清单变了就刷新下拉框；选中的那台还在就保持选中</summary>
        internal override void OnFleetChanged()
        {
            var sources = Fleet.Of<IFieldAccess>().Select(r => (r.Label, Device: r.Host))
                .Concat(Fleet.Of<ConveyorLine>().SelectMany(r => r.Host.Fields.Select(f => (r.Label, Device: f))))
                .OrderBy(s => s.Label, NaturalComparer.Instance)
                .ThenBy(s => BehaviorRank(s.Device.Behavior))
                .ThenBy(s => s.Device is PassiveHost p && p.Members.Count > 0 ? p.Members.Min(m => m.Id) : s.Device.Device)
                .Select(s => new Source($"{s.Label} · {Describe(s.Device)}", s.Device))
                .ToList();
            string keep = _source?.Label;
            FieldDeviceBox.ItemsSource = sources;
            FieldDeviceBox.SelectedItem = sources.FirstOrDefault(s => s.Label == keep) ?? sources.FirstOrDefault();
            FieldEmptyHint.Visibility = sources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Nav.Led = sources.Count > 0 ? "ok" : "off";
        }

        private static string Describe(IFieldAccess device)
        {
            string kind = BehaviorNames.GetValueOrDefault(device.Behavior, device.Behavior);
            // 几台被动设备（安全门）可能共用一个读标签，合成一项
            return device is PassiveHost passive
                ? $"{kind} {string.Join("/", passive.Members.Select(m => m.Id).OrderBy(id => id))}（{passive.Name}）"
                : $"{kind} {device.Device}";
        }

        private void OnFieldSearchChanged(object sender, TextChangedEventArgs e)
        {
            RefreshFilter();
        }

        private void OnFieldFilterChanged(object sender, RoutedEventArgs e)
        {
            RefreshFilter();
        }

        private void RefreshFilter()
        {
            CollectionViewSource.GetDefaultView(_feedbackRows).Refresh();
            CollectionViewSource.GetDefaultView(_commandRows).Refresh();
            RefreshCounts();
        }

        private void RefreshCounts()
        {
            FeedbackCountText.Text = $"{Count(_feedbackRows, true)} · {_feedbackRows.Count(r => r.Editable)} 个可改";
            CommandCountText.Text = Count(_commandRows, false);

            string Count(IReadOnlyCollection<FieldRowVm> rows, bool isFeedback)
            {
                int shown = rows.Count(r => r.Matches(Keyword, isFeedback && OnlyEditable, OnlyNonZero));
                return shown == rows.Count ? $"{rows.Count} 个字段" : $"{shown} / {rows.Count} 个字段";
            }
        }

        /// <summary>字段在报文里的位置：Modbus 写寄存器地址，字节报文写字节偏移；位字段加 .位号</summary>
        private static string OffsetOf(ProtocolTable table, FrameLayout layout, ProtocolField field)
        {
            int at = table.IsModbus ? layout.Address + field.At : field.At;
            return field.IsBit ? $"{at}.{field.Bit}" : at.ToString();
        }

        /// <summary>栏标题旁的报文范围说明</summary>
        private static string LayoutOf(ProtocolTable table, FrameLayout layout) => table.IsModbus
            ? $"寄存器 {layout.Address}–{layout.Address + layout.Count - 1}"
            : $"{layout.Length} 字节";

        private void OnFieldDeviceChanged(object sender, SelectionChangedEventArgs e)
        {
            _source = FieldDeviceBox.SelectedItem as Source;
            _editing = false;
            _feedbackRows.Clear();
            _commandRows.Clear();
            if (_source == null)
            {
                FieldTitle.Text = "字段表";
                FeedbackLayoutText.Text = CommandLayoutText.Text = "";
                RefreshCounts();
                return;
            }
            // 按字段表自动生成：左栏反馈区（可改的值是小输入框），右栏命令区（只读，显示 WCS 最近写进来的一帧）
            var table = _source.Device.Table;
            foreach (var field in table.Feedback.Fields)
            {
                _feedbackRows.Add(new FieldRowVm("反馈", field, OffsetOf(table, table.Feedback, field), _source.Device.EditableFields.Contains(field.Key), Set));
            }
            foreach (var field in table.Command.Fields)
            {
                _commandRows.Add(new FieldRowVm("命令", field, OffsetOf(table, table.Command, field), false, null));
            }
            FieldTitle.Text = $"{_source.Label} · 字段表 {table.Name}";
            FeedbackLayoutText.Text = LayoutOf(table, table.Feedback);
            CommandLayoutText.Text = LayoutOf(table, table.Command);
            FeedbackLayoutText.ToolTip = table.Feedback.Node;
            CommandLayoutText.ToolTip = table.Command.Node;
            RefreshCounts();
            Render();
        }

        private string Set(string field, long value)
        {
            string error = _source.Device.SetField(field, value);
            if (error == null)
            {
                Log($"{_source.Label} 字段 {field} 手改 → {value}");
            }
            return error;
        }

        /// <summary>把 Core 的当前值读回来</summary>
        internal override void Render()
        {
            if (_source == null || _editing)
            {
                return;
            }
            var (feedback, command) = _source.Device.ReadFields();
            Show(_feedbackRows, feedback);
            Show(_commandRows, command);
            // 没有命令可显示：右栏换成空状态提示
            CommandEmptyHint.Visibility = command == null ? Visibility.Visible : Visibility.Collapsed;
            CommandScroll.Visibility = command == null ? Visibility.Collapsed : Visibility.Visible;
            CommandEmptyText.Text = _source.Device.EchoesCommand
                ? "还没收到 WCS 写入的命令"
                : "这类设备不回显命令区\n（WCS 写了什么看设备页的「最近写入」列或报文追踪）";
            FieldErrorText.Text = _feedbackRows.Select(r => r.Error).FirstOrDefault(e => !string.IsNullOrEmpty(e)) ?? "";

            static void Show(IEnumerable<FieldRowVm> rows, Fields fields)
            {
                foreach (var row in rows)
                {
                    row.Show(fields?.GetValueOrDefault(row.Field.Key));
                }
            }
        }

        private void OnFieldBoxGotFocus(object sender, RoutedEventArgs e)
        {
            _editing = true;
            if (sender is TextBox { DataContext: FieldRowVm row })
            {
                row.Error = null;   // 重新改了，上次的错误不再显示
            }
        }

        private void OnFieldBoxLostFocus(object sender, RoutedEventArgs e)
        {
            _editing = false;
            Render();
        }

        private void OnFieldBoxKeyDown(object sender, KeyEventArgs e)
        {
            // 回车即提交：焦点移走，绑定在失去焦点时写回
            if (e.Key == Key.Enter && sender is TextBox box)
            {
                box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                e.Handled = true;
            }
        }
    }
}

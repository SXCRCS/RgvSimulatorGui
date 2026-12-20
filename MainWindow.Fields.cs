using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Kean.Tools.RgvSimulatorGui.Protocol;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>字段表页的一行：字段表里的一个字段（反馈区或命令区）。值只从 Core 读回来；改值经行为类的 <see cref="IFieldEditable"/></summary>
    internal sealed class FieldRowVm : INotifyPropertyChanged
    {
        private readonly Func<string, long, string> _set;   // 返回错误文字，null = 成功
        private string _value = "";

        public FieldRowVm(string section, ProtocolField field, string offset, bool editable, Func<string, long, string> set)
        {
            Section = section;
            Field = field;
            OffsetText = offset;
            Editable = editable && set != null && field.Type is not ("ascii" or "bytes" or "f32" or "f64");
            _set = set;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public string Section { get; }
        public ProtocolField Field { get; }
        public string Name => Field.Name;
        public string TypeText => Field.IsBit ? $"bit{Field.Bit}" : Field.Count > 1 ? $"{Field.Type}[{Field.Count}]" : Field.Type;
        public string Note => Field.Note ?? "";
        public bool Editable { get; }
        public bool ReadOnly => !Editable;

        /// <summary>在报文里的位置：Modbus 是寄存器地址，字节报文是字节偏移；位字段带 .位号</summary>
        public string OffsetText { get; }

        public string ValueTip => Editable ? "改完回车或点别处生效"
            : _value == "—" ? "这台设备的行为没有给这个字段赋值" : null;

        /// <summary>搜索框过滤：字段名或说明里含关键字</summary>
        public bool Matches(string keyword) => string.IsNullOrEmpty(keyword)
            || Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
            || Note.Contains(keyword, StringComparison.OrdinalIgnoreCase);

        /// <summary>显示的值；可改的行输入十进制整数（bit 字段 0 / 1）</summary>
        public string Value
        {
            get => _value;
            set
            {
                if (!Editable || value == _value)
                {
                    return;
                }
                if (!long.TryParse((value ?? "").Trim(), out var number))
                {
                    Error = $"{Name}：要填整数";
                    Raise(nameof(Value));
                    return;
                }
                Error = _set(Field.Key, number);
                Raise(nameof(Value));
            }
        }

        /// <summary>最近一次手改的错误（空 = 没有），页面底部显示</summary>
        public string Error { get; set; }

        /// <summary>从 Core 读回来的值（只读回显）</summary>
        public void Show(object value)
        {
            string text = value switch
            {
                null => Editable ? "" : "—",
                bool b => b ? "1" : "0",
                byte[] bytes => string.Join(",", bytes),
                _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)
            };
            if (text != _value)
            {
                _value = text;
                Raise(nameof(Value));
                Raise(nameof(ValueTip));
            }
        }

        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>字段表页的数据源：一台在跑的设备。读取、手改都走 Core 的锁</summary>
    internal sealed class FieldSource
    {
        public string Label { get; init; }
        public ProtocolTable Table { get; init; }

        /// <summary>读一份反馈（按行为类 Fill）和最近一条命令（可能为 null）</summary>
        public Func<(Fields Feedback, Fields Command)> Read { get; init; }

        /// <summary>可手改的字段名；手改函数返回错误文字（null = 成功）</summary>
        public IReadOnlyCollection<string> Editable { get; init; }
        public Func<string, long, string> Set { get; init; }

        /// <summary>Read 能读回 WCS 最近写的命令（世仓车、输送线）；其他设备命令区一直是空的</summary>
        public bool CommandEcho { get; init; }

        public override string ToString() => Label;
    }

    public partial class MainWindow
    {
        // yzc 反馈、命令分两栏：两个列表各自按搜索框过滤
        private readonly ObservableCollection<FieldRowVm> _feedbackRows = new();
        private readonly ObservableCollection<FieldRowVm> _commandRows = new();
        private IEnumerable<FieldRowVm> AllFieldRows => _feedbackRows.Concat(_commandRows);

        /// <summary>构造时调：两栏接上数据和过滤</summary>
        private void InitFieldPage()
        {
            FeedbackList.ItemsSource = _feedbackRows;
            CommandList.ItemsSource = _commandRows;
            foreach (var rows in new[] { _feedbackRows, _commandRows })
            {
                System.Windows.Data.CollectionViewSource.GetDefaultView(rows).Filter =
                    item => item is FieldRowVm row && row.Matches((FieldSearchBox.Text ?? "").Trim());
            }
        }

        private void OnFieldSearchChanged(object sender, TextChangedEventArgs e)
        {
            if (FeedbackList == null)
            {
                return;
            }
            System.Windows.Data.CollectionViewSource.GetDefaultView(_feedbackRows).Refresh();
            System.Windows.Data.CollectionViewSource.GetDefaultView(_commandRows).Refresh();
            RefreshFieldCounts();
        }

        private void RefreshFieldCounts()
        {
            string keyword = (FieldSearchBox.Text ?? "").Trim();
            FeedbackCountText.Text = Count(_feedbackRows, true);
            CommandCountText.Text = Count(_commandRows, false);

            string Count(IReadOnlyCollection<FieldRowVm> rows, bool showEditable)
            {
                int shown = rows.Count(r => r.Matches(keyword));
                string text = shown == rows.Count ? $"{rows.Count} 个字段" : $"{shown} / {rows.Count} 个字段";
                return showEditable ? $"{text} · {rows.Count(r => r.Editable)} 个可改" : text;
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
        private FieldSource _fieldSource;
        private bool _fieldEditing;        // 正在编辑单元格时不回显，免得把输入顶回去
        private string _fieldDevicesKey = "";

        /// <summary>当前在跑的全部设备（智世车、世仓车、提升机、输送线）各一个字段源</summary>
        private List<FieldSource> BuildFieldSources()
        {
            var list = new List<FieldSource>();
            var catalog = ProtocolCatalog.Current;
            if (catalog == null)
            {
                return list;
            }
            foreach (var car in _cars)
            {
                var host = car.Host;
                list.Add(new FieldSource
                {
                    Label = $"{car.Project} · 智世车 {car.Device}",
                    Table = host.Table,
                    Read = () => ReadModbus(host),
                    Editable = host.Behavior.EditableFields,
                    Set = (field, value) => SetField(host, host.Behavior, field, value)
                });
            }
            foreach (var car in _hfflCars)
            {
                var host = car.Host;
                list.Add(new FieldSource
                {
                    Label = $"{car.Project} · 世仓车 {car.Device}",
                    Table = host.Table,
                    CommandEcho = true,
                    Read = () => host.Read(b => (b.FeedbackFields(), host.LastCommandFrame is { } frame ? host.Table.Command.Decode(frame) : null)),
                    Editable = host.Behavior.EditableFields,
                    Set = (field, value) => SetField(host, host.Behavior, field, value)
                });
            }
            foreach (var vm in _galaxisCars)
            {
                var host = vm.Host;
                list.Add(new FieldSource
                {
                    Label = $"{vm.Project} · 穿梭板 {vm.Device}",
                    Table = host.Table,
                    CommandEcho = true,
                    // 反馈取最近一帧实际发出的心跳（报文号、设备号这些宿主填的也看得到）；还没发过就按行为类现填
                    Read = () => host.Read(b => (host.LastFeedbackFrame is { } sent ? host.Table.Feedback.Decode(sent) : b.FeedbackFields(),
                        host.LastCommandFrame is { } frame ? host.Table.Command.Decode(frame) : null)),
                    Editable = host.Behavior.EditableFields,
                    Set = (field, value) => SetField(host, host.Behavior, field, value)
                });
            }
            foreach (var vm in _singleShuttles)
            {
                var host = vm.Host;
                list.Add(new FieldSource
                {
                    Label = $"{vm.Project} · 单工位穿梭车 {vm.Device}",
                    Table = host.Table,
                    CommandEcho = true,
                    Read = () => host.Read(b => (b.FeedbackFields(), host.LastCommandFrame is { } frame ? host.Table.Command.Decode(frame) : null)),
                    Editable = host.Behavior.EditableFields,
                    Set = (field, value) => SetField(host, host.Behavior, field, value)
                });
            }
            foreach (var hoist in _hoists)
            {
                var host = hoist.Host;
                list.Add(new FieldSource
                {
                    Label = $"{hoist.Project} · 提升机 {hoist.Device}",
                    Table = host.Table,
                    Read = () => ReadModbus(host),
                    Editable = host.Behavior.EditableFields,
                    Set = (field, value) => SetField(host, host.Behavior, field, value)
                });
            }
            foreach (var conveyor in _conveyors)
            {
                var device = conveyor.Device;
                if (GroupOf(device)?.Line is { } line)
                {
                    list.Add(new FieldSource
                    {
                        Label = $"{conveyor.Project} · 输送线 {conveyor.DeviceId}",
                        Table = device.Table ?? catalog.PlcConveyor,
                        CommandEcho = true,
                        Read = () => line.Read(() => (device.FeedbackFields(),
                            device.LastWrittenBytes is { Length: > 0 } bytes ? (device.Table ?? catalog.PlcConveyor).Command.Decode(Pad(bytes, (device.Table ?? catalog.PlcConveyor).Command.FrameBytes)) : null)),
                        Editable = device.EditableFields,
                        Set = (field, value) =>
                        {
                            string error = null;
                            line.Update(device, () => device.TrySetField(field, value, out error));
                            return error;
                        }
                    });
                }
            }
            AddPassiveFieldSources(list);
            AddHandshakeFieldSources(list);
            AddElevatorFieldSources(list);
            return list;

            static (Fields, Fields) ReadModbus<T>(ModbusDeviceHost<T> host) where T : IDeviceBehavior
            {
                var fields = host.Read(b =>
                {
                    var f = new Fields();
                    b.Fill(f);
                    return f;
                });
                return (fields, null);
            }
        }

        /// <summary>不足字段表长度的帧补 0（短帧也能按字段表解）</summary>
        private static byte[] Pad(byte[] frame, int length)
        {
            if (frame.Length >= length)
            {
                return frame;
            }
            var padded = new byte[length];
            Array.Copy(frame, padded, frame.Length);
            return padded;
        }

        private string SetField<T>(DeviceHost<T> host, T behavior, string field, long value) where T : IDeviceBehavior, IFieldEditable
        {
            string error = null;
            host.Update(b => b.TrySetField(field, value, out error));
            if (error == null)
            {
                Log($"设备{host.Device} 字段 {field} 手改 → {value}");
            }
            return error;
        }

        /// <summary>设备清单变了（启动 / 停止 / 增减）就刷新下拉框；选中的设备没了就清空</summary>
        private void RefreshFieldDevices()
        {
            if (FieldPage == null)
            {
                return;
            }
            var sources = BuildFieldSources();
            string key = string.Join("|", sources.Select(s => s.Label));
            if (key == _fieldDevicesKey)
            {
                return;
            }
            _fieldDevicesKey = key;
            string keep = (FieldDeviceBox.SelectedItem as FieldSource)?.Label;
            FieldDeviceBox.ItemsSource = sources;
            FieldDeviceBox.SelectedItem = sources.FirstOrDefault(s => s.Label == keep) ?? sources.FirstOrDefault();
            FieldEmptyHint.Visibility = sources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnFieldDeviceChanged(object sender, SelectionChangedEventArgs e)
        {
            _fieldSource = FieldDeviceBox.SelectedItem as FieldSource;
            _feedbackRows.Clear();
            _commandRows.Clear();
            if (_fieldSource == null)
            {
                FieldTitle.Text = "字段表";
                FeedbackLayoutText.Text = CommandLayoutText.Text = "";
                RefreshFieldCounts();
                return;
            }
            // yzc 列按字段表自动生成：左栏反馈区（可改的值是小输入框），右栏命令区（只读，显示 WCS 最近写进来的一帧）
            var table = _fieldSource.Table;
            var editable = new HashSet<string>(_fieldSource.Editable ?? Array.Empty<string>());
            foreach (var field in table.Feedback.Fields)
            {
                _feedbackRows.Add(new FieldRowVm("反馈", field, OffsetOf(table, table.Feedback, field), editable.Contains(field.Key), _fieldSource.Set));
            }
            foreach (var field in table.Command.Fields)
            {
                _commandRows.Add(new FieldRowVm("命令", field, OffsetOf(table, table.Command, field), false, null));
            }
            FieldTitle.Text = $"{_fieldSource.Label} · 字段表 {table.Name}";
            FeedbackLayoutText.Text = LayoutOf(table, table.Feedback);
            CommandLayoutText.Text = LayoutOf(table, table.Command);
            FeedbackLayoutText.ToolTip = table.Feedback.Node;
            CommandLayoutText.ToolTip = table.Command.Node;
            RefreshFieldCounts();
            RefreshFieldValues();
        }

        /// <summary>界面定时器调：把 Core 的当前值读回来</summary>
        private void RefreshFieldValues()
        {
            if (FieldPage == null || FieldPage.Visibility != Visibility.Visible || _fieldSource == null || _fieldEditing)
            {
                return;
            }
            var (feedback, command) = _fieldSource.Read();
            foreach (var row in _feedbackRows)
            {
                row.Show(feedback != null && feedback.TryGetValue(row.Field.Key, out var v) ? v : null);
            }
            foreach (var row in _commandRows)
            {
                row.Show(command != null && command.TryGetValue(row.Field.Key, out var v) ? v : null);
            }
            // 没有命令可显示：右栏换成空状态提示
            bool noCommand = command == null;
            CommandEmptyHint.Visibility = noCommand ? Visibility.Visible : Visibility.Collapsed;
            CommandScroll.Visibility = noCommand ? Visibility.Collapsed : Visibility.Visible;
            CommandEmptyText.Text = _fieldSource.CommandEcho
                ? "还没收到 WCS 写入的命令"
                : "这类设备不回显命令区\n（WCS 写了什么看设备页的「最近写入」列或报文追踪）";
            var error = AllFieldRows.Select(r => r.Error).FirstOrDefault(e => !string.IsNullOrEmpty(e));
            FieldErrorText.Text = error ?? "";
        }

        private void OnFieldBoxGotFocus(object sender, RoutedEventArgs e) => _fieldEditing = true;

        private void OnFieldBoxLostFocus(object sender, RoutedEventArgs e)
        {
            _fieldEditing = false;
            if (sender is TextBox box && box.DataContext is FieldRowVm row)
            {
                row.Error = null;
            }
            RefreshFieldValues();
        }

        private void OnFieldBoxKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            // 回车即提交：焦点移走，绑定在失去焦点时写回
            if (e.Key == System.Windows.Input.Key.Enter && sender is TextBox box)
            {
                box.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.Next));
                e.Handled = true;
            }
        }

        // ===== 联动规则页：只读 Core 的规则引擎状态 =====

        private string _ruleShown = "";

        private void RefreshRulePanel()
        {
            if (RulePage == null || RulePage.Visibility != Visibility.Visible)
            {
                return;
            }
            var engines = Worlds().Select(w => w.Engine).ToList();
            if (engines.Count == 0)
            {
                RuleSummaryText.Text = "没有加载 project.json，交互层未启用";
                return;
            }
            // 每个项目一个规则引擎（规则不跨项目），这里合起来显示
            var instances = engines.SelectMany(e => e.Instances).ToList();
            var alarms = engines.SelectMany(e => e.RecentAlarms).ToList();
            // 内容没变就不换数据源，免得 250 ms 一刷把选中行和滚动位置顶掉
            string key = string.Join("\n", instances.Select(i => $"{i.Id}|{i.Rule}|{i.Device}|{i.Step}|{i.Waiting}")) + "\n#" + string.Join("\n", alarms);
            if (key == _ruleShown)
            {
                return;
            }
            _ruleShown = key;
            RuleSummaryText.Text = string.Join("；", (ProjectSet.Current?.Projects ?? Array.Empty<SimProject>()).Where(p => p.World != null)
                .Select(p => $"{p.Name}：{p.World.Engine.Rules.Rules.Count} 条规则 · {p.World.Engine.Instances.Count} 个实例")) + $" · 最近告警 {alarms.Count} 条";
            RuleGrid.ItemsSource = instances;
            RuleEmptyHint.Visibility = instances.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            RuleAlarmBox.Text = string.Join(Environment.NewLine, alarms);
            RuleAlarmBox.Visibility = alarms.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            RuleNoAlarmText.Visibility = alarms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}

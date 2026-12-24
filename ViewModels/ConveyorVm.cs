using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>输送线一行的视图模型（只读回显；改标签要靠重新生成/导入重建）</summary>
    internal sealed class ConveyorVm : INotifyPropertyChanged
    {
        private readonly PlcConveyor _device;
        private readonly Action<string> _log;
        private string _shownReadArea;    // 上次显示过的两列字节，值没变就不通知（否则 250ms 一刷新会把正在输入的内容顶回去）
        private string _shownWriteArea;
        private string _shownNext;

        /// <param name="line">所在的输送线组；null = 还没启动的导入预览，改动只落在这一行上</param>
        public ConveyorVm(PlcConveyor device, ConveyorLine line, Action<string> log)
        {
            _device = device;
            Line = line;
            _log = log;
        }

        public ConveyorLine Line { get; }

        /// <summary>改这一节的状态：在输送线锁里改并推帧</summary>
        public void Update(Action change)
        {
            if (Line != null)
            {
                Line.Update(_device, change);
            }
            else
            {
                change();
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public PlcConveyor Device => _device;

        /// <summary>归属项目（界面“项目”列）；手工建的标“（手工）”</summary>
        public string Project { get; init; } = "";
        public int DeviceId => _device.DeviceId;
        public string Server => _device.Server;
        public string ReadTag => _device.ReadTag;
        public string WriteTag => _device.WriteTag;
        public string ReadTagSortKey => NaturalSort.Key(ReadTag);
        public string WriteTagSortKey => NaturalSort.Key(WriteTag);
        public string ServerSortKey => NaturalSort.Key(Server);
        public byte State => _device.State;
        public int StateSort => NaturalSort.StateOrder(StateKind) * 1000 + _device.State;
        public ushort Instruction => _device.Instruction;
        public bool HasCargo
        {
            get => _device.HasCargo;
            set
            {
                if (_device.HasCargo == value)
                {
                    return;
                }
                Update(() => _device.HasCargo = value);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasCargo)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CargoText)));
            }
        }
        public string CargoText => _device.HasCargo ? "有货" : "—";
        /// <summary>货在本节上的位置（0–100）</summary>
        public double Progress => Math.Round(_device.Progress);
        public string ProgressText => _device.HasCargo || _device.Progress > 0 ? $"{Progress:0}%" : "";
        public int Destination => _device.Destination;
        public string DestinationText => _device.Destination > 0 ? _device.Destination.ToString() : "—";
        public int FloorNumber => _device.DeviceId >= 10000 ? _device.DeviceId / 10000 : int.MaxValue;
        public string FloorGroup => _device.DeviceId >= 10000 ? $"{_device.DeviceId / 10000}F" : "其他";
        public int Next => _device.Next;

        /// <summary>是否已加入自动放货列表（由 ConveyorPage 同步）</summary>
        public bool IsAutoFeed { get; private set; }
        public string AutoFeedText { get; private set; } = "—";
        public string AutoFeedKind { get; private set; } = "idle";
        public double AutoFeedSort { get; private set; } = double.MaxValue;

        /// <summary>行级语义色调：fault / run / wait / cargo / ""</summary>
        public string RowTone => StateKind switch
        {
            "fault" => "fault",
            "run" => "run",
            "wait" => "wait",
            _ when _device.HasCargo => "cargo",
            _ => ""
        };

        /// <summary>「活跃置顶」排序优先级：故障 0 &lt; 运行/等待 1 &lt; 有货 2 &lt; 自动放货点 3 &lt; 空闲 4</summary>
        public int SortPriority => StateKind switch
        {
            "fault" => 0,
            "run" or "wait" => 1,
            _ when _device.HasCargo => 2,
            _ when IsAutoFeed => 3,
            _ => 4
        };

        public bool HasFault => StateKind == "fault";

        public void SetAutoFeedState(bool configured, string text, string kind, double sortValue = double.MaxValue)
        {
            IsAutoFeed = configured;
            AutoFeedText = configured ? (text ?? "已配") : "—";
            AutoFeedKind = configured ? (kind ?? "idle") : "idle";
            AutoFeedSort = configured ? sortValue : double.MaxValue;
            Notify(nameof(IsAutoFeed), IsAutoFeed);
            Notify(nameof(AutoFeedText), AutoFeedText);
            Notify(nameof(AutoFeedKind), AutoFeedKind);
            Notify(nameof(AutoFeedSort), AutoFeedSort);
            Notify(nameof(SortPriority), SortPriority);
        }

        public bool Matches(string keyword, string stateFilter, string floorFilter)
        {
            if (!string.IsNullOrEmpty(floorFilter) && floorFilter != "全楼层" && FloorGroup != floorFilter)
            {
                return false;
            }
            switch (stateFilter)
            {
                case "cargo" when !_device.HasCargo:
                case "run" when StateKind is not ("run" or "wait"):
                case "fault" when StateKind != "fault":
                case "autofeed" when !IsAutoFeed:
                    return false;
            }
            if (string.IsNullOrEmpty(keyword))
            {
                return true;
            }
            return DeviceId.ToString().Contains(keyword, StringComparison.OrdinalIgnoreCase)
                   || DestinationText.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                   || Instruction.ToString().Contains(keyword, StringComparison.OrdinalIgnoreCase)
                   || StateText.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                   || (Server?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true)
                   || (ReadTag?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true)
                   || (WriteTag?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true);
        }

        /// <summary>下一节设备号（货往哪一节走），可以直接在表里改</summary>
        public string NextText
        {
            get => _device.Next > 0 ? _device.Next.ToString() : "—";
            set
            {
                var text = (value ?? "").Trim();
                int next = 0;
                if (text.Length > 0 && text != "—" && text != "-")
                {
                    if (!int.TryParse(text, out next) || next < 0)
                    {
                        _log?.Invoke($"输送线{DeviceId}：下一节要填设备号（数字），这次没改");
                        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NextText)));
                        return;
                    }
                    if (next == DeviceId)
                    {
                        _log?.Invoke($"输送线{DeviceId}：下一节不能是自己，这次没改");
                        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NextText)));
                        return;
                    }
                }
                if (_device.Next == next)
                {
                    return;
                }
                Update(() => _device.Next = next);
                _log?.Invoke($"输送线{DeviceId} 下一节 → {(next > 0 ? next.ToString() : "无")}");
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NextText)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Next)));
            }
        }

        public byte Action => _device.Action;
        public string ActionText => _device.Action switch { 1 => "正转", 2 => "反转", _ => "—" };
        public int Writes => _device.Writes;
        public string LastWrite => _device.LastWrite;

        /// <summary>读区（PLC→WCS）当前那帧的原文；界面上直接改这段字节 = 直接设定反馈帧</summary>
        public string ReadAreaText
        {
            get => string.Join(",", _device.BuildFrame());
            set
            {
                if (!TryParseBytes(value, out var bytes))
                {
                    _log?.Invoke($"输送线{DeviceId}：读区要填逗号分隔的字节（0-255），这次没改");
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ReadAreaText)));
                    return;
                }
                var frame = new byte[Math.Max(10, _device.FrameLength)];
                Array.Copy(bytes, frame, Math.Min(bytes.Length, frame.Length));
                Update(() => _device.SetFrame(frame));
                _log?.Invoke($"输送线{DeviceId} 读区（DB2）手工改成 [{string.Join(",", frame)}]：状态 {_device.State}、指令号 {_device.Instruction}、有货 {(_device.HasCargo ? 1 : 0)}、方向 {_device.Action}");
            }
        }

        /// <summary>写区（WCS→PLC）那一帧；界面上直接改 = 当作 WCS 写了这条命令进来</summary>
        public string WriteAreaText
        {
            get => _device.LastWrittenBytes is { Length: > 0 } bytes ? string.Join(",", bytes) : "-";
            set
            {
                if (!TryParseBytes(value, out var bytes) || bytes.Length == 0)
                {
                    _log?.Invoke($"输送线{DeviceId}：写区要填逗号分隔的字节（0-255），这次没改");
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WriteAreaText)));
                    return;
                }
                Line?.ManualWrite(_device, bytes);   // 走和 OPC 写入一样的那条路
            }
        }

        /// <summary>把界面上的 "0,0,0,1,1,0,0,0,0,0" 解析成字节；空串当作全 0</summary>
        private static bool TryParseBytes(string text, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (string.IsNullOrWhiteSpace(text))
            {
                return true;   // 空 = 全 0
            }
            var parts = text.Split(new[] { ',', ' ', ';', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var list = new List<byte>(parts.Length);
            foreach (var part in parts)
            {
                if (!byte.TryParse(part.Trim(), out var b))
                {
                    return false;
                }
                list.Add(b);
            }
            bytes = list.ToArray();
            return true;
        }

        /// <summary>状态文字（表格里给人看）</summary>
        public string StateText => _device.State switch
        {
            0 => _device.Note ?? (_device.Reserved ? "预约接货" : "空闲"),
            1 => _device.Note ?? (_device.WaitingDownstream ? "等下游" : "运行"),
            2 => "完成",
            >= 30 => $"故障{_device.State}",
            _ => _device.State.ToString()
        };

        /// <summary>状态分类（表格着色用）：idle / run / wait / done / fault</summary>
        public string StateKind => _device.State switch
        {
            1 => _device.WaitingDownstream ? "wait" : "run",
            0 when _device.Reserved || _device.InTransfer => "wait",
            2 => "done",
            >= 30 => "fault",
            _ => "idle"
        };

        public void Refresh()
        {
            // yzc 只通知变了的值：98 节每拍无条件通知 12 个属性，表格就要整表重新测量排版（切到这页时会明显卡）
            Notify(nameof(State), State);
            Notify(nameof(StateText), StateText);
            Notify(nameof(StateKind), StateKind);
            Notify(nameof(StateSort), StateSort);
            Notify(nameof(Next), Next);
            Notify(nameof(HasFault), HasFault);
            Notify(nameof(RowTone), RowTone);
            Notify(nameof(SortPriority), SortPriority);
            Notify(nameof(Instruction), Instruction);
            Notify(nameof(HasCargo), HasCargo);
            Notify(nameof(CargoText), CargoText);
            Notify(nameof(Progress), Progress);
            Notify(nameof(ProgressText), ProgressText);
            Notify(nameof(Destination), Destination);
            Notify(nameof(DestinationText), DestinationText);
            Notify(nameof(Action), Action);
            Notify(nameof(ActionText), ActionText);
            Notify(nameof(Writes), Writes);
            Notify(nameof(LastWrite), LastWrite);
            // 「下一节」也是可编辑的，同样只在值变化时才通知
            if (NextText != _shownNext)
            {
                _shownNext = NextText;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NextText)));
            }
            // 字节列只在值真的变了才通知：这两列是可编辑的，定时刷新不能把用户正在敲的内容覆盖掉
            string read = ReadAreaText;
            if (read != _shownReadArea)
            {
                _shownReadArea = read;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ReadAreaText)));
            }
            string write = WriteAreaText;
            if (write != _shownWriteArea)
            {
                _shownWriteArea = write;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WriteAreaText)));
            }
        }

        private readonly Dictionary<string, object> _shown = new();

        private void Notify(string name, object value)
        {
            if (_shown.TryGetValue(name, out var shown) && Equals(shown, value))
            {
                return;
            }
            _shown[name] = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}

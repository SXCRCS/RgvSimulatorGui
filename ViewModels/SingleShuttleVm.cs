using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 单工位穿梭车（16 字节 OPC UA，DB1/DB2）表格行视图模型。
    /// </summary>
    internal sealed class SingleShuttleVm : INotifyPropertyChanged
    {
        private readonly Action<string> _log;
        private readonly Dictionary<string, object> _shown = new();
        private int _subscriberCount;

        public SingleShuttleVm(OpcDeviceHost<SingleShuttle> host, Action<string> log)
        {
            Host = host;
            _log = log;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public OpcDeviceHost<SingleShuttle> Host { get; }

        public SingleShuttle Shuttle => Host.Behavior;

        public int Device => Shuttle.DeviceId;

        public string Project { get; init; } = "";

        public string Server => Host.Server;

        public string TagSummary => $"{Host.Server} · {Host.ReadTag} / {Host.WriteTag}";
        public string TagSummarySortKey => NaturalSort.Key(TagSummary);

        public int SubscriberCount => _subscriberCount;

        public bool IsConnected => _subscriberCount > 0;

        public string ConnectionText => _subscriberCount > 0 ? $"已订阅 {_subscriberCount}" : "未订阅";

        public bool HasFault => Shuttle.HasFault;

        public string StateText => Shuttle.StateText;

        public string StateKind => Shuttle.StateKind;

        public int StateSort => NaturalSort.StateOrder(StateKind) * 1000 + Shuttle.State;

        /// <summary>行级语义色调：fault / run / wait / cargo / ""</summary>
        public string RowTone => (HasFault || OnlineStop) ? "fault"
            : StateKind == "run" ? "run"
            : StateKind == "wait" ? "wait"
            : Fork1Loaded ? "cargo" : "";

        public byte Flag => Shuttle.Flag;

        public byte State => Shuttle.State;

        public ushort TaskNo => Shuttle.TaskNo;

        public byte ActiveCommand => Shuttle.ActiveCommand;

        public string CommandText => SingleShuttle.CommandTextOf(Shuttle.ActiveCommand);

        public int TargetStation => Shuttle.TargetStation;

        public string TargetStationText => Shuttle.TargetStation > 0 ? Shuttle.TargetStation.ToString(CultureInfo.InvariantCulture) : "—";

        public int CurrentStation => Shuttle.CurrentStation;

        public string StationText => Shuttle.CurrentStation > 0 ? Shuttle.CurrentStation.ToString(CultureInfo.InvariantCulture) : "—";

        public uint Position => Shuttle.Position;

        public bool Fork1Middle => Shuttle.Fork1Middle;

        public string MiddleText => Shuttle.Fork1Middle ? "中位" : "伸出";

        public int Writes => Shuttle.Writes;

        public string LastWrite => Shuttle.LastWrite;

        public string PositionText
        {
            get => Shuttle.Position.ToString(CultureInfo.InvariantCulture);
            set
            {
                string trimmed = (value ?? "").Trim();
                if (trimmed == PositionText)
                {
                    return;
                }
                if (Shuttle.IsBusy)
                {
                    _log?.Invoke($"穿梭车{Device} 正在执行任务，先中止再改位置");
                    Raise(nameof(PositionText));
                    return;
                }
                if (!uint.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint pos))
                {
                    _log?.Invoke($"穿梭车{Device}：位置要填非负整数（mm，>0 在线，0 离线）");
                    Raise(nameof(PositionText));
                    return;
                }
                Host.Update(s => s.SetPosition(pos));
                _log?.Invoke($"穿梭车{Device} 当前 X 坐标 → {pos} mm");
                Refresh();
            }
        }

        public bool Fork1Loaded
        {
            get => Shuttle.Fork1Loaded;
            set
            {
                if (Shuttle.Fork1Loaded == value)
                {
                    return;
                }
                Host.Update(s => s.SetLoaded(value));
                Refresh();
            }
        }

        public bool OnlineStop
        {
            get => Shuttle.OnlineStop;
            set
            {
                if (Shuttle.OnlineStop == value)
                {
                    return;
                }
                Host.Update(s => s.SetOnlineStop(value));
                Refresh();
            }
        }

        public bool EmptyPick
        {
            get => Shuttle.EmptyPick;
            set
            {
                if (Shuttle.EmptyPick == value)
                {
                    return;
                }
                Host.Update(s => s.EmptyPick = value);
                _log?.Invoke($"穿梭车{Device} 空取模拟 → {(value ? "开（取货不置有货位）" : "关")}");
                Raise(nameof(EmptyPick));
            }
        }

        public bool FaultNext
        {
            get => Shuttle.FaultNext;
            set
            {
                if (Shuttle.FaultNext == value)
                {
                    return;
                }
                Host.Update(s => s.FaultNext = value);
                _log?.Invoke($"穿梭车{Device} 下条任务故障注入 → {(value ? "开" : "关")}");
                Raise(nameof(FaultNext));
            }
        }

        public void Refresh()
        {
            _subscriberCount = Host.SubscriberCount;
            Notify(nameof(SubscriberCount), SubscriberCount);
            Notify(nameof(IsConnected), IsConnected);
            Notify(nameof(ConnectionText), ConnectionText);
            Notify(nameof(HasFault), HasFault);
            Notify(nameof(StateText), StateText);
            Notify(nameof(StateKind), StateKind);
            Notify(nameof(StateSort), StateSort);
            Notify(nameof(RowTone), RowTone);
            Notify(nameof(Flag), Flag);
            Notify(nameof(State), State);
            Notify(nameof(TaskNo), TaskNo);
            Notify(nameof(ActiveCommand), ActiveCommand);
            Notify(nameof(CommandText), CommandText);
            Notify(nameof(TargetStation), TargetStation);
            Notify(nameof(TargetStationText), TargetStationText);
            Notify(nameof(CurrentStation), CurrentStation);
            Notify(nameof(StationText), StationText);
            Notify(nameof(Position), Position);
            Notify(nameof(PositionText), PositionText);
            Notify(nameof(Fork1Loaded), Fork1Loaded);
            Notify(nameof(Fork1Middle), Fork1Middle);
            Notify(nameof(MiddleText), MiddleText);
            Notify(nameof(OnlineStop), OnlineStop);
            Notify(nameof(EmptyPick), EmptyPick);
            Notify(nameof(FaultNext), FaultNext);
            Notify(nameof(Writes), Writes);
            Notify(nameof(LastWrite), LastWrite);
        }

        private void Notify(string name, object value)
        {
            if (_shown.TryGetValue(name, out var prev) && Equals(prev, value))
            {
                return;
            }
            _shown[name] = value;
            Raise(name);
        }

        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

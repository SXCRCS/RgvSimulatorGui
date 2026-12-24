using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 穿梭板（GALAXIS，自定义 TCP）一行的视图模型。约定同 <see cref="HfflCarVm"/>：
    /// setter = 用户改值（经宿主加锁改车的状态，下一帧心跳带出去）；<see cref="Refresh"/> 只把当前值读回来显示。
    /// </summary>
    internal sealed class GalaxisVm : INotifyPropertyChanged
    {
        private readonly Action<string> _log;
        private readonly Dictionary<string, object> _shown = new();

        public GalaxisVm(TcpDeviceHost<GalaxisShuttle> host, Action<string> log)
        {
            Host = host;
            _log = log;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public TcpDeviceHost<GalaxisShuttle> Host { get; }

        public GalaxisShuttle Car => Host.Behavior;

        public int Device => Car.DeviceId;

        public string Project { get; init; } = "";

        public string LinkText => Host.LinkText;

        /// <summary>ok 已连 / wait 连接中 / fault 失联或离线</summary>
        public string LinkKind => Host.LinkKind;

        public int LinkSort => NaturalSort.LinkOrder(LinkKind);

        public bool IsConnected => Host.LinkKind == "ok";

        public bool RcsLost => Host.RcsLost;

        public bool HasFault => Car.HasFault;

        public string StateText => Car.StateText;

        public string StateKind => Car.StateKind;

        public int StateSort => NaturalSort.StateOrder(StateKind);

        /// <summary>行级语义色调：fault / run / wait / cargo / ""</summary>
        public string RowTone => (HasFault || RcsLost) ? "fault"
            : StateKind == "run" ? "run"
            : StateKind == "wait" ? "wait"
            : Cargo ? "cargo" : "";

        public bool Matches(string keyword, string stateFilter)
        {
            switch (stateFilter)
            {
                case "run" when StateKind is not ("run" or "wait"):
                case "cargo" when !Cargo:
                case "fault" when !HasFault && !RcsLost:
                    return false;
            }
            if (string.IsNullOrEmpty(keyword))
            {
                return true;
            }
            return Device.ToString().Contains(keyword, StringComparison.OrdinalIgnoreCase)
                   || Position.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                   || StateText.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                   || TaskText.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                   || (ErrorText?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true);
        }

        public int TaskNo => Car.TaskNo;

        public int TaskType => Car.TaskType;

        public string TaskText => GalaxisShuttle.TypeText(Car.TaskType);

        public string ResultText => Car.ResultText;

        public long Distance => Car.Distance;

        /// <summary>与条码使用相同的层-排-列顺序，便于对照任务起点和实际位置。</summary>
        public string ReportedPosition => Host.Read(c => GalaxisShuttle.CarText(c.Z, c.X, c.Y));
        public string ReportedPositionSortKey => NaturalSort.Key(ReportedPosition);

        public string BarcodeText => Host.Read(c => c.Barcode == 0 ? "0" : c.Position);
        public string BarcodeSortKey => NaturalSort.Key(BarcodeText);

        public int PalletStatus => Car.PalletStatus;
        public string PalletText => Car.PalletStatus switch { 0 => "降", 1 => "升", 2 => "异常", var v => v.ToString() };

        public int Axis => Car.Axis;
        public string AxisText => Car.Axis switch { GalaxisShuttle.AxisX => "X 主轨", GalaxisShuttle.AxisY => "Y 子轨", var v => $"0x{v:x2}" };

        public int DriveDirection => Car.DriveDirection;
        public string DirectionText => Car.DriveDirection switch { 0 => "—", 1 => "X−", 2 => "X+", 3 => "Y−", 4 => "Y+", var v => v.ToString() };

        public string ErrorText => Car.ErrorText;

        public long HeartbeatsSent => Host.HeartbeatsSent;
        public string BeatText => $"{Host.HeartbeatsSent} / {Host.AcksReceived}";

        public int Writes => Car.Writes;

        public string LastWrite => Car.LastWrite;

        /// <summary>小地图 / 交互层用的货位码「层-列-排」</summary>
        public string CellCode => Car.CellCode;

        /// <summary>当前车坐标「层-排-列」，可直接改</summary>
        public string PositionSortKey => NaturalSort.Key(Position);
        public string Position
        {
            get => Car.Position;
            set
            {
                if (string.Equals((value ?? "").Trim(), Car.Position))
                {
                    return;
                }
                if (Car.IsBusy)
                {
                    _log($"穿梭板{Device} 正在执行任务，先中止再改坐标");
                    Raise(nameof(Position));
                    return;
                }
                if (!Host.Read(c => c.TrySetPosition(value)))
                {
                    _log($"穿梭板{Device}：坐标要填「层-排-列」（各 0–255），例如 01-03-01，这次没改");
                    Raise(nameof(Position));
                    return;
                }
                Changed(nameof(Position), $"坐标 → {Car.Position}");
            }
        }

        public int Battery
        {
            get => Car.Battery;
            set
            {
                if (value < 0 || value > 100)
                {
                    _log($"穿梭板{Device}：电量要填 0-100");
                    Raise(nameof(Battery));
                    return;
                }
                if (Car.Battery == value)
                {
                    return;
                }
                Host.Update(c => c.Battery = value);
                Changed(nameof(Battery), $"电量 → {value}%");
            }
        }

        /// <summary>上方有货（报文里 0 有货 1 无货）</summary>
        public bool Cargo
        {
            get => Host.Read(c => c.HasOverhead);
            set
            {
                if (Cargo == value) return;
                string reason = null;
                Host.Update(c => c.TrySetField("hasRack", value ? 0L : 1L, out reason));
                if (reason != null)
                {
                    _log($"穿梭板{Device}：{reason}");
                    Raise(nameof(Cargo));
                    return;
                }
                Changed(nameof(Cargo), $"上方货物 → {(value ? "有货" : "无货")}");
            }
        }

        public bool EmptyLift { get => Car.EmptyLift; set => Option(() => Car.EmptyLift, v => Car.EmptyLift = v, value, nameof(EmptyLift), "空顶"); }

        public bool StrictStart { get => Car.StrictStart; set => Option(() => Car.StrictStart, v => Car.StrictStart = v, value, nameof(StrictStart), "起点校验"); }

        public bool ProbeFail { get => Car.ProbeFail; set => Option(() => Car.ProbeFail, v => Car.ProbeFail = v, value, nameof(ProbeFail), "下次探货失败"); }

        public bool RecoverScanFail { get => Car.RecoverScanFailNext; set => Option(() => Car.RecoverScanFailNext, v => Car.RecoverScanFailNext = v, value, nameof(RecoverScanFail), "下次回退扫码失败"); }

        public bool HeartbeatPaused
        {
            get => Host.HeartbeatPaused;
            set
            {
                if (Host.HeartbeatPaused == value)
                {
                    return;
                }
                Host.HeartbeatPaused = value;
                _log($"穿梭板{Device} {(value ? "停发心跳（RCS 那边应该判车掉线）" : "恢复发心跳")}");
                Raise(nameof(HeartbeatPaused));
            }
        }

        public bool SplitSend
        {
            get => Host.Client.SplitSend;
            set
            {
                if (Host.Client.SplitSend == value)
                {
                    return;
                }
                Host.Client.SplitSend = value;
                _log($"穿梭板{Device} 分包发送：{(value ? "开（每帧拆两段，隔 30 ms）" : "关")}");
                Raise(nameof(SplitSend));
            }
        }

        public bool Offline
        {
            get => Host.Client.Offline;
            set
            {
                if (Host.Client.Offline == value)
                {
                    return;
                }
                Host.Client.Offline = value;
                _log($"穿梭板{Device} {(value ? "离线：断开且不重连" : "取消离线，开始重连")}");
                Raise(nameof(Offline));
            }
        }

        /// <summary>当前心跳帧（十六进制）</summary>
        public string FeedbackHex => Protocol.FrameSpec.Hex(Host.Read(_ => Host.BuildFrame()));

        /// <summary>最近一帧任务（十六进制）</summary>
        public string CommandHex => Host.LastCommandFrame is { Length: > 0 } frame ? Protocol.FrameSpec.Hex(frame) : "（还没收到任务）";

        public void Refresh()
        {
            Notify(nameof(LinkText), LinkText);
            Notify(nameof(LinkKind), LinkKind);
            Notify(nameof(LinkSort), LinkSort);
            Notify(nameof(IsConnected), IsConnected);
            Notify(nameof(HasFault), HasFault);
            Notify(nameof(StateText), StateText);
            Notify(nameof(StateKind), StateKind);
            Notify(nameof(StateSort), StateSort);
            Notify(nameof(RcsLost), RcsLost);
            Notify(nameof(RowTone), RowTone);
            Notify(nameof(TaskNo), TaskNo);
            Notify(nameof(TaskType), TaskType);
            Notify(nameof(TaskText), TaskText);
            Notify(nameof(ResultText), ResultText);
            Notify(nameof(Distance), Distance);
            Notify(nameof(ReportedPosition), ReportedPosition);
            Notify(nameof(ReportedPositionSortKey), ReportedPositionSortKey);
            Notify(nameof(BarcodeText), BarcodeText);
            Notify(nameof(BarcodeSortKey), BarcodeSortKey);
            Notify(nameof(PalletStatus), PalletStatus);
            Notify(nameof(PalletText), PalletText);
            Notify(nameof(Axis), Axis);
            Notify(nameof(AxisText), AxisText);
            Notify(nameof(DriveDirection), DriveDirection);
            Notify(nameof(DirectionText), DirectionText);
            Notify(nameof(ErrorText), ErrorText);
            Notify(nameof(HeartbeatsSent), HeartbeatsSent);
            Notify(nameof(BeatText), BeatText);
            Notify(nameof(Writes), Writes);
            Notify(nameof(LastWrite), LastWrite);
            Notify(nameof(Position), Position);
            Notify(nameof(PositionSortKey), PositionSortKey);
            Notify(nameof(Battery), Battery);
            Notify(nameof(Cargo), Cargo);
            Notify(nameof(EmptyLift), EmptyLift);
            Notify(nameof(StrictStart), StrictStart);
            Notify(nameof(ProbeFail), ProbeFail);
            Notify(nameof(RecoverScanFail), RecoverScanFail);
            Notify(nameof(HeartbeatPaused), HeartbeatPaused);
            Notify(nameof(SplitSend), SplitSend);
            Notify(nameof(Offline), Offline);
        }

        private void Notify(string name, object value)
        {
            if (_shown.TryGetValue(name, out var shown) && Equals(shown, value))
            {
                return;
            }
            _shown[name] = value;
            Raise(name);
        }

        private void Changed(string name, string message)
        {
            _log($"穿梭板{Device} {message}");
            Refresh();
            Raise(name);
        }

        private void Option(Func<bool> get, Action<bool> set, bool value, string name, string label)
        {
            if (get() == value)
            {
                return;
            }
            Host.Update(_ => set(value));
            _log($"穿梭板{Device} {label}：{(value ? "开" : "关")}");
            Raise(name);
        }

        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

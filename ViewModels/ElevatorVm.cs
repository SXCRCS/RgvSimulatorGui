using System;
using System.ComponentModel;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>标准提升机（OPC，PlcElevator）一行的视图模型：只显示；要手改字段用「字段表」页</summary>
    internal sealed class ElevatorVm : INotifyPropertyChanged
    {
        private static readonly PropertyChangedEventArgs All = new(string.Empty);
        private readonly Func<int> _sessions;
        private Snapshot _now;

        public ElevatorVm(string project, OpcByteHost<PlcElevator> host, Func<int> sessions)
        {
            Project = project;
            Host = host;
            _sessions = sessions;
            _now = Take();
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public OpcByteHost<PlcElevator> Host { get; }

        public string Project { get; }
        public int Device => Host.Device;
        public string Server => Host.Server;
        public string ServerSortKey => NaturalSort.Key(Server);
        public int Sessions => _sessions();
        public bool IsConnected => Sessions > 0;
        public string ConnectionText => IsConnected ? "已连接" : "未连接";
        public bool HasFault => _now.State >= 30;
        public bool IsRunning => _now.State == 1;
        public bool HasCargo => _now.HasCargo;
        public string StateKind => _now.State switch
        {
            >= 30 => "fault",
            1 => "run",
            2 => "done",
            _ => "idle"
        };
        public int StateSort => NaturalSort.StateOrder(StateKind) * 1000 + _now.State;
        public string StateText => _now.State switch
        {
            0 => "0 空闲", 1 => _now.PalletRun ? "1 运托盘" : "1 运行", 2 => "2 完成", >= 30 => $"{_now.State} 故障", var v => v.ToString()
        };
        public int Layer => _now.Layer;
        public int TargetLayer => _now.TargetLayer;
        public bool HasCar => _now.HasCar;
        public int CarSort => _now.HasCar ? 2 : _now.HasCargo ? 1 : 0;
        public string CarText => _now.HasCar ? "有车" : _now.HasCargo ? "有托盘" : "空";
        public string CarTone => _now.HasCar ? "run" : _now.HasCargo ? "cargo" : "";
        public string RowTone => HasFault ? "fault" : IsRunning ? "run" : (_now.HasCar || _now.HasCargo) ? "cargo" : "";
        public bool AtFloor => _now.AtFloor;
        public bool AllowEnter => _now.AllowEnter;
        public bool AllowExit => _now.AllowExit;
        public string AtFloorText => YesNo(_now.AtFloor);
        public string AllowEnterText => YesNo(_now.AllowEnter);
        public string AllowExitText => YesNo(_now.AllowExit);
        public int TaskNo => _now.TaskNo;

        private static string YesNo(bool value) => value ? "是" : "否";

        public void Refresh()
        {
            _now = Take();
            PropertyChanged?.Invoke(this, All);
        }

        /// <summary>在设备锁里一次取齐：时钟线程同时在改，分开读会读到前后不一致的状态</summary>
        private Snapshot Take() => Host.Read(b => new Snapshot(b.ReportedState, b.PalletRun, b.CurrentLayer, b.TargetLayer,
            b.HasCar, b.HasCargo, b.AtFloor, b.AllowEnter, b.AllowExit, b.Instruction));

        private readonly record struct Snapshot(byte State, bool PalletRun, int Layer, int TargetLayer,
            bool HasCar, bool HasCargo, bool AtFloor, bool AllowEnter, bool AllowExit, int TaskNo);
    }
}

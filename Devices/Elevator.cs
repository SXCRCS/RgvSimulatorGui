using System;
using System.ComponentModel;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>标准提升机（OPC，PlcElevator）一行的视图模型：只显示；要手改字段用「字段表」页</summary>
    internal sealed class ElevatorVm : INotifyPropertyChanged
    {
        private static readonly PropertyChangedEventArgs All = new(string.Empty);
        private readonly Func<int> _sessions;

        public ElevatorVm(string project, OpcByteHost<PlcElevator> host, Func<int> sessions)
        {
            Project = project;
            Host = host;
            _sessions = sessions;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public OpcByteHost<PlcElevator> Host { get; }
        private PlcElevator Behavior => Host.Behavior;

        public string Project { get; }
        public int Device => Host.Device;
        public string Server => Host.Server;
        public bool IsConnected => _sessions() > 0;
        public string ConnectionText => IsConnected ? "已连接" : "未连接";
        public bool HasFault => Behavior.State >= 30;
        public bool IsRunning => Behavior.State == 1;
        public string StateText => Behavior.State switch
        {
            0 => "0 空闲", 1 => "1 运行", 2 => "2 完成", >= 30 => $"{Behavior.State} 故障", var v => v.ToString()
        };
        public int Layer => Behavior.CurrentLayer;
        public int TargetLayer => Behavior.TargetLayer;
        public bool HasCar => Behavior.HasCar;
        public string CarText => Behavior.HasCar ? "有车" : "无车";
        public string AtFloorText => YesNo(Behavior.AtFloor);
        public string AllowEnterText => YesNo(Behavior.AllowEnter);
        public string AllowExitText => YesNo(Behavior.AllowExit);
        public int TaskNo => Behavior.Instruction;

        private static string YesNo(bool value) => value ? "是" : "否";

        public void Refresh() => PropertyChanged?.Invoke(this, All);
    }
}

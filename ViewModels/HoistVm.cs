using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>下拉框选项：寄存器值 + 显示文字</summary>
    public sealed record CodeOption(int Value, string Text);

    /// <summary>提升机表格下拉框的选项（XAML 用 x:Static 引用，所以单独做成 public）</summary>
    public static class HoistOptions
    {
        /// <summary>model 寄存器：1 WCS 2 手动 3 检修</summary>
        public static IReadOnlyList<CodeOption> ModelOptions { get; } = new[]
        {
            new CodeOption(1, "1 WCS"), new CodeOption(2, "2 手动"), new CodeOption(3, "3 检修")
        };

        /// <summary>cargo / vehicle 寄存器：1 无 2 有</summary>
        public static IReadOnlyList<CodeOption> PresenceOptions { get; } = new[]
        {
            new CodeOption(1, "1 无"), new CodeOption(2, "2 有")
        };
    }

    /// <summary>提升机一行的视图模型：属性 setter 直接改行为状态，Tick 后由 Refresh 回显</summary>
    internal sealed class HoistVm : INotifyPropertyChanged
    {
        private readonly ZhishiHoist _behavior;
        private int _layer, _cargo, _vehicle, _warnType, _warnCode, _model, _clients;

        public HoistVm(ModbusDeviceHost<ZhishiHoist> host, Action<string> log)
        {
            Device = host.Device;
            Port = host.Slave.Port;
            Host = host;
            _behavior = host.Behavior;
            Log = log;
            _layer = _behavior.CurrentLayer;
            _model = _behavior.Model;
            _cargo = _behavior.Cargo;
            _vehicle = _behavior.Vehicle;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public int Device { get; }

        /// <summary>归属项目（界面“项目”列）；手工建的标“（手工）”</summary>
        public string Project { get; init; } = "";
        public int Port { get; }
        public ModbusDeviceHost<ZhishiHoist> Host { get; }
        public ModbusTcpSlave Slave => Host.Slave;
        public Action<string> Log { get; }
        public ZhishiHoist Behavior => _behavior;
        public int Clients => _clients;
        public bool IsConnected => _clients > 0;
        public string ConnectionText => _clients > 0 ? $"已连接 {_clients}" : "未连接";
        public int Ready => _behavior.Ready;
        public string ReadyText => _behavior.Ready == 1 ? "1 就绪" : "2 未就绪";
        public string SysStatusText => _behavior.SysStatus switch { 1 => "1 正常", 2 => "2 暂停", 3 => "3 急停", var v => v.ToString() };
        public string ChainText => _behavior.ChainRun switch { 1 => "1 正转", 2 => "2 反转", 3 => "3 静止", var v => v.ToString() };
        public int SysStatus => _behavior.SysStatus;
        public int ChainRun => _behavior.ChainRun;
        public int PlatformPos => _behavior.PlatformPos;
        public int LifeCount => _behavior.LifeCount;
        public uint CurrentTaskCode => _behavior.TaskCode;
        public int CurrentTaskType => _behavior.TaskType;
        public bool HasFault => _warnType != 0 || _warnCode != 0;
        public string RowTone => HasFault ? "fault"
            : _behavior.SysStatus is 2 or 3 ? "wait"
            : _behavior.TaskCode != 0 ? "run"
            : (_cargo == 2 || _vehicle == 2) ? "cargo" : "";
        public string TransferText => _behavior.TransferText;
        public int LayerCount => _behavior.LayerCount;

        public int Model
        {
            get => _model;
            set { if (_model == value) return; _model = value; Host.Update(b => b.Model = value); Raise(nameof(Model)); Log($"提升机{Device} 模式 → {value}（1=WCS 2=手动 3=检修）"); }
        }

        public int Layer
        {
            get => _layer;
            set
            {
                if (_layer == value) return;
                if (value < 1 || value > _behavior.LayerCount) { Log($"提升机{Device}：层号要填 1-{_behavior.LayerCount}"); Raise(nameof(Layer)); return; }
                _layer = value;
                Host.Update(b => b.ForceLayer(value));
                Raise(nameof(Layer));
                Log($"提升机{Device} 当前层 → {value}");
            }
        }

        public int Cargo
        {
            get => _cargo;
            set { if (_cargo == value) return; _cargo = value; Host.Update(b => b.Cargo = value); Raise(nameof(Cargo)); Log($"提升机{Device} 托盘 → {value}（1 无 2 有）"); }
        }

        public int Vehicle
        {
            get => _vehicle;
            set { if (_vehicle == value) return; _vehicle = value; Host.Update(b => b.Vehicle = value); Raise(nameof(Vehicle)); Log($"提升机{Device} 车状态 → {value}（1 无 2 有）"); }
        }

        public int WarnType
        {
            get => _warnType;
            set { if (_warnType == value) return; _warnType = value; Host.Update(b => b.WarnType = value); Raise(nameof(WarnType)); Log($"提升机{Device} 报警类型 → {value}"); }
        }

        public int WarnCode
        {
            get => _warnCode;
            set { if (_warnCode == value) return; _warnCode = value; Host.Update(b => b.WarnCode = value); Raise(nameof(WarnCode)); Log($"提升机{Device} 报警码 → {value}"); }
        }

        /// <summary>把行为里的状态读回来显示（只读回显）</summary>
        public void Refresh()
        {
            if (_layer != _behavior.CurrentLayer) { _layer = _behavior.CurrentLayer; Raise(nameof(Layer)); }
            Raise(nameof(Ready));
            Raise(nameof(ReadyText));
            Raise(nameof(SysStatus));
            Raise(nameof(SysStatusText));
            Raise(nameof(ChainRun));
            Raise(nameof(ChainText));
            Raise(nameof(PlatformPos));
            Raise(nameof(LifeCount));
            Raise(nameof(CurrentTaskCode));
            Raise(nameof(CurrentTaskType));
            Raise(nameof(TransferText));
            if (_model != _behavior.Model) { _model = _behavior.Model; Raise(nameof(Model)); }
            if (_warnType != _behavior.WarnType) { _warnType = _behavior.WarnType; Raise(nameof(WarnType)); }
            if (_warnCode != _behavior.WarnCode) { _warnCode = _behavior.WarnCode; Raise(nameof(WarnCode)); }
            if (_cargo != _behavior.Cargo) { _cargo = _behavior.Cargo; Raise(nameof(Cargo)); }
            if (_vehicle != _behavior.Vehicle) { _vehicle = _behavior.Vehicle; Raise(nameof(Vehicle)); }
            int clients = Slave.ClientCount;
            if (_clients != clients) { _clients = clients; Raise(nameof(Clients)); Raise(nameof(IsConnected)); Raise(nameof(ConnectionText)); }
            Raise(nameof(HasFault));
            Raise(nameof(RowTone));
        }

        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

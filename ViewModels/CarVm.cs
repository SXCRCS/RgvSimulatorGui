using System;
using System.ComponentModel;
using System.Net;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 一台模拟车（智世 RGV）的视图模型。
    /// 约定：属性 setter = 用户改值 → 经设备宿主（加锁）改行为类的状态，马上刷进反馈寄存器；<see cref="Refresh"/> 只把行为类的状态读回来显示，不回写。
    /// 车的行为在 Core（<see cref="ZhishiRgv"/>），由 50 ms 全局时钟推进。
    /// </summary>
    internal sealed class CarVm : INotifyPropertyChanged
    {
        private readonly Action<string> _log;
        private readonly byte _unitId;

        private string _ip, _cellCode = "?", _lastWrite = "-";
        private int _port, _location, _battery, _warnType, _warnCode, _clients, _writes;
        private bool _work, _middle, _lift, _turn, _pallet, _chargeOn, _chargeOk;

        // 写入计数由从站的网络线程更新，界面在 Refresh（UI 线程）里再取出来显示，避免跨线程改绑定源
        private readonly object _writeLock = new();
        private int _pendingWrites;
        private string _pendingLastWrite = "-";

        public CarVm(ModbusDeviceHost<ZhishiRgv> host, Action<string> log)
        {
            Device = host.Device;
            _ip = host.Slave.Address.ToString();
            _port = host.Slave.Port;
            _unitId = host.Slave.UnitId;
            _log = log;
            Host = host;
            host.Slave.Written += OnSlaveWritten;
            _location = Car.Location;
            _cellCode = Car.CellText;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public int Device { get; }

        /// <summary>归属项目（界面“项目”列）；手工建的标“（手工）”</summary>
        public string Project { get; init; } = "";

        public ModbusDeviceHost<ZhishiRgv> Host { get; }

        public ZhishiRgv Car => Host.Behavior;

        public ModbusTcpSlave Slave => Host.Slave;

        public string CellCode => _cellCode;
        public string CellCodeSortKey => NaturalSort.Key(_cellCode);
        public string IpSortKey => NaturalSort.Key(_ip);

        public int Clients => _clients;

        public bool IsConnected => _clients > 0;

        /// <summary>连接列显示：已连接 N / 未连接</summary>
        public string ConnectionText => _clients > 0 ? $"已连接 {_clients}" : "未连接";

        /// <summary>有告警：整行标红</summary>
        public bool HasFault => _warnType != 0 || _warnCode != 0;

        /// <summary>行级语义色调：fault / run / cargo / ""</summary>
        public string RowTone => HasFault ? "fault"
            : _work ? "run"
            : _pallet ? "cargo" : "";

        public int Writes => _writes;

        public string LastWrite => _lastWrite;

        public string Ip
        {
            get => _ip;
            set
            {
                var text = (value ?? "").Trim();
                if (text == _ip)
                {
                    return;
                }
                if (!IPAddress.TryParse(text, out _))
                {
                    _log($"车{Device}：IP「{text}」不合法，已还原为 {_ip}");
                    Raise(nameof(Ip));
                    return;
                }
                Rebind(text, _port);
            }
        }

        public int Port
        {
            get => _port;
            set
            {
                if (value == _port)
                {
                    return;
                }
                if (value < 1 || value > 65535)
                {
                    _log($"车{Device}：端口要填 1-65535，已还原为 {_port}");
                    Raise(nameof(Port));
                    return;
                }
                Rebind(_ip, value);
            }
        }

        public int Location
        {
            get => _location;
            set
            {
                if (value < 0 || value > 65535)
                {
                    _log($"车{Device}：码值要填 0-65535");
                    Raise(nameof(Location));
                    return;
                }
                if (_location == value)
                {
                    return;
                }
                _location = value;
                Raise(nameof(Location));
                Host.Update(c => c.SetLocation(value));
                UpdateCellCode();
                _log($"车{Device} 码值 → {value}");
            }
        }

        public bool Work
        {
            get => _work;
            set
            {
                if (_work == value)
                {
                    return;
                }
                _work = value;
                Raise(nameof(Work));
                Host.Update(c => c.Work = value);
                _log($"车{Device} work → {(value ? 1 : 0)}");
            }
        }

        public bool Middle
        {
            get => _middle;
            set => SetBit(ref _middle, value, nameof(Middle), "中间位", (c, v) => c.Middle = v);
        }

        public bool Lift
        {
            get => _lift;
            set => SetBit(ref _lift, value, nameof(Lift), "顶升位", (c, v) => c.Lift = v);
        }

        public bool Turn
        {
            get => _turn;
            set => SetBit(ref _turn, value, nameof(Turn), "换向位", (c, v) => c.Turn = v);
        }

        public bool ChargeOn
        {
            get => _chargeOn;
            set => SetBit(ref _chargeOn, value, nameof(ChargeOn), "充电开关", (c, v) => c.ChargeOn = v);
        }

        public bool ChargeOk
        {
            get => _chargeOk;
            set => SetBit(ref _chargeOk, value, nameof(ChargeOk), "充电正常", (c, v) => c.ChargeOk = v);
        }

        public bool Pallet
        {
            get => _pallet;
            set => SetBit(ref _pallet, value, nameof(Pallet), "托盘检测", (c, v) => c.Pallet = v);
        }

        public int Battery
        {
            get => _battery;
            set => SetNumber(ref _battery, value, nameof(Battery), "电量", (c, v) => c.Battery = v);
        }

        public int WarnType
        {
            get => _warnType;
            set => SetNumber(ref _warnType, value, nameof(WarnType), "告警类型", (c, v) => c.WarnType = v);
        }

        public int WarnCode
        {
            get => _warnCode;
            set => SetNumber(ref _warnCode, value, nameof(WarnCode), "告警码", (c, v) => c.WarnCode = v);
        }

        public bool EmptyLift
        {
            get => Car.EmptyLift;
            set
            {
                if (Car.EmptyLift == value)
                {
                    return;
                }
                Host.Update(c => c.EmptyLift = value);
                Raise(nameof(EmptyLift));
                _log($"车{Device} 空顶：{(value ? "开" : "关")}");
            }
        }

        public bool ChargeNotConnected
        {
            get => Car.ChargeNotConnected;
            set
            {
                if (Car.ChargeNotConnected == value)
                {
                    return;
                }
                Host.Update(c => c.ChargeNotConnected = value);
                Raise(nameof(ChargeNotConnected));
                _log($"车{Device} 充电未打通：{(value ? "开" : "关")}");
            }
        }

        public bool Split
        {
            get => Slave.SplitResponse;
            set
            {
                if (Slave.SplitResponse == value)
                {
                    return;
                }
                Slave.SplitResponse = value;
                Raise(nameof(Split));
                _log($"车{Device} 分包响应：{(value ? "开" : "关")}");
            }
        }

        /// <summary>把行为类的状态读回来显示（只读回显，不回写）</summary>
        public void Refresh()
        {
            var s = Host.Read(c => (c.Work, c.Location, c.Middle, c.Lift, c.Turn, c.ChargeOn, c.ChargeOk, c.Pallet, c.Battery, c.WarnType, c.WarnCode));
            int clients = Slave.ClientCount;

            if (_location != s.Location)
            {
                _location = s.Location;
                Raise(nameof(Location));
                UpdateCellCode();
            }
            if (_work != s.Work) { _work = s.Work; Raise(nameof(Work)); Raise(nameof(RowTone)); }
            if (_middle != s.Middle) { _middle = s.Middle; Raise(nameof(Middle)); }
            if (_lift != s.Lift) { _lift = s.Lift; Raise(nameof(Lift)); }
            if (_turn != s.Turn) { _turn = s.Turn; Raise(nameof(Turn)); }
            if (_chargeOn != s.ChargeOn) { _chargeOn = s.ChargeOn; Raise(nameof(ChargeOn)); }
            if (_chargeOk != s.ChargeOk) { _chargeOk = s.ChargeOk; Raise(nameof(ChargeOk)); }
            if (_pallet != s.Pallet) { _pallet = s.Pallet; Raise(nameof(Pallet)); Raise(nameof(RowTone)); }
            if (_battery != s.Battery) { _battery = s.Battery; Raise(nameof(Battery)); }
            if (_warnType != s.WarnType) { _warnType = s.WarnType; Raise(nameof(WarnType)); Raise(nameof(HasFault)); Raise(nameof(RowTone)); }
            if (_warnCode != s.WarnCode) { _warnCode = s.WarnCode; Raise(nameof(WarnCode)); Raise(nameof(HasFault)); Raise(nameof(RowTone)); }
            if (_clients != clients)
            {
                _clients = clients;
                Raise(nameof(Clients));
                Raise(nameof(IsConnected));
                Raise(nameof(ConnectionText));
            }
            int writes;
            string lastWrite;
            lock (_writeLock)
            {
                writes = _pendingWrites;
                lastWrite = _pendingLastWrite;
            }
            if (_writes != writes)
            {
                _writes = writes;
                _lastWrite = lastWrite;
                Raise(nameof(Writes));
                Raise(nameof(LastWrite));
            }
        }

        /// <summary>改了 IP/端口：给这台车重新绑定（寄存器、车的状态、报文追踪都跟着走，原连接断开）</summary>
        private void Rebind(string ip, int port)
        {
            if (!IPAddress.TryParse(ip, out var address))
            {
                return;
            }
            var old = Slave;
            // 从站是独占绑定：只换 IP 不换端口时，必须先放掉旧监听才能绑上新地址；失败再把旧的拉起来
            bool samePort = port == _port;
            if (samePort)
            {
                old.Stop();
            }
            var slave = new ModbusTcpSlave(port, _unitId, address)
            {
                Mute = old.Mute,
                SplitResponse = old.SplitResponse
            };
            slave.AttachTrace(old.Tracer);   // 报文追踪跟着车走（同一个文件、接着比上一帧）
            try
            {
                slave.Start();
            }
            catch (Exception ex)
            {
                slave.Dispose();
                string restore = "";
                if (samePort)
                {
                    try { old.Start(); }
                    catch (Exception restartEx) { restore = $"；原地址也没能重新拉起：{restartEx.Message}"; }
                }
                _log($"车{Device} 绑定 {ip}:{port} 失败：{ex.Message}（端口被占用？）已还原为 {_ip}:{_port}{restore}");
                Raise(nameof(Ip));
                Raise(nameof(Port));
                return;
            }

            old.Written -= OnSlaveWritten;
            Host.Attach(slave);
            slave.Written += OnSlaveWritten;
            _ip = ip;
            _port = port;
            Raise(nameof(Ip));
            Raise(nameof(IpSortKey));
            Raise(nameof(Port));
            old.Dispose();
            _log($"车{Device} 已重新绑定 {ip}:{port}，原端口连接断开（RCS 需按新端口重连）");
        }

        /// <summary>从站收到写请求（网络线程）：只记数，显示交给 Refresh</summary>
        private void OnSlaveWritten(ushort address, ushort[] values)
        {
            lock (_writeLock)
            {
                _pendingWrites++;
                _pendingLastWrite = $"{address}:[{string.Join(",", values)}]";
            }
            _log($"[车{Device}] 写入 地址={address} 值=[{string.Join(", ", values)}]");
        }

        private void SetBit(ref bool field, bool value, string name, string label, Action<ZhishiRgv, bool> apply)
        {
            if (field == value)
            {
                return;
            }
            field = value;
            Raise(name);
            Host.Update(c => apply(c, value));
            _log($"车{Device} {label} → {(value ? 1 : 0)}");
        }

        private void SetNumber(ref int field, int value, string name, string label, Action<ZhishiRgv, int> apply)
        {
            if (value < 0 || value > 65535)
            {
                _log($"车{Device}：{label}要填 0-65535");
                Raise(name);
                return;
            }
            if (field == value)
            {
                return;
            }
            field = value;
            Raise(name);
            Raise(nameof(HasFault));
            Host.Update(c => apply(c, value));
            _log($"车{Device} {label} → {value}");
        }

        private void UpdateCellCode()
        {
            var code = Host.Read(c => c.CellText);
            if (_cellCode == code)
            {
                return;
            }
            _cellCode = code;
            Raise(nameof(CellCode));
            Raise(nameof(CellCodeSortKey));
        }

        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

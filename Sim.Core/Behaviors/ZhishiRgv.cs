using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.World;
using System;
using System.Collections.Generic;

namespace Kean.Tools.RgvSimulatorGui.Behaviors
{
    /// <summary>
    /// 智世 RGV（码值定位，字段表 zhishi-rgv-1.1），规则见设计文档第 5 节 ZhishiRgv 表：
    /// 写入覆盖 update 且为 1 时受理并清 0；受理 100 ms 后 work=1，动作结束 work=0，work=1 至少保持 <see cref="BusyHoldMs"/>。
    /// </summary>
    /// <remarks>
    /// 位置分两个：实际位置（<see cref="Location"/> + <see cref="Tier"/>，决定怎么走）和上报位置（反馈里的 location）。
    /// 码值定位下两者的码值总是相同；车随提升机升降时只有实际层变（<c>carry</c>），轿厢共用码按实际层反查货位。
    /// </remarks>
    internal sealed class ZhishiRgv : IDeviceBehavior, ICargoHolder, IFieldEditable
    {
        private enum Phase { Idle, Accepting, Busy }

        private readonly ICodeMap _map;
        private readonly Action<string> _log;
        private Phase _phase = Phase.Idle;
        private double _phaseMs, _busyMs, _actionMs;
        private bool _actionDone;
        private int _taskType, _direction, _palletPlace, _chargeOn, _endQr;
        private readonly Queue<int> _path = new();
        private Cargo _cargo;                    // 车上的货（顶升有货时为占位货，在输送线口取的是真货）

        public ZhishiRgv(int device, ICodeMap map, Action<string> log)
        {
            Device = device;
            _map = map;
            _log = log ?? (_ => { });
        }

        public int Device { get; }

        public DeviceKind Kind => DeviceKind.Car;

        public event Action<string, object> Raised;

        // ===== 参数 =====

        /// <summary>行驶每格耗时（随速度倍率缩放）</summary>
        public int StepMs { get; set; } = 1000;

        /// <summary>换位 / 充电等动作耗时（随速度倍率缩放）</summary>
        public int WorkMs { get; set; } = 1500;

        /// <summary>work=1 最短保持（真实时间）：不小于 RCS Modbus 轮询 300 ms 的 2 倍</summary>
        public int BusyHoldMs { get; set; } = 600;

        /// <summary>受理到 work=1 的间隔</summary>
        public int AcceptMs { get; set; } = 100;

        // ===== 故障注入（行为级）=====

        /// <summary>空顶：顶升时不置托盘检测位</summary>
        public bool EmptyLift { get; set; }

        /// <summary>充电未打通：充电开时只置 chargeOn，不置 chargeOk</summary>
        public bool ChargeNotConnected { get; set; }

        // ===== 状态（界面手改也改这里，宿主随后填进反馈）=====

        public bool Work { get; set; }

        /// <summary>实际位置的码值（决定怎么走）</summary>
        public int Location { get; private set; }

        /// <summary>上报的 location：平时等于实际码值；随提升机换层时不变（第 7.4 节"搭载"），开出去第一格起跟上实际位置</summary>
        public int ReportedLocation { get; private set; }

        /// <summary>实际层（1 起；不在图上为 0）</summary>
        public int Tier { get; private set; }

        public int Battery { get; set; } = 900;
        public int WarnType { get; set; }
        public int WarnCode { get; set; }
        public bool Middle { get; set; }
        public bool Lift { get; set; }
        public bool Turn { get; set; }
        public bool ChargeOn { get; set; }
        public bool ChargeOk { get; set; }
        public bool Pallet { get; set; }

        public bool IsBusy => _phase != Phase.Idle;

        public string CellText => _map?.CellText(Location, Tier) ?? "?";

        /// <summary>设实际位置（界面手改 / 初始位置）：层按码值反查，共用码优先当前层</summary>
        public void SetLocation(int code)
        {
            Location = code;
            ReportedLocation = code;
            Tier = _map != null && _map.TryLocate(code, Tier, out int tier) ? tier : 0;
        }

        // ===== IDeviceBehavior =====

        public void OnWrite(Fields command)
        {
            if (command.Int("update") != 1)
            {
                return;
            }
            // yzc 受理：update=1 才算新命令，读到就清 0（拒收的也清）
            command["update"] = 0L;
            int type = (int)command.Int("taskType");
            if (type == 6)
            {
                WarnType = 0;
                WarnCode = 0;
                _log($"车{Device} 复位：告警清零");
                return;
            }
            if (type == 7)
            {
                // yzc 急停：当前动作就地停下（停在当前码值），work=0，不再改其他反馈
                if (_phase != Phase.Idle)
                {
                    _log($"车{Device} 急停：停在 {Location}（{CellText}）");
                }
                _phase = Phase.Idle;
                _path.Clear();
                Work = false;
                return;
            }
            // yzc 拒收：work=1（含受理后还没置 work 的这 100 ms）或有告警时忽略；6、7 不受此限
            if (Work || _phase != Phase.Idle || WarnType != 0)
            {
                _log($"车{Device} 忽略 taskType={type}：{(WarnType != 0 ? $"有告警 {WarnType}" : "正在执行")}");
                return;
            }
            _taskType = type;
            _direction = (int)command.Int("direction");
            _palletPlace = (int)command.Int("palletPlace");
            _chargeOn = (int)command.Int("chargeOn");
            _endQr = (int)command.Int("endQrCode");
            _path.Clear();
            if (type == 1 && !PlanMove((int)command.Int("startQrCode")))
            {
                return;
            }
            _phase = Phase.Accepting;
            _phaseMs = 0;
        }

        /// <summary>
        /// 行驶：从实际位置沿方向逐格走到终点。startQrCode 与实际位置不符只告警（改：原来从 startQrCode 出发）；
        /// 终点不在这条直线上或不在实际层：不执行，告警
        /// </summary>
        private bool PlanMove(int startQr)
        {
            if (startQr != Location)
            {
                Warn($"行驶起点 {startQr} 与实际位置 {Location}（{CellText}）不符，按实际位置出发");
            }
            int current = Location;
            for (int guard = 0; current != _endQr && guard < 10000; guard++)
            {
                if (_map == null || !_map.TryStep(current, Tier, _direction, out int next))
                {
                    _path.Clear();
                    Warn($"行驶终点 {_endQr} 不在 {Location}（{CellText}）沿方向 {_direction} 的直线上或不在实际层 {Tier}，不执行");
                    return false;
                }
                _path.Enqueue(next);
                current = next;
            }
            return true;
        }

        public void Tick(TimeSpan elapsed)
        {
            double ms = elapsed.TotalMilliseconds;
            switch (_phase)
            {
                case Phase.Accepting:
                    _phaseMs += ms;
                    if (_phaseMs < AcceptMs)
                    {
                        return;
                    }
                    Work = true;
                    _phase = Phase.Busy;
                    _busyMs = 0;
                    _actionMs = 0;
                    _actionDone = _taskType == 1 && _path.Count == 0;
                    return;

                case Phase.Busy:
                    _busyMs += ms;
                    if (!_actionDone)
                    {
                        _actionMs += ms;
                        if (_taskType == 1)
                        {
                            int step = Math.Max(1, SimClock.Scale(StepMs));
                            while (_path.Count > 0 && _actionMs >= step)
                            {
                                _actionMs -= step;
                                int from = Location;
                                Location = _path.Dequeue();
                                ReportedLocation = Location;
                                Raised?.Invoke("leave", from);
                                Raised?.Invoke("arrive", Location);
                            }
                            _actionDone = _path.Count == 0;
                        }
                        else
                        {
                            _actionDone = _actionMs >= SimClock.Scale(WorkMs);
                        }
                    }
                    // yzc 动作完成且 work=1 已保持够 busyHoldMs，才落结果并 work=0（结果和 work=0 同一帧，和老模拟器一致）
                    if (_actionDone && _busyMs >= BusyHoldMs)
                    {
                        Finish();
                    }
                    return;
            }
        }

        private void Finish()
        {
            _phase = Phase.Idle;
            string done = null;
            switch (_taskType)
            {
                case 1:
                    // 轮系：X 向走完置换向位；Y 向且从换向位出发，走完置中间位。顶升位、托盘检测位不变（载货行驶）
                    if (_direction is 1 or 2)
                    {
                        Middle = false;
                        Lift = false;
                        Turn = true;
                    }
                    else if (_direction is 3 or 4 && Turn)
                    {
                        Middle = true;
                        Lift = false;
                        Turn = false;
                    }
                    break;
                case 2:
                    {
                        // 1 顶升、2 中位、3 换向位
                        bool wasLifted = Lift;
                        if (_palletPlace is 1 or 2 or 3)
                        {
                            Middle = _palletPlace == 2;
                            Lift = _palletPlace == 1;
                            Turn = _palletPlace == 3;
                            // 托盘检测位：顶升时置 1（空顶时不置），换到其他位清 0
                            Pallet = _palletPlace == 1 && !EmptyLift;
                            if (_palletPlace == 1)
                            {
                                done = "lift";
                                // yzc 顶起来有托盘就当车上有一托货（不知道是哪托的占位货）；在输送线口顶的由规则换成口上那托
                                _cargo = Pallet ? new Cargo { Placeholder = true } : null;
                            }
                            else if (wasLifted)
                            {
                                done = "lower";
                            }
                        }
                        break;
                    }
                case 5:
                    // chargeOn=1 开：置开关位 + 充电正常（未打通时只置开关位）；其他值关：两位都清
                    ChargeOn = _chargeOn == 1;
                    ChargeOk = _chargeOn == 1 && !ChargeNotConnected;
                    break;
                    // 其他 taskType 只走 work 0→1→0（含义待确认）
            }
            Work = false;
            if (done != null)
            {
                Raised?.Invoke(done, Location);
            }
        }

        public void Fill(Fields feedback)
        {
            feedback["work"] = Work ? 1L : 0L;
            feedback["location"] = (long)ReportedLocation;   // 上报位置
            feedback["battery"] = (long)Battery;
            feedback["warnType"] = (long)WarnType;
            feedback["warnCode"] = (long)WarnCode;
            feedback["middle"] = Middle;
            feedback["lift"] = Lift;
            feedback["turn"] = Turn;
            feedback["chargeOn"] = ChargeOn;
            feedback["chargeOk"] = ChargeOk;
            feedback["pallet"] = Pallet;
        }

        // yzc 字段表页手改：和车表格里能改的一致（码值经 SetLocation 反查层）
        private static readonly string[] Editable = { "work", "location", "battery", "warnType", "warnCode", "middle", "lift", "turn", "chargeOn", "chargeOk", "pallet" };

        public System.Collections.Generic.IReadOnlyCollection<string> EditableFields => Editable;

        public bool TrySetField(string field, long value, out string error)
        {
            error = null;
            switch (field)
            {
                case "work": Work = value != 0; break;
                case "location": SetLocation((int)value); break;
                case "battery": Battery = (int)value; break;
                case "warnType": WarnType = (int)value; break;
                case "warnCode": WarnCode = (int)value; break;
                case "middle": Middle = value != 0; break;
                case "lift": Lift = value != 0; break;
                case "turn": Turn = value != 0; break;
                case "chargeOn": ChargeOn = value != 0; break;
                case "chargeOk": ChargeOk = value != 0; break;
                case "pallet": SetLoaded(value != 0); break;
                default: error = $"{field} 不能手改"; return false;
            }
            return true;
        }

        public object Get(string name) => name switch
        {
            "location" => Location,
            "tier" or "layer" => Tier,
            "cell" => CellText,
            "busy" => IsBusy,
            "work" => Work,
            "pallet" => Pallet,
            "loaded" => Pallet,
            "lift" => Lift,
            "fault" => WarnType != 0,
            "cargo" => _cargo,
            _ => null
        };

        public void Invoke(string operation, params object[] args)
        {
            switch (operation)
            {
                case "carry":
                    {
                        // yzc 随提升机升降：实际层跟着变，实际码值换成新层同列同排的码（共用码时不变）；上报的码值不变
                        int tier = Convert.ToInt32(args[0]);
                        if (_map != null && _map.TryShift(Location, Tier, tier, out int code))
                        {
                            Location = code;
                        }
                        Tier = tier;
                        break;
                    }
                case "setLocation":
                    SetLocation(Convert.ToInt32(args[0]));
                    break;
                case "stop":
                case "estop":
                    _phase = Phase.Idle;
                    _path.Clear();
                    Work = false;
                    break;
                case "setLoaded":
                    SetLoaded(Expr.Truthy(args[0]));
                    break;
                case "set" when (string)args[0] == "loaded":
                    SetLoaded(Expr.Truthy(args[1]));
                    break;
                default:
                    throw new ArgumentException($"智世车没有操作 {operation}");
            }
        }

        private void SetLoaded(bool loaded)
        {
            Pallet = loaded;
            if (!loaded)
            {
                _cargo = null;
            }
            else
            {
                _cargo ??= new Cargo { Placeholder = true };
            }
        }

        // ===== 交接（车在输送线口取放货）=====

        public int TransferMs => 0;

        public Cargo PeekCargo() => _cargo;

        public bool CanGive(DeviceKind to) => _cargo != null;

        public bool CanTake(DeviceKind from) => _cargo == null || _cargo.Placeholder;

        public void BeginTransfer(bool asSource, Cargo cargo)
        {
        }

        public void PauseTransfer(bool asSource, bool paused, Cargo cargo)
        {
        }

        public void CancelTransfer(bool asSource)
        {
        }

        public Cargo GiveCargo(DeviceKind to)
        {
            var cargo = _cargo;
            _cargo = null;
            return cargo;
        }

        public void TakeCargo(Cargo cargo, DeviceKind from, bool afterTransfer) => _cargo = cargo ?? new Cargo();

        private void Warn(string message)
        {
            _log($"车{Device} 告警：{message}");
            Raised?.Invoke("warn", message);
        }
    }
}

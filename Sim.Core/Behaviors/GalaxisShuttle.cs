using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.World;
using Kean.Tools.RgvSimulatorGui.Interactions;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Kean.Tools.RgvSimulatorGui.Behaviors
{
    /// <summary>
    /// GALAXIS 穿梭板（华德）《穿梭板与 MFC 交互报文》：自定义 TCP，车每 500 ms 推一帧心跳（宿主发），RCS 回心跳 / 下任务。
    /// 任务由 RCS 给方向（1–4 = X−、X+、Y−、Y+）、运动距离（mm）、起点和终点逻辑坐标 x/y/z，车不自己判断方向。
    /// 任务结果：收到回 1，做完回 0，任务号和上一条相同回 2，做不了回 3，定位异常申请自恢复回 4，不认识的任务类型回 123（错误编码页 ERR_C_RES_NO_HAVE_CMD）。
    /// </summary>
    /// <remarks>
    /// 协议没写清、这里先按常理定的（联调时再核对，关键处有 yzc 注释）：
    /// 1. 逻辑坐标在任务中保持起点，完成时更新为终点。每走满一格更新条码（属性 0 + x/y/z），未扫到码回 0。
    /// 2. 车坐标沿用旧四向车口径：x = 排、y = 列、z = 层，显示为「层-排-列」；交互层货位码仍按地图的「层-列-排」。
    /// 3. 执行中又来新任务（急停除外）：原地停下，新任务号回 3。
    /// 4. 急停 9：停车、置急停位、小车状态 4（管制静止），急停这条回 0；下一条非急停任务清掉急停。
    /// 5. 探货 11–14：做一个动作时间后回 0；界面“下次探货失败”时回 3。
    /// 6. 自恢复 20：先由界面注入“定位异常”（下一条运动任务走到 60% 停下，置定位异常位，回 4）；
    ///    收到 20 后按下发的距离反向回退，扫到码后坐标更新为 20 的起点坐标（全 0 时用出事那条任务的起点），清异常回 0。
    ///    回退超过下发距离 + 容差仍没扫到码：向前走一半距离到安全位置，置扫码失败报警，回 3 等 PES 处理。
    /// 7. 换向：方向轴和当前不一样（X↔Y）时先花一个动作时间换向，换向状态 0x24 = 主轨 X 向，0x13 = 子轨 Y 向。
    /// 8. 充电：终点站点类型 5（充电桩）的运动任务做完自动开始充电（小车状态 3，每 2 秒电量 +1），下一条运动任务自动停止充电。
    /// </remarks>
    internal sealed class GalaxisShuttle : IDeviceBehavior, IFieldEditable, ICargoHolder
    {
        public const int MoveXMinus = 1, MoveXPlus = 2, MoveYMinus = 3, MoveYPlus = 4, LiftTask = 5, LowerTask = 6, SetCoordTask = 7, ReleaseTask = 8,
            EStopTask = 9, ProbeXMinus = 11, ProbeXPlus = 12, ProbeYMinus = 13, ProbeYPlus = 14, RecoverTask = 20;

        public const int ResultDone = 0, ResultAccepted = 1, ResultDuplicate = 2, ResultError = 3, ResultRecoverRequest = 4, ResultNoSuchCommand = 123;

        public const int StatusReady = 1, StatusTask = 2, StatusCharging = 3, StatusControl = 4, StatusFault = 5, StatusManual = 6;

        /// <summary>换向状态：0x13 巷道–货位（子轨 Y 向），0x24 坡道–主轨道（主轨 X 向）</summary>
        public const int AxisY = 0x13, AxisX = 0x24;

        /// <summary>异常描述的位（字段表里同名的 bit 字段）：错误编码页 Err_state[n].Bit → 字节 n</summary>
        public static readonly (string Name, string Text)[] ErrorBits =
        {
            ("Err_Dingwei", "直行定位，未检测到定位点"), ("Err_HDingwei", "横行定位，未检测到定位点"), ("Err_MotoAct", "电机未激活"), ("Err_power_low", "电压低"),
            ("Err_movestop", "急停被激活"), ("Err_Scoder", "直行编码器误差大"), ("Err_Ccoder", "横行编码器误差大"), ("Err_Dingweiovertm", "定位超时"),
            ("err_location", "定位未开启"), ("err_scan", "扫码失败"), ("err_SZ", "切直行定位异常"), ("err_SH", "切横行定位异常"),
            ("err_jackdown", "顶升下到位失败"), ("err_jackup", "顶升上到位失败"), ("Err_obstacle_Z", "直行巷道有障碍物"), ("Err_obstacle_H", "横行巷道有障碍物"),
            ("err_driveF", "伺服伸缩叉驱动器报警"), ("err_driveZ", "伺服直行驱动器报警"), ("err_driveH", "伺服横行驱动器报警"), ("err_driveJ", "伺服顶升驱动器报警"),
            ("err_commF", "伺服伸缩叉驱动器通信中断"), ("err_commZ", "伺服直行驱动器通信中断"), ("err_commH", "伺服横行驱动器通信中断"), ("err_commJ", "伺服顶升驱动器通信中断"),
            ("err_rackFalling", "托盘倾斜或掉落"), ("err_jackOver", "举升上限报警"), ("err_takerack", "取货时货物未居车体正中"), ("err_sync", "举升不同步")
        };

        private static readonly HashSet<string> Editable = new(StringComparer.Ordinal)
        {
            "curX", "curY", "curZ", "electric", "palletStatus", "hasRack", "carStatus", "reserveStatus", "componentType", "usage"
        };

        private enum Phase { Idle, Accept, Turn, Move, Action, Recover, Protect }

        private readonly Action<string> _log;
        private readonly HashSet<string> _errors = new(StringComparer.Ordinal);
        private Phase _phase;
        private Job _task, _faultedTask;
        private long _faultMm;
        private double _phaseMs, _phaseTotalMs, _chargeMs, _drainMm;
        private (int X, int Y, int Z) _cell;
        private bool _recoverScanFail;
        private long _rollbackMm;

        private sealed class Job
        {
            public int No, Type, EndNodeType;
            public bool HasRack;
            public int FromX, FromY, FromZ, ToX, ToY, ToZ;
            public long DistanceMm;
            public int Cells => Math.Abs(ToX - FromX) + Math.Abs(ToY - FromY);
            public (int X, int Y, int Z) CellAt(int step) =>
                (FromX + Math.Sign(ToX - FromX) * step, FromY + Math.Sign(ToY - FromY) * step, FromZ);
            public string Summary;
        }

        public GalaxisShuttle(int deviceId, Action<string> log)
        {
            DeviceId = deviceId;
            _log = log ?? (_ => { });
        }

        public int DeviceId { get; }

        public DeviceKind Kind => DeviceKind.Car;

        public event Action<string, object> Raised;

        // ===== 参数（界面可改）=====

        /// <summary>和重庆车一样按格计时。任务距离只用于毫米反馈和耗电。</summary>
        public int StepMs { get; set; } = 1000;

        /// <summary>顶升、放下、换向、探货的耗时</summary>
        public int ActionMs { get; set; } = 1500;

        /// <summary>“接收成功”（结果 1）至少保持多久再开始做：RCS 按 500 ms 心跳采样，保持两拍</summary>
        public int AcceptHoldMs { get; set; } = 1000;

        /// <summary>任务里距离为 0 时，按格数 × 这个值估算距离</summary>
        public int MmPerCell { get; set; } = 1000;

        /// <summary>自恢复回退超过下发距离 + 这个容差仍没扫到码，进入保护分支</summary>
        public int RecoverToleranceMm { get; set; } = 100;

        // ===== 反馈状态 =====

        /// <summary>当前逻辑坐标（上报的），与行驶中或搭载提升机时的实际格分开。</summary>
        public int X, Y, Z;
        public (int X, int Y, int Z) ActualCell => _cell;
        public int TaskNo, TaskType, TaskResult;
        public long Distance;               // 当前任务已行驶 mm
        public int CarStatus = StatusReady;
        public int PalletStatus;            // 0 降 1 升 2 异常
        public int Axis = AxisX;            // 换向状态
        public int DriveDirection;          // 0 静止，1–4 同任务类型
        public bool Cargo;                  // 货格模式：车上实际载货；旧模式保留手工模拟值
        private bool _dropped;              // 本拍刚放下、还没被线口规则接走的货
        // 不使用静态全局仓库，也不隐式接入现场。只有启用联动的同组仿真车共享货格。
        public GalaxisShelfStock ShelfStock { get; init; }
        /// <summary>Optional station/conveyor bridge: return true if the drop was accepted by the port device.</summary>
        public Func<(int X, int Y, int Z), bool> TryStationPut { get; set; }
        /// <summary>Optional station/conveyor bridge: null = not a station cell; true/false = took or empty.</summary>
        public Func<(int X, int Y, int Z), bool?> TryStationTake { get; set; }
        public bool HasOverhead => Cargo || (PalletStatus == 0 && ShelfStock?.Has(_cell) == true);
        private bool CanEditShelf => !IsBusy && DriveDirection == 0 && PalletStatus == 0 && !Cargo && _cell.Z == Z;
        public int Battery = 90;
        public bool Charging;
        public int ComponentType;
        public long Usage;

        // ===== 故障注入 =====

        public bool StrictStart;            // 起点校验：起点和当前坐标不符回 3（默认关：照 RCS 给的起点出发）
        public bool EmptyLift;              // 空顶：顶升后不置有货
        public bool ProbeFail;              // 下次探货回 3（一次性）
        public bool FailNextTask;           // 下一条任务回 3（一次性）
        public bool LocateFaultNext;        // 下一条运动任务走到 60% 定位异常，回 4 申请自恢复（一次性）
        public bool RecoverScanFailNext;    // 下一条自恢复任务回退超容差仍扫不到码（一次性）

        public int Writes;
        public string LastWrite = "-";

        public bool IsBusy => _phase != Phase.Idle;

        public bool HasFault => _errors.Count > 0;

        public IReadOnlyCollection<string> Errors => _errors;

        public string ErrorText => _errors.Count == 0 ? "—" : string.Join("、", ErrorBits.Where(e => _errors.Contains(e.Name)).Select(e => e.Text));

        /// <summary>当前显示位置「层-排-列」；行驶中跟随条码格逐格推进，协议逻辑坐标仍按厂家口径保持起点</summary>
        public string Position => CarText(_cell.Z, _cell.X, _cell.Y);

        /// <summary>交互层、小地图用的当前货位码「层-列-排」</summary>
        public string CellCode => CellText(_cell.Z, _cell.Y, _cell.X);

        /// <summary>反馈帧 curX / curY / curZ 对应的逻辑货位码（厂家口径：任务中保持起点）</summary>
        public string ReportedCellCode => CellText(Z, Y, X);

        public long Barcode => _errors.Contains("Err_Dingwei") || _errors.Contains("Err_HDingwei") || _errors.Contains("err_scan")
            ? 0L : (long)_cell.X << 16 | (long)_cell.Y << 8 | (long)Z;   // 层用上报层：乘提升机途中不随轿厢变，收到“设置坐标 7”才变

        public string StateText => _phase switch
        {
            Phase.Accept => $"接收 {TypeText(TaskType)}",
            Phase.Turn => "换向中",
            Phase.Move => $"{TypeText(TaskType)} {Math.Abs(_cell.X - X) + Math.Abs(_cell.Y - Y)}/{_task.Cells} 格",
            Phase.Action => TypeText(TaskType),
            Phase.Recover => $"自恢复回退 {Distance}/{_rollbackMm} mm",
            Phase.Protect => "自恢复保护前行",
            _ => CarStatus switch
            {
                StatusCharging => "充电中",
                StatusControl => _errors.Contains("Err_movestop") ? "急停" : "管制静止",
                StatusFault => "异常",
                StatusManual => "手动移动",
                _ => HasFault ? "异常" : "就绪"
            }
        };

        public string StateKind => _phase != Phase.Idle ? "run"
            : HasFault || CarStatus == StatusFault ? "fault"
            : CarStatus is StatusCharging or StatusControl ? "wait"
            : TaskResult == ResultDone && TaskNo != 0 ? "done" : "";

        public string ResultText => TaskNo == 0 ? "—" : ResultName(TaskResult);

        /// <summary>手工改当前车坐标（「层-排-列」）</summary>
        public bool TrySetPosition(string text)
        {
            if (ShelfStock != null && !CanEditShelf) return false;
            var parts = (text ?? "").Split(new[] { '-', ',', ' ', '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3
                || !byte.TryParse(parts[0], out var tier)
                || !byte.TryParse(parts[1], out var row)
                || !byte.TryParse(parts[2], out var bay))
            {
                return false;
            }
            SetPosition(row, bay, tier);
            return true;
        }

        private void SetPosition(int x, int y, int z)
        {
            _cell = (x, y, z);
            (X, Y, Z) = _cell;
        }

        // ===== 收任务 =====

        public void OnWrite(Fields f)
        {
            var task = new Job
            {
                No = (int)f.Int("taskNo"),
                Type = (int)f.Int("taskType"),
                DistanceMm = f.Int("distance"),
                FromX = (int)f.Int("startX"), FromY = (int)f.Int("startY"), FromZ = (int)f.Int("startZ"),
                ToX = (int)f.Int("endX"), ToY = (int)f.Int("endY"), ToZ = (int)f.Int("endZ"),
                HasRack = f.Int("hasRack") != 0,
                EndNodeType = (int)f.Int("taskEndNodeType")
            };
            task.Summary = $"#{task.No} {TypeText(task.Type)} {CarText(task.FromZ, task.FromX, task.FromY)}→{CarText(task.ToZ, task.ToX, task.ToY)}"
                + (task.DistanceMm > 0 ? $" {task.DistanceMm}mm" : "") + (task.EndNodeType != 0 ? $" 终点{NodeTypeText(task.EndNodeType)}" : "");
            if (task.No == 0 && task.Type == 0)
            {
                return; // 全 0 的帧（不是任务）
            }
            Writes++;
            LastWrite = task.Summary;
            _log($"穿梭板{DeviceId} 收到任务 {task.Summary}");

            // yzc 任务号和上一条相同：重复任务。没在做就回 2；正在做的同一条（RCS 重发）不打断，照做完回 0
            if (task.No == TaskNo && task.Type == TaskType)
            {
                if (_phase == Phase.Idle)
                {
                    TaskResult = ResultDuplicate;
                    _log($"穿梭板{DeviceId} 任务 #{task.No} 重复，回 2");
                }
                return;
            }
            if (task.Type == EStopTask)
            {
                EStop(task);
                return;
            }
            if (_phase != Phase.Idle)
            {
                // yzc 执行中来了新任务：原地停下，新任务号回 3（协议说“任务完成时一定可以发下一段”，执行中不该来新任务）
                Warn($"任务 #{_task?.No} 还没做完又收到 #{task.No}，原地停下，回 3");
                StopInPlace();
                Reject(task, ResultError);
                return;
            }
            if (_errors.Contains("Err_movestop"))
            {
                _errors.Remove("Err_movestop");
                _log($"穿梭板{DeviceId} 新任务清掉急停");
            }
            if (task.Type != RecoverTask && _errors.Count > 0)
            {
                Reject(task, ResultError, $"有异常（{ErrorText}），先清异常");
                return;
            }
            if (FailNextTask)
            {
                FailNextTask = false;
                Reject(task, ResultError, "按“下条任务异常”回 3");
                return;
            }
            switch (task.Type)
            {
                case MoveXMinus or MoveXPlus or MoveYMinus or MoveYPlus:
                    if (!CheckMove(task, out string problem))
                    {
                        Reject(task, ResultError, problem);
                        return;
                    }
                    break;
                case LiftTask or LowerTask or SetCoordTask or ReleaseTask or ProbeXMinus or ProbeXPlus or ProbeYMinus or ProbeYPlus:
                    break;
                case RecoverTask:
                    if (_faultedTask == null && !_errors.Contains("Err_Dingwei") && !_errors.Contains("Err_HDingwei"))
                    {
                        Reject(task, ResultError, "没有定位异常，不用自恢复");
                        return;
                    }
                    if (task.DistanceMm <= 0)
                    {
                        Reject(task, ResultError, "自恢复要给回退距离");
                        return;
                    }
                    break;
                default:
                    Reject(task, ResultNoSuchCommand, $"不认识的任务类型 {task.Type}");
                    return;
            }
            Accept(task);
        }

        private bool CheckMove(Job task, out string problem)
        {
            problem = null;
            bool alongX = task.Type is MoveXMinus or MoveXPlus;
            int sign = task.Type is MoveXPlus or MoveYPlus ? 1 : -1;
            int delta = alongX ? task.ToX - task.FromX : task.ToY - task.FromY;
            bool otherSame = alongX ? task.ToY == task.FromY : task.ToX == task.FromX;
            // yzc 方向由 RCS 给，车只核对起终点和方向是否一致（同层、另一轴不变、沿给定方向）
            if (task.ToZ != task.FromZ || !otherSame || Math.Sign(delta) != sign)
            {
                problem = $"方向 {TypeText(task.Type)} 和起点 {CarText(task.FromZ, task.FromX, task.FromY)}、终点 {CarText(task.ToZ, task.ToX, task.ToY)} 对不上";
                return false;
            }
            if (ShelfStock != null && (task.HasRack != Cargo || PalletStatus != (Cargo ? 1 : 0)))
            {
                problem = "普通货格演练：下发载荷、托板与实际载货不一致";
                return false;
            }
            if ((task.FromX, task.FromY, task.FromZ) != _cell)
            {
                if (StrictStart || ShelfStock != null)
                {
                    problem = $"起点 {CarText(task.FromZ, task.FromX, task.FromY)} 不是车当前坐标 {Position}";
                    return false;
                }
                Warn($"起点 {CarText(task.FromZ, task.FromX, task.FromY)} 不是当前坐标 {Position}，按 RCS 给的起点出发");
            }
            return true;
        }

        private void Accept(Job task)
        {
            _task = task;
            TaskNo = task.No;
            TaskType = task.Type;
            TaskResult = ResultAccepted;
            Distance = 0;
            DriveDirection = 0;
            CarStatus = StatusTask;
            if (IsMove(task.Type))
            {
                SetPosition(task.FromX, task.FromY, task.FromZ);
                if (task.DistanceMm <= 0)
                {
                    task.DistanceMm = task.Cells * (long)Math.Max(1, MmPerCell);
                }
                if (Charging)
                {
                    Charging = false;
                    _log($"穿梭板{DeviceId} 收到运动任务，停止充电");
                }
            }
            Enter(Phase.Accept);
        }

        private void Reject(Job task, int result, string why = null)
        {
            TaskNo = task.No;
            TaskType = task.Type;
            TaskResult = result;
            if (why != null)
            {
                Warn($"任务 #{task.No} 回 {result}：{why}");
            }
        }

        private void EStop(Job task)
        {
            StopInPlace();
            _errors.Add("Err_movestop");
            CarStatus = StatusControl;
            TaskNo = task.No;
            TaskType = task.Type;
            TaskResult = ResultDone;
            Warn("急停");
        }

        /// <summary>原地停下，保留最后经过的格、已走距离和协议起点。</summary>
        private void StopInPlace()
        {
            _phase = Phase.Idle;
            DriveDirection = 0;
            if (CarStatus == StatusTask)
            {
                CarStatus = StatusReady;
            }
        }

        // ===== 推进 =====

        public void Tick(TimeSpan elapsed)
        {
            double ms = elapsed.TotalMilliseconds;
            _dropped = false;
            if (Charging)
            {
                _chargeMs += ms;
                while (_chargeMs >= 2000)
                {
                    _chargeMs -= 2000;
                    Battery = Math.Min(100, Battery + 1);
                }
            }
            // 同一拍可能跨过接收、换向和多个格，余下的时间交给下一阶段。
            while (_phase != Phase.Idle)
            {
                double duration = DurationMs();
                if (_phaseTotalMs > 0 && duration != _phaseTotalMs)
                {
                    // 运行中调每格耗时或倍率，保留已经走完的格和当前格内进度。
                    _phaseMs *= duration / _phaseTotalMs;
                }
                _phaseTotalMs = duration;
                double used = Math.Min(ms, Math.Max(0, duration - _phaseMs));
                if (_phase == Phase.Move && LocateFaultNext)
                {
                    // 卡顿时也在 60% 处停下，若途中才点故障且已过该位置，就原地停。
                    used = Math.Min(used, Math.Max(0, duration * 0.6 - _phaseMs));
                }
                _phaseMs += used;
                ms -= used;
                if (_phase is Phase.Move or Phase.Recover or Phase.Protect)
                {
                    Drive();
                    if (_phase == Phase.Idle)
                    {
                        return;
                    }
                }
                if (_phaseMs < duration)
                {
                    return;
                }
                switch (_phase)
                {
                    case Phase.Accept:
                        Begin();
                        break;
                    case Phase.Turn:
                        Axis = TargetAxis(_task.Type);
                        _log($"穿梭板{DeviceId} 换向完成：{AxisText(Axis)}");
                        StartMove();
                        break;
                    case Phase.Action:
                        FinishAction();
                        break;
                    case Phase.Move:
                        (X, Y, Z) = _cell;
                        if (_task.EndNodeType == 5)
                        {
                            Charging = true;
                            _chargeMs = 0;
                            _log($"穿梭板{DeviceId} 到充电桩 {Position}，开始充电");
                        }
                        Complete(ResultDone);
                        break;
                    case Phase.Recover:
                    case Phase.Protect:
                        FinishRecovery();
                        break;
                }
            }
        }

        private double DurationMs()
        {
            int step = Math.Max(1, SimClock.Scale(StepMs));
            return _phase switch
            {
                Phase.Accept => AcceptHoldMs, // 两个心跳按真实时间保持
                Phase.Turn or Phase.Action => SimClock.Scale(ActionMs),
                Phase.Move => _task.Cells * (double)step,
                // 恢复按原任务的格距半速行驶，手工注入的定位异常没有原任务，使用标称格距。
                Phase.Recover => 2.0 * step * _rollbackMm / RecoveryCellMm,
                Phase.Protect => 2.0 * step * (_task.DistanceMm / 2) / RecoveryCellMm,
                _ => 0
            };
        }

        private double RecoveryCellMm => _faultedTask == null ? Math.Max(1, MmPerCell)
            : (double)_faultedTask.DistanceMm / _faultedTask.Cells;

        private void Begin()
        {
            switch (_task.Type)
            {
                case MoveXMinus or MoveXPlus or MoveYMinus or MoveYPlus:
                    if (Axis != TargetAxis(_task.Type))
                    {
                        Enter(Phase.Turn);
                        return;
                    }
                    StartMove();
                    break;
                case RecoverTask:
                    DriveDirection = Opposite(_faultedTask?.Type ?? (Axis == AxisY ? MoveYMinus : MoveXMinus));
                    _recoverScanFail = RecoverScanFailNext;
                    RecoverScanFailNext = false;
                    _rollbackMm = _task.DistanceMm + (_recoverScanFail ? RecoverToleranceMm : 0);
                    Enter(Phase.Recover);
                    break;
                case SetCoordTask:
                    // 换层后，任务 7 的起点是当前层提升机坐标。
                    SetPosition(_task.FromX, _task.FromY, _task.FromZ);
                    _log($"穿梭板{DeviceId} 坐标设为 {Position}");
                    Complete(ResultDone);
                    break;
                case ReleaseTask:
                    Complete(ResultDone);
                    break;
                default:
                    Enter(Phase.Action);
                    break;
            }
        }

        private void StartMove()
        {
            DriveDirection = _task.Type;
            Enter(Phase.Move);
        }

        private void Drive()
        {
            double fraction = _phaseTotalMs <= 0 ? 1 : Math.Min(1, _phaseMs / _phaseTotalMs);
            long before = Distance;
            if (_phase == Phase.Move)
            {
                Distance = (long)Math.Round(_task.DistanceMm * fraction);
                // 直接用耗时整除每格时长，避免毫米取整或浮点误差让条码提前/延后跳格。
                int steps = (int)(_phaseMs / (_phaseTotalMs / _task.Cells));
                AdvancePathEvents(_task.CellAt(steps));
                if (LocateFaultNext && _phaseMs >= _phaseTotalMs * 0.6)
                {
                    LocateFaultNext = false;
                    _faultedTask = _task;
                    _faultMm = Distance;
                    _errors.Add(Axis == AxisX ? "Err_Dingwei" : "Err_HDingwei");
                    StopInPlace();
                    CarStatus = StatusFault;
                    TaskResult = ResultRecoverRequest;
                    Warn($"任务 #{_task.No} 走到 {Distance} mm 定位异常，回 4 申请自恢复");
                }
            }
            else
            {
                Distance = _phase == Phase.Recover ? (long)Math.Round(_rollbackMm * fraction)
                    : _rollbackMm - (long)Math.Round((_task.DistanceMm / 2) * fraction);
                if (_faultedTask != null)
                {
                    double cells = Math.Max(0, _faultMm - Distance) / RecoveryCellMm;
                    int current = Math.Abs(_cell.X - _faultedTask.FromX) + Math.Abs(_cell.Y - _faultedTask.FromY);
                    int steps = _phase == Phase.Recover ? Math.Min(current, (int)Math.Ceiling(cells))
                        : Math.Max(current, (int)Math.Floor(cells));
                    AdvancePathEvents(_faultedTask.CellAt(steps));
                }
            }
            _drainMm += Math.Abs(Distance - before);
            if (_drainMm >= 20000)
            {
                Battery = Math.Max(1, Battery - (int)(_drainMm / 20000));
                _drainMm %= 20000;
            }
        }

        private void FinishRecovery()
        {
            if (_phase == Phase.Recover && _recoverScanFail)
            {
                // 超过容差仍未扫码，切回原方向，前行下发距离的一半再报警。
                DriveDirection = Opposite(DriveDirection);
                Enter(Phase.Protect);
                return;
            }
            if (_phase == Phase.Protect)
            {
                _faultMm = Math.Max(0, _faultMm - Distance);
                _errors.Add("err_scan");
                StopInPlace();
                CarStatus = StatusFault;
                TaskResult = ResultError;
                Warn($"任务 #{_task.No} 回退 {_rollbackMm} mm 未扫到码，前行 {_task.DistanceMm / 2} mm 到 {Position}，置扫码失败报警");
                return;
            }
            bool given = _task.FromX != 0 || _task.FromY != 0 || _task.FromZ != 0;
            var target = given ? (_task.FromX, _task.FromY, _task.FromZ) : _faultedTask?.CellAt(0) ?? (X, Y, Z);
            if (_cell != target)
            {
                Raised?.Invoke("leave", CellCode);
                _cell = target;
                Raised?.Invoke("arrive", CellCode);
            }
            (X, Y, Z) = _cell;
            _errors.Remove("Err_Dingwei");
            _errors.Remove("Err_HDingwei");
            _errors.Remove("err_scan");
            _faultedTask = null;
            _faultMm = 0;
            _log($"穿梭板{DeviceId} 自恢复完成，扫到码，坐标 {Position}");
            Complete(ResultDone);
        }

        private void FinishAction()
        {
            if (ShelfStock != null && _task.Type is LiftTask or LowerTask)
            {
                FinishShelfAction();
                return;
            }
            switch (_task.Type)
            {
                case LiftTask:
                    PalletStatus = 1;
                    Cargo = !EmptyLift;
                    Raised?.Invoke("lift", CellCode);
                    break;
                case LowerTask:
                    PalletStatus = 0;
                    // 事件只是排队，本拍末尾才分派给规则：车先清空，放下的这托留到下一拍开始前给线口规则接走；
                    // 线口不收时规则把货放回车上（loaded = true）；普通货位没有规则，就是放在货位里。
                    _dropped = Cargo;
                    Cargo = false;
                    Raised?.Invoke("lower", CellCode);
                    break;
                case ProbeXMinus or ProbeXPlus or ProbeYMinus or ProbeYPlus:
                    if (ProbeFail)
                    {
                        ProbeFail = false;
                        Warn($"探货 #{_task.No} 按“探货失败”回 3");
                        Complete(ResultError);
                        return;
                    }
                    break;
            }
            Complete(ResultDone);
        }

        // 只模拟同一普通格内取放。高/低是机械状态，不代表物料已交接。
        private void FinishShelfAction()
        {
            var cell = (X, Y, Z);
            bool startGiven = _task.FromX != 0 || _task.FromY != 0 || _task.FromZ != 0;
            bool endGiven = _task.ToX != 0 || _task.ToY != 0 || _task.ToZ != 0;
            bool lift = _task.Type == LiftTask;
            // 兼容已有手工面板原地命令的全零坐标；给定地址时必须是本车当前格。
            if (_cell.Z != Z || _task.DistanceMm != 0 || (startGiven && cell != (_task.FromX, _task.FromY, _task.FromZ))
                || (endGiven && cell != (_task.ToX, _task.ToY, _task.ToZ)) || _task.HasRack != !lift
                || (lift ? PalletStatus != 0 || Cargo : PalletStatus != 1))
            {
                Warn("普通货格演练：当前姿态、任务参数或位置不匹配，未交接");
                Complete(ResultError);
                return;
            }
            if (lift)
            {
                if (TryStationTake != null)
                {
                    var taken = TryStationTake(cell);
                    if (taken != null)
                    {
                        Cargo = !EmptyLift && taken.Value;
                        PalletStatus = 1;
                        if (Cargo) Raised?.Invoke("lift", CellCode);
                        else _log($"穿梭板{DeviceId} 托板已升，站台口未取到货物");
                        Complete(ResultDone);
                        return;
                    }
                }
                Cargo = !EmptyLift && ShelfStock.TryTake(cell);
                PalletStatus = 1;
                // 保留原空顶信号：动作完成不等于取得货物，不广播物料移交。
                if (Cargo) Raised?.Invoke("lift", CellCode);
                else _log($"穿梭板{DeviceId} 托板已升，未取到货物");
            }
            else
            {
                bool carried = Cargo;
                if (carried && TryStationPut != null && TryStationPut(cell))
                {
                    PalletStatus = 0;
                    Cargo = false;
                    Raised?.Invoke("lower", CellCode);
                    Complete(ResultDone);
                    return;
                }
                if (carried && !ShelfStock.TryPut(cell))
                {
                    Warn("普通货格演练：目标已有货，货物留在车上");
                    Complete(ResultError);
                    return;
                }
                PalletStatus = 0;
                Cargo = false;
                if (carried) Raised?.Invoke("lower", CellCode);
            }
            Complete(ResultDone);
        }

        private void Complete(int result)
        {
            _phase = Phase.Idle;
            DriveDirection = 0;
            TaskResult = result;
            CarStatus = Charging ? StatusCharging : StatusReady;
            _log($"穿梭板{DeviceId} 任务 #{_task.No} {TypeText(_task.Type)} 完成，回 {result}");
        }

        private void Enter(Phase phase)
        {
            _phase = phase;
            _phaseMs = _phaseTotalMs = 0;
        }

        /// <summary>单拍跨多格也逐格更新实际位置，在每个到达事件中都能读到那一格。</summary>
        private void AdvancePathEvents((int X, int Y, int Z) target)
        {
            while (_cell != target)
            {
                string from = CellCode;
                _cell = (_cell.X + Math.Sign(target.X - _cell.X), _cell.Y + Math.Sign(target.Y - _cell.Y), target.Z);
                Raised?.Invoke("leave", from);
                Raised?.Invoke("arrive", CellCode);
            }
        }

        // ===== 反馈 =====

        public void Fill(Fields f)
        {
            f["taskNo"] = (long)TaskNo;
            f["taskResult"] = (long)TaskResult;
            f["curX"] = (long)X;
            f["curY"] = (long)Y;
            f["curZ"] = (long)Z;
            f["distance"] = Distance;
            f["curBarcode"] = Barcode;
            f["carStatus"] = (long)(Charging && _phase == Phase.Idle && CarStatus == StatusReady ? StatusCharging : CarStatus);
            f["palletStatus"] = (long)PalletStatus;
            f["reserveStatus"] = (long)Axis;
            f["driveDirection"] = (long)DriveDirection;
            // yzc 上方货物状态：0 有货 1 无货（和下发的“是否带货”反着）
            f["hasRack"] = HasOverhead ? 0L : 1L;
            f["electric"] = (long)Battery;
            f["componentType"] = (long)ComponentType;
            f["usage"] = Usage;
            foreach (var (name, _) in ErrorBits)
            {
                f[name] = _errors.Contains(name) ? 1L : 0L;
            }
        }

        public Fields FeedbackFields()
        {
            var f = new Fields();
            Fill(f);
            return f;
        }

        // ===== 故障 =====

        /// <summary>置 / 清一个异常位（界面）</summary>
        public void SetError(string name, bool on)
        {
            if (on)
            {
                _errors.Add(name);
                if (_phase != Phase.Idle)
                {
                    StopInPlace();
                    TaskResult = ResultError;
                }
                CarStatus = StatusFault;
                Warn($"置异常：{ErrorBits.FirstOrDefault(e => e.Name == name).Text ?? name}");
            }
            else
            {
                _errors.Remove(name);
            }
            if (_errors.Count == 0 && CarStatus is StatusFault or StatusControl)
            {
                CarStatus = Charging ? StatusCharging : StatusReady;
            }
        }

        /// <summary>清全部异常（含急停、定位异常）</summary>
        public void ClearErrors()
        {
            _errors.Clear();
            _faultedTask = null;
            _faultMm = 0;
            if (CarStatus is StatusFault or StatusControl)
            {
                CarStatus = Charging ? StatusCharging : StatusReady;
            }
            _log($"穿梭板{DeviceId} 清异常");
        }

        /// <summary>中止当前任务（界面）：原地停，回 3</summary>
        public void Abort()
        {
            if (_phase == Phase.Idle)
            {
                return;
            }
            StopInPlace();
            TaskResult = ResultError;
            Warn($"任务 #{TaskNo} 手工中止，回 3");
        }

        // ===== 字段表页手改 =====

        public IReadOnlyCollection<string> EditableFields => Editable.Concat(ErrorBits.Select(e => e.Name)).ToList();

        public bool TrySetField(string field, long value, out string error)
        {
            error = null;
            if (ShelfStock != null)
            {
                if (field == "palletStatus" || (!CanEditShelf && field is "curX" or "curY" or "curZ" or "hasRack"))
                {
                    error = "普通货格演练：托板仅随动作改变，位置和货格仅允许低位空车静止时编辑";
                    return false;
                }
                if (field == "hasRack")
                {
                    if (value is not (0 or 1)) { error = "上方货物只接受 0 或 1"; return false; }
                    if (value == 0) ShelfStock.TryPut((X, Y, Z));
                    else ShelfStock.TryTake((X, Y, Z));
                    return true;
                }
            }
            if (ErrorBits.Any(e => e.Name == field))
            {
                SetError(field, value != 0);
                return true;
            }
            switch (field)
            {
                case "curX": X = _cell.X = (int)value; break;
                case "curY": Y = _cell.Y = (int)value; break;
                case "curZ": Z = _cell.Z = (int)value; break;
                case "electric": Battery = (int)Math.Clamp(value, 0, 100); break;
                case "palletStatus": PalletStatus = (int)value; break;
                case "hasRack": Cargo = value == 0; break;
                case "carStatus": CarStatus = (int)value; break;
                case "reserveStatus": Axis = (int)value; break;
                case "componentType": ComponentType = (int)value; break;
                case "usage": Usage = value; break;
                default: error = $"{field} 不能手改"; return false;
            }
            return true;
        }

        // ===== 交互层 =====

        public object Get(string name) => name switch
        {
            "cell" => CellCode,
            "reported" => ReportedCellCode,
            "tier" or "layer" => _cell.Z,
            "busy" => IsBusy,
            "pallet" => Cargo,
            // 普通货格模式由 ShelfStock/站台桥自己交接；旧模式（本项目 GUI 的 galaxis-2f-full）
            // 由交互规则做车↔层间线交接，因此把车上的货暴露给规则。
            "cargo" => PeekCargo(),
            "loaded" => Cargo,
            _ => null
        };

        public void Invoke(string operation, params object[] args)
        {
            switch (operation)
            {
                case "carry":
                    // yzc 随提升机换层：只改实际层，上报的 z 不变，等 RCS 发“设置坐标 7”
                    _cell.Z = Convert.ToInt32(args[0]);
                    break;
                case "set" when args.Length == 2 && args[0] is string field && field == "loaded":
                    // 交互规则在“口上没货”的 else 分支会置 loaded=false。
                    if (ShelfStock == null) Cargo = Expr.Truthy(args[1]);
                    break;
                case "abort":
                    Abort();
                    break;
                default:
                    throw new ArgumentException($"穿梭板没有操作 {operation}");
            }
        }

        // ===== 车↔输送线口货物交接（普通货格模式仍走 ShelfStock 桥，不启用这里）=====

        public int TransferMs => 0;

        public Cargo PeekCargo() => CanGive(DeviceKind.Conveyor) ? new Cargo { Placeholder = true } : null;

        public bool CanGive(DeviceKind to) => ShelfStock == null && (Cargo || _dropped);

        public bool CanTake(DeviceKind from) => ShelfStock == null;

        public void BeginTransfer(bool asSource, Cargo cargo) { }

        public void PauseTransfer(bool asSource, bool paused, Cargo cargo) { }

        public void CancelTransfer(bool asSource) { }

        public Cargo GiveCargo(DeviceKind to)
        {
            if (ShelfStock != null) return null;
            var cargo = new Cargo { Placeholder = true };
            Cargo = _dropped = false;
            return cargo;
        }

        public void TakeCargo(Cargo cargo, DeviceKind from, bool afterTransfer)
        {
            if (ShelfStock == null) Cargo = cargo != null;
        }

        private void Warn(string message)
        {
            _log($"穿梭板{DeviceId} 注意：{message}");
            Raised?.Invoke("warn", message);
        }

        // ===== 工具 =====

        private static bool IsMove(int type) => type is MoveXMinus or MoveXPlus or MoveYMinus or MoveYPlus;

        private static int TargetAxis(int type) => type is MoveXMinus or MoveXPlus ? AxisX : AxisY;

        private static int Opposite(int type) => type switch { MoveXMinus => MoveXPlus, MoveXPlus => MoveXMinus, MoveYMinus => MoveYPlus, MoveYPlus => MoveYMinus, _ => 0 };

        internal static string CellText(int tier, int bay, int row) => $"{tier:D2}-{bay:D2}-{row:D2}";

        /// <summary>车坐标文本「层-排-列」：旧四向车项目统一样式</summary>
        internal static string CarText(int tier, int row, int bay) => $"{tier:D2}-{row:D2}-{bay:D2}";

        public static string AxisText(int axis) => axis switch { AxisX => "主轨 X 向", AxisY => "子轨 Y 向", _ => $"0x{axis:x2}" };

        public static string TypeText(int type) => type switch
        {
            0 => "—",
            MoveXMinus => "X−运动",
            MoveXPlus => "X+运动",
            MoveYMinus => "Y−运动",
            MoveYPlus => "Y+运动",
            LiftTask => "顶升",
            LowerTask => "放下",
            SetCoordTask => "设置坐标",
            ReleaseTask => "解除管制",
            EStopTask => "急停",
            ProbeXMinus => "X−探货",
            ProbeXPlus => "X+探货",
            ProbeYMinus => "Y−探货",
            ProbeYPlus => "Y+探货",
            RecoverTask => "自恢复",
            _ => $"类型{type}"
        };

        public static string ResultName(int result) => result switch
        {
            ResultDone => "0 完成",
            ResultAccepted => "1 已接收",
            ResultDuplicate => "2 重复",
            ResultError => "3 异常",
            ResultRecoverRequest => "4 申请自恢复",
            ResultNoSuchCommand => "123 无此命令",
            _ => result.ToString()
        };

        public static string NodeTypeText(int type) => type switch
        {
            0 => "普通站点",
            1 => "转弯板",
            2 => "提升机等待位",
            3 => "提升机",
            5 => "充电桩",
            6 => "货位定位板",
            _ => $"类型{type}"
        };

        public static string StatusText(int status) => status switch
        {
            StatusReady => "1 就绪",
            StatusTask => "2 任务中",
            StatusCharging => "3 充电中",
            StatusControl => "4 管制静止",
            StatusFault => "5 异常",
            StatusManual => "6 手动移动",
            _ => status.ToString()
        };
    }
}

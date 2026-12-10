using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.World;
using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Kean.Tools.RgvSimulatorGui.Behaviors
{
    /// <summary>
    /// 世仓车 WCS→PLC 的一条命令（字段表 shicang-rgv 的 commandFields），口径见合肥 RCS 的 FourWayVehicleAbstractDriver.EncodeOutput
    /// </summary>
    internal sealed class HfflCommand
    {
        public int Door;        // 安全门（RCS 里叫 Heart，实际填的是 intDoorOpen）
        public int Id;          // 命令序列号（RCS 每次发送都换一个新的 TaskIDSend）
        public int Type;        // 命令类型：1 直行 2 先换向再直行 3 取货 4 放货 5 充电 6 取消充电
        public int TaskId;      // 任务序列号（RCS 的小任务号 instructions_no）
        public int FromBay, FromRow, FromTier;
        public int ToBay, ToRow, ToTier;
        public byte[] PalletId = new byte[20];   // 托盘号（ASCII 20 字节）
        public int PointCount;  // 经过的货格数

        public static HfflCommand Parse(Fields f) => new()
        {
            Door = (int)f.Int("Heart"),
            Id = (int)f.Int("CommandID"),
            Type = (int)f.Int("CommandType"),
            TaskId = (int)f.Int("TaskID"),
            FromBay = (int)f.Int("FromBay"),
            FromRow = (int)f.Int("FromRow"),
            FromTier = (int)f.Int("FromTier"),
            ToBay = (int)f.Int("ToBay"),
            ToRow = (int)f.Int("ToRow"),
            ToTier = (int)f.Int("ToTier"),
            PalletId = PalletBytes(f.Text("PalletID")),
            PointCount = (int)f.Int("Point_Count")
        };

        /// <summary>界面上手工下命令：按 RCS 的写法给字段（只填序列号、类型、任务号、起终点），由协议层编成 110 字节</summary>
        public static Fields Build(int id, int type, int taskId, int fromTier, int fromBay, int fromRow, int toTier, int toBay, int toRow) => new()
        {
            ["CommandID"] = (long)id,
            ["CommandType"] = (long)type,
            ["TaskID"] = (long)taskId,
            ["FromBay"] = (long)fromBay,
            ["FromRow"] = (long)fromRow,
            ["FromTier"] = (long)fromTier,
            ["ToBay"] = (long)toBay,
            ["ToRow"] = (long)toRow,
            ["ToTier"] = (long)toTier
        };

        /// <summary>字段表解出的托盘号（遇 0x00 截断）还原成 20 字节，后面补 0x00</summary>
        private static byte[] PalletBytes(string text)
        {
            var bytes = new byte[20];
            Encoding.Latin1.GetBytes(text.Length > 20 ? text[..20] : text).CopyTo(bytes, 0);
            return bytes;
        }

        public string From => ShicangRgv.CellText(FromTier, FromBay, FromRow);

        public string To => ShicangRgv.CellText(ToTier, ToBay, ToRow);

        public string Pallet => ShicangRgv.AsciiText(PalletId);

        public string Summary => $"#{Id} {ShicangRgv.TypeText(Type)} {From}→{To}";

        public string Describe() =>
            $"命令 #{Id} {ShicangRgv.TypeText(Type)}，起点 {From} → 终点 {To}，任务号 {TaskId}" +
            (PointCount > 0 ? $"，经过 {PointCount} 格" : "") +
            (Pallet.Length > 0 ? $"，托盘 {Pallet}" : "");
    }

    /// <summary>
    /// 世仓 RGV（层列排定位，字段表 shicang-rgv：DB552 命令 110 字节、DB553 反馈 84 字节），规则见设计文档第 5 节 ShicangRgv 表。
    /// 收到命令 → 状态 1（接收，至少保持 <see cref="AcceptHoldMs"/>）→ 3（执行中）→ 4（完成）；中止 → 6；
    /// RCS 收到完成后再写 20 字节应答帧（header=2，命令号/类型为 0），这里清回 0（空闲）。
    /// 执行中再收到命令放进缓存（缓存号 / 缓存状态 2），当前这条完成后"4 + 缓存 2"保持 <see cref="BufferHoldMs"/> 再接着执行（RCS 的"直行 + 直行"靠它）。
    /// </summary>
    /// <remarks>
    /// 位置分两个：实际位置（<see cref="ActualTier"/> + <see cref="Bay"/> + <see cref="Row"/>）和上报位置（反馈里的 Tier/Bay/Row）。
    /// 平时相同；车随提升机升降时（<c>carry</c>）只有实际层变，上报层不变，车开出去走第一格时上报层跟上实际层。
    /// 成员由设备宿主在同一把锁里读写（界面手改也经宿主）。
    /// </remarks>
    internal sealed class ShicangRgv : IDeviceBehavior, IFieldEditable
    {
        // 命令状态（RCS 注释：1 接收成功 2 校验成功 3 执行中 4 成功完成 5 校验失败 6 执行失败）
        public const int STATE_ACCEPTED = 1, STATE_CHECKED = 2, STATE_RUNNING = 3, STATE_DONE = 4, STATE_CHECK_FAIL = 5, STATE_EXEC_FAIL = 6;

        private const int CHARGE_MS = 2000;  // 充电时每 2 秒电量 +1

        private enum Phase { Idle, Accepting, Turning, Moving, Working, Holding }

        private readonly Action<string> _log;
        private readonly IGridMap _map;
        private HfflCommand _current;    // 正在执行（或刚完成）的命令
        private HfflCommand _buffered;   // 缓存命令：执行中收到的下一条
        private Phase _phase = Phase.Idle;
        private double _phaseMs, _heartMs, _chargeMs;
        private int _actualTier;

        /// <param name="map">货位地图；null 表示没有地图（合肥库的货位表还没导出），只校验层</param>
        public ShicangRgv(int deviceId, Action<string> log, IGridMap map = null)
        {
            DeviceId = deviceId;
            _log = log ?? (_ => { });
            _map = map;
        }

        public int DeviceId { get; }

        public DeviceKind Kind => DeviceKind.Car;

        public event Action<string, object> Raised;

        // ===== 参数 =====

        /// <summary>行驶每格耗时（随速度倍率缩放）</summary>
        public int StepMs { get; set; } = 1000;

        /// <summary>换向 / 取放货 / 充电动作耗时（随速度倍率缩放）</summary>
        public int WorkMs { get; set; } = 1500;

        /// <summary>"接收成功"最短保持（真实时间）：不小于 OPC 订阅采样 100 ms 的 2 倍</summary>
        public int AcceptHoldMs { get; set; } = 300;

        /// <summary>完成后"4 + 缓存 2"这一帧保持多久再接着执行缓存命令（真实时间）</summary>
        public int BufferHoldMs { get; set; } = 500;

        /// <summary>是否跳心跳（每秒 +1）</summary>
        public bool Heartbeat { get; set; } = true;

        // ===== 反馈字段（PLC→WCS）=====
        public int Heart, CommandId, CommandType, CommandState, BufCommandId, BufCommandState, TaskId, TaskFlag;
        public int Bay, Row, Tier, HighStatus = 1, Battery = 90, Weight;   // Tier 是上报层
        public bool Pallet;              // byte32 bit0 托盘状态
        public bool Auto = true;         // byte32 bit1 控制模式：1 自动（RCS 的 hand_status）
        public bool Normal = true;       // byte32 bit2 工作状态：1 正常，0 故障（RCS 判成 Error）
        public bool EStop;               // byte32 bit3 急停：推进暂停
        public bool Moving;              // byte32 bit4 运动状态（RCS 发命令前要求为 0）
        public bool Charging;            // byte32 bit6 充电状态
        public bool TowardX;             // byte32 bit7 X 运动方向（RCS 据此决定发"直行"还是"先换向再直行"）
        public bool CallBack;            // byte33 bit2 回调中（RCS 不发命令）
        public bool CyclicDischarge;     // byte33 bit3 循环满充
        public uint FaultCode1, FaultCode2;
        public byte[] PalletId = new byte[20];
        public float Speed, Mileage, RunTime;

        // ===== 模拟选项（行为级故障注入）=====
        public bool EmptyPick;           // 空取：取货完成但不置托盘位
        public bool ChargeNotConnected;  // 充电未打通：充电命令完成但不置充电位
        public bool StrictStart;         // 起点校验：命令起点和车当前位置（或缓存时的预计位置）不符 → 校验失败 5
        public bool FailNextCheck;       // 下一条命令校验失败（一次性）
        public bool FailNextExec;        // 下一条命令执行失败（一次性）

        // ===== 统计 =====
        public int Writes;
        public string LastWrite = "-";

        /// <summary>实际层（随提升机升降时和上报层不同）</summary>
        public int ActualTier
        {
            get => _actualTier;
            set => _actualTier = value;
        }

        public bool IsBusy => _phase is not Phase.Idle;

        public bool HasFault => !Normal || FaultCode1 != 0 || FaultCode2 != 0;

        public bool LowBattery => Battery <= 20;

        public bool FullBattery => Battery >= 100;

        /// <summary>上报位置「层-列-排」</summary>
        public string Position => CellText(Tier, Bay, Row);

        public string BufferedText => _buffered != null ? $"#{_buffered.Id} 待执行" : BufCommandId != 0 ? $"#{BufCommandId}/{BufCommandState}" : "—";

        /// <summary>状态文字（表格里给人看）</summary>
        public string StateText => _phase switch
        {
            Phase.Accepting => "接收",
            Phase.Turning => "换向中",
            Phase.Moving => EStop || !Normal ? "暂停" : "行驶中",
            Phase.Working => EStop || !Normal ? "暂停" : $"{TypeText(CommandType)}中",
            Phase.Holding => "完成→缓存",
            _ => CommandState switch
            {
                STATE_DONE => "完成",
                STATE_CHECK_FAIL => "校验失败",
                STATE_EXEC_FAIL => "执行失败",
                _ => "空闲"
            }
        };

        /// <summary>状态分类（表格着色用）：idle / run / wait / done / fault</summary>
        public string StateKind => _phase switch
        {
            Phase.Idle when CommandState is STATE_CHECK_FAIL or STATE_EXEC_FAIL => "fault",
            Phase.Idle when CommandState == STATE_DONE => "done",
            Phase.Idle => "idle",
            _ when EStop || !Normal => "wait",
            Phase.Holding => "done",
            _ => "run"
        };

        /// <summary>设当前位置（层-列-排，实际 = 上报）；格式不对返回 false</summary>
        public bool TrySetPosition(string text)
        {
            if (!TryParseCell(text, out int tier, out int bay, out int row))
            {
                return false;
            }
            SetPosition(tier, bay, row);
            return true;
        }

        public void SetPosition(int tier, int bay, int row)
        {
            Tier = _actualTier = tier;
            Bay = bay;
            Row = row;
        }

        // ===== 命令 =====

        /// <summary>收到 WCS 写进 DB552 的一帧（已按字段表解码）</summary>
        public void OnWrite(Fields fields)
        {
            Writes++;
            var cmd = HfflCommand.Parse(fields);
            // RCS 的应答/清命令区是 20 字节旧协议帧：byte0=header（2 应答、0 清、4 复位），
            // CommandID/CommandType 都为 0。它比 DB552 的 110 字节短，必须先按应答处理，不能当“帧太短”丢掉。
            if (cmd.Id == 0 && cmd.Type == 0)
            {
                LastWrite = "RCS 应答";
                AcknowledgeCommand();
                return;
            }
            if (!fields.ContainsKey("ToTier"))
            {
                LastWrite = "帧太短";
                _log($"[OPC车{DeviceId}] 命令帧不到 24 字节（应为 110），忽略");
                return;
            }
            LastWrite = cmd.Summary;
            // yzc 重复写入：和当前/缓存命令同号一律忽略（世仓车只认新序列号）
            if (cmd.Id == CommandId || cmd.Id == _buffered?.Id)
            {
                _log($"[OPC车{DeviceId}] 命令 #{cmd.Id} 与当前/缓存命令的序列号相同，视为重复写入，忽略（车只认新序列号）");
                return;
            }
            _log($"[OPC车{DeviceId}] 收到{cmd.Describe()}");

            string reject = null;
            if (FailNextCheck)
            {
                FailNextCheck = false;
                reject = "模拟「下条校验失败」";
            }
            else if (!Normal)
            {
                reject = "车处于故障状态";
            }
            else if (!Auto)
            {
                reject = "车在手动模式";
            }
            else if (cmd.Type is < 1 or > 6)
            {
                reject = $"命令类型 {cmd.Type} 不认识";
            }
            else if (cmd.Type is 1 or 2)
            {
                // yzc 改：终点不在实际层回 5（原来直接改层号），换层只能经提升机；有地图时终点还要在图上
                if (cmd.ToTier != _actualTier)
                {
                    reject = $"终点 {cmd.To} 不在实际层 {_actualTier}（换层要经提升机）";
                }
                else if (_map != null && !_map.Contains(cmd.ToTier, cmd.ToBay, cmd.ToRow))
                {
                    reject = $"终点 {cmd.To} 不在地图上";
                }
                else if (_map != null && FirstGap(cmd) is string gap)
                {
                    // yzc 按图走格：路上（先走列再走排）有不存在的货位就走不通，不跳过空位（与智世车同一口径）
                    reject = $"去 {cmd.To} 的路上 {gap} 不在地图上，走不通";
                }
            }

            if (IsBusy)
            {
                // 执行中又来一条：放进缓存，当前完成后接着执行；缓存已占用就回缓存校验失败
                if (reject == null && _buffered != null)
                {
                    reject = $"缓存里已有命令 #{_buffered.Id}";
                }
                if (reject == null && StrictStart && !SameCell(cmd.FromTier, cmd.FromBay, cmd.FromRow, _current))
                {
                    reject = $"起点 {cmd.From} 与当前命令终点 {_current.To} 不符";
                }
                BufCommandId = cmd.Id;
                if (reject != null)
                {
                    BufCommandState = STATE_CHECK_FAIL;
                    _log($"[OPC车{DeviceId}] 命令 #{cmd.Id} 缓存校验失败（缓存状态 5）：{reject}");
                    return;
                }
                _buffered = cmd;
                BufCommandState = STATE_CHECKED;
                _log($"[OPC车{DeviceId}] 正在执行 #{CommandId}，命令 #{cmd.Id} 放入缓存（缓存状态 2），完成后接着执行");
                return;
            }

            if (reject == null && StrictStart && (cmd.FromTier != Tier || cmd.FromBay != Bay || cmd.FromRow != Row))
            {
                reject = $"起点 {cmd.From} 与车当前位置 {Position} 不符";
            }
            if (reject != null)
            {
                _current = cmd;
                CommandId = cmd.Id;
                CommandType = cmd.Type;
                TaskId = cmd.TaskId;
                CommandState = STATE_CHECK_FAIL;
                _log($"[OPC车{DeviceId}] 命令 #{cmd.Id} 校验失败（状态 5）：{reject}");
                return;
            }
            if (cmd.Type is 1 or 2 && (cmd.FromTier != Tier || cmd.FromBay != Bay || cmd.FromRow != Row))
            {
                _log($"[OPC车{DeviceId}] 注意：命令起点 {cmd.From} 与车当前位置 {Position} 不同，按当前位置出发");
            }
            Start(cmd);
        }

        /// <summary>
        /// 从出发格（执行中的行驶命令按它的终点算，否则按当前位置）照 <see cref="StepOnce"/> 的走法（先列后排）到 cmd 终点，
        /// 第一格不在地图上的货位；都在返回 null
        /// </summary>
        private string FirstGap(HfflCommand cmd)
        {
            bool fromCurrent = IsBusy && _current != null && _current.Type is 1 or 2;
            int bay = fromCurrent ? _current.ToBay : Bay, row = fromCurrent ? _current.ToRow : Row;
            while (bay != cmd.ToBay || row != cmd.ToRow)
            {
                if (bay != cmd.ToBay)
                {
                    bay += Math.Sign(cmd.ToBay - bay);
                }
                else
                {
                    row += Math.Sign(cmd.ToRow - row);
                }
                if (!_map.Contains(cmd.ToTier, bay, row))
                {
                    return CellText(cmd.ToTier, bay, row);
                }
            }
            return null;
        }

        private void Start(HfflCommand cmd)
        {
            _current = cmd;
            CommandId = cmd.Id;
            CommandType = cmd.Type;
            TaskId = cmd.TaskId;
            CommandState = STATE_ACCEPTED;
            _phase = Phase.Accepting;
            _phaseMs = 0;
        }

        /// <summary>中止当前命令：原地停下，状态 6（执行失败），缓存命令作废</summary>
        public void Abort()
        {
            if (!IsBusy)
            {
                _log($"OPC车{DeviceId} 当前没有在执行的命令");
                return;
            }
            Moving = false;
            Speed = 0;
            CommandState = STATE_EXEC_FAIL;
            _phase = Phase.Idle;
            if (_buffered != null)
            {
                _log($"OPC车{DeviceId} 缓存命令 #{_buffered.Id} 一并作废");
                _buffered = null;
            }
            _log($"OPC车{DeviceId} 已中止命令 #{CommandId}，停在 {Position}（状态 6 执行失败）");
        }

        /// <summary>
        /// RCS 应答/清命令区：完成态或失败态清回空闲；执行中收到则忽略，避免把正在跑的命令清掉。
        /// 有缓存命令时保留缓存，让 Holding 阶段接着执行。
        /// </summary>
        private void AcknowledgeCommand()
        {
            if (_phase is Phase.Accepting or Phase.Turning or Phase.Moving or Phase.Working)
            {
                _log($"[OPC车{DeviceId}] 收到 RCS 应答，但命令 #{CommandId} 正在执行，忽略");
                return;
            }

            bool holding = _phase == Phase.Holding;
            CommandId = 0;
            CommandType = 0;
            CommandState = 0;
            TaskId = 0;
            TaskFlag = 0;
            _current = null;
            if (!holding)
            {
                BufCommandId = 0;
                BufCommandState = 0;
                _buffered = null;
                _phase = Phase.Idle;
                _phaseMs = 0;
            }
            _log($"[OPC车{DeviceId}] 收到 RCS 应答/清命令区，回空闲" +
                 (holding && _buffered != null ? $"，缓存命令 #{_buffered.Id} 继续" : ""));
        }

        // ===== 周期推进 =====

        public void Tick(TimeSpan elapsed)
        {
            double elapsedMs = elapsed.TotalMilliseconds;
            int stepMs = SimClock.Scale(StepMs), workMs = SimClock.Scale(WorkMs);
            if (Heartbeat)
            {
                _heartMs += elapsedMs;
                if (_heartMs >= 1000)
                {
                    _heartMs = 0;
                    Heart = (Heart + 1) & 0xFFFF;
                }
            }
            if (Charging && Battery < 100)
            {
                _chargeMs += elapsedMs;
                if (_chargeMs >= CHARGE_MS)
                {
                    _chargeMs = 0;
                    Battery++;
                }
            }
            else
            {
                _chargeMs = 0;
            }

            if (_phase == Phase.Idle)
            {
                return;
            }
            if (EStop || !Normal)
            {
                Speed = 0;   // 急停 / 故障：原地暂停，恢复后接着走
                return;
            }
            _phaseMs += elapsedMs;
            switch (_phase)
            {
                case Phase.Accepting:
                    if (_phaseMs < AcceptHoldMs)
                    {
                        return;
                    }
                    CommandState = STATE_RUNNING;
                    _phaseMs = 0;
                    if (_current.Type == 1)
                    {
                        BeginMove();
                    }
                    else if (_current.Type == 2)
                    {
                        _phase = Phase.Turning;
                        Moving = true;
                    }
                    else
                    {
                        _phase = Phase.Working;
                    }
                    break;

                case Phase.Turning:
                    if (_phaseMs < workMs)
                    {
                        return;
                    }
                    TowardX = !TowardX;
                    _log($"OPC车{DeviceId} 换向完成，当前朝向 {(TowardX ? "X" : "Y")}");
                    BeginMove();
                    break;

                case Phase.Moving:
                    Speed = 1;
                    if (_phaseMs < stepMs)
                    {
                        return;
                    }
                    _phaseMs = 0;
                    StepOnce(stepMs);
                    if (AtTarget)
                    {
                        Finish();
                    }
                    break;

                case Phase.Working:
                    if (_phaseMs < workMs)
                    {
                        return;
                    }
                    ApplyWork();
                    Finish();
                    break;

                case Phase.Holding:
                    if (_phaseMs < BufferHoldMs)
                    {
                        return;
                    }
                    var next = _buffered;
                    _buffered = null;
                    if (next == null)
                    {
                        _phase = Phase.Idle;
                        return;
                    }
                    // yzc 缓存命令号 / 缓存状态 PLC 不清（RCS 的"直行 + 直行"要在执行中看到 缓存号 = 当前号、缓存状态 2）
                    _log($"OPC车{DeviceId} 接着执行缓存命令 #{next.Id}");
                    Start(next);
                    break;
            }
        }

        private bool AtTarget => Bay == _current.ToBay && Row == _current.ToRow;

        private void BeginMove()
        {
            _phase = Phase.Moving;
            _phaseMs = 0;
            Moving = true;
            Speed = 1;
            if (_current.ToBay != Bay && _current.ToRow != Row)
            {
                Warn($"{Position} → {_current.To} 不在一条直线上，先走列再走排");
            }
            if (AtTarget)
            {
                Finish();   // 原地命令：起点就是终点
            }
        }

        /// <summary>走一格：先列（Bay）后排（Row）；层不变（换层只经提升机）</summary>
        private void StepOnce(int stepMs)
        {
            string from = CellText(_actualTier, Bay, Row);
            if (Bay != _current.ToBay)
            {
                Bay += Math.Sign(_current.ToBay - Bay);
            }
            else if (Row != _current.ToRow)
            {
                Row += Math.Sign(_current.ToRow - Row);
            }
            // 开出轿厢：上报层跟上实际层
            Tier = _actualTier;
            Mileage += 1;
            RunTime += stepMs / 1000f;
            Raised?.Invoke("leave", from);
            Raised?.Invoke("arrive", CellText(_actualTier, Bay, Row));
        }

        private void ApplyWork()
        {
            switch (_current.Type)
            {
                case 3:
                    Pallet = !EmptyPick;
                    HighStatus = 3;
                    if (EmptyPick)
                    {
                        _log($"OPC车{DeviceId} 取货完成，但「空取」开着：托盘位不置 1");
                    }
                    else
                    {
                        PalletId = (byte[])_current.PalletId.Clone();
                    }
                    Raised?.Invoke("lift", Position);
                    break;
                case 4:
                    Pallet = false;
                    HighStatus = 1;
                    PalletId = new byte[20];
                    Raised?.Invoke("lower", Position);
                    break;
                case 5:
                    Charging = !ChargeNotConnected;
                    if (ChargeNotConnected)
                    {
                        _log($"OPC车{DeviceId} 充电命令完成，但「充电未打通」开着：充电位不置 1");
                    }
                    break;
                case 6:
                    Charging = false;
                    break;
            }
        }

        private void Finish()
        {
            Moving = false;
            Speed = 0;
            _phaseMs = 0;
            if (FailNextExec)
            {
                FailNextExec = false;
                CommandState = STATE_EXEC_FAIL;
                _phase = Phase.Idle;
                _log($"OPC车{DeviceId} 命令 #{CommandId} 模拟执行失败（状态 6），停在 {Position}" + (_buffered != null ? $"，缓存命令 #{_buffered.Id} 作废" : ""));
                _buffered = null;
                return;
            }
            CommandState = STATE_DONE;
            _log($"OPC车{DeviceId} 命令 #{CommandId} {TypeText(CommandType)}完成（状态 4），位置 {Position}" +
                 $"，托盘 {(Pallet ? 1 : 0)}，充电 {(Charging ? 1 : 0)}");
            _phase = _buffered != null ? Phase.Holding : Phase.Idle;
        }

        // ===== 反馈 =====

        public void Fill(Fields f)
        {
            f["HeartBeat"] = (long)Heart;
            f["CommandID"] = (long)CommandId;
            f["instruction"] = (long)CommandType;
            f["CommandState"] = (long)CommandState;
            f["BufCommandID"] = (long)BufCommandId;
            f["BufCommandState"] = (long)BufCommandState;
            f["TaskID"] = (long)TaskId;
            f["TaskFlag"] = (long)TaskFlag;
            f["Bay"] = (long)Bay;
            f["Row"] = (long)Row;
            f["Tier"] = (long)Tier;                 // 上报层
            f["HighStatus"] = (long)HighStatus;
            f["BatteryStatus"] = (long)Battery;
            f["PalletState"] = Pallet;
            f["ControlMode"] = Auto;
            f["FaultState"] = Normal;
            f["EStop"] = EStop;
            f["MotionStatus"] = Moving;
            f["LowBattery"] = LowBattery;
            f["ChargeStatus"] = Charging;
            f["TowardX"] = TowardX;
            f["FullBattery"] = FullBattery;
            f["CallBackStatus"] = CallBack;
            f["CyclicDischarge"] = CyclicDischarge;
            f["Speed"] = (double)Speed;
            f["FaultCode1"] = (long)FaultCode1;
            f["FaultCode2"] = (long)FaultCode2;
            f["barcode"] = PalletId;      // 托盘号按原始字节写（命令里带来的 20 字节原样回显）
            f["Weight"] = (long)Weight;
            f["TotalMileage"] = (double)Mileage;
            f["TotalRunTime"] = (double)RunTime;
        }

        /// <summary>反馈字段（同 <see cref="Fill"/>，对拍测试用）</summary>
        public Fields FeedbackFields()
        {
            var f = new Fields();
            Fill(f);
            return f;
        }

        /// <summary>界面上手工改整帧反馈：按解出的字段回填（低电量/满电位按电量算，不取帧里的值）。正在跑的命令和缓存都作废</summary>
        public void LoadFeedback(Fields f)
        {
            Heart = (int)f.Int("HeartBeat");
            CommandId = (int)f.Int("CommandID");
            CommandType = (int)f.Int("instruction");
            CommandState = (int)f.Int("CommandState");
            BufCommandId = (int)f.Int("BufCommandID");
            BufCommandState = (int)f.Int("BufCommandState");
            TaskId = (int)f.Int("TaskID");
            TaskFlag = (int)f.Int("TaskFlag");
            Bay = (int)f.Int("Bay");
            Row = (int)f.Int("Row");
            Tier = _actualTier = (int)f.Int("Tier");
            HighStatus = (int)f.Int("HighStatus");
            Battery = (int)f.Int("BatteryStatus");
            Pallet = f.Bit("PalletState");
            Auto = f.Bit("ControlMode");
            Normal = f.Bit("FaultState");
            EStop = f.Bit("EStop");
            Moving = f.Bit("MotionStatus");
            Charging = f.Bit("ChargeStatus");
            TowardX = f.Bit("TowardX");
            CallBack = f.Bit("CallBackStatus");
            CyclicDischarge = f.Bit("CyclicDischarge");
            Speed = (float)f.Real("Speed");
            FaultCode1 = (uint)f.Int("FaultCode1");
            FaultCode2 = (uint)f.Int("FaultCode2");
            var barcode = new byte[20];
            Encoding.Latin1.GetBytes(f.Text("barcode")).AsSpan(0, Math.Min(20, f.Text("barcode").Length)).CopyTo(barcode);
            PalletId = barcode;
            Weight = (int)f.Int("Weight");
            Mileage = (float)f.Real("TotalMileage");
            RunTime = (float)f.Real("TotalRunTime");
            _phase = Phase.Idle;
            _buffered = null;
        }

        // ===== 交互层 =====

        // yzc 字段表页手改：状态位、电量、故障码、位置（Bay / Row / Tier 同时改实际层）
        private static readonly string[] Editable =
        {
            "Bay", "Row", "Tier", "BatteryStatus", "PalletState", "ControlMode", "FaultState", "EStop", "MotionStatus",
            "ChargeStatus", "TowardX", "CallBackStatus", "CyclicDischarge", "FaultCode1", "FaultCode2", "Weight"
        };

        public System.Collections.Generic.IReadOnlyCollection<string> EditableFields => Editable;

        public bool TrySetField(string field, long value, out string error)
        {
            error = null;
            switch (field)
            {
                case "Bay": Bay = (int)value; break;
                case "Row": Row = (int)value; break;
                case "Tier": Tier = _actualTier = (int)value; break;
                case "BatteryStatus": Battery = (int)value; break;
                case "PalletState": Pallet = value != 0; break;
                case "ControlMode": Auto = value != 0; break;
                case "FaultState": Normal = value != 0; break;
                case "EStop": EStop = value != 0; break;
                case "MotionStatus": Moving = value != 0; break;
                case "ChargeStatus": Charging = value != 0; break;
                case "TowardX": TowardX = value != 0; break;
                case "CallBackStatus": CallBack = value != 0; break;
                case "CyclicDischarge": CyclicDischarge = value != 0; break;
                case "FaultCode1": FaultCode1 = (uint)value; break;
                case "FaultCode2": FaultCode2 = (uint)value; break;
                case "Weight": Weight = (int)value; break;
                default: error = $"{field} 不能手改"; return false;
            }
            return true;
        }

        public object Get(string name) => name switch
        {
            "cell" => CellText(_actualTier, Bay, Row),
            "reported" => Position,
            "tier" => _actualTier,
            "busy" => IsBusy,
            "pallet" => Pallet,
            _ => null
        };

        public void Invoke(string operation, params object[] args)
        {
            switch (operation)
            {
                case "carry":
                    // 随提升机升降：只改实际层，上报层不变（RCS 按指令终点层改写车的当前位置）
                    _actualTier = Convert.ToInt32(args[0]);
                    break;
                case "abort":
                    Abort();
                    break;
                default:
                    throw new ArgumentException($"世仓车没有操作 {operation}");
            }
        }

        private void Warn(string message)
        {
            _log($"OPC车{DeviceId} 注意：{message}");
            Raised?.Invoke("warn", message);
        }

        // ===== 工具 =====

        internal static string CellText(int tier, int bay, int row) => $"{tier:D2}-{bay:D2}-{row:D2}";

        internal static string AsciiText(byte[] bytes) =>
            new string(bytes.TakeWhile(b => b != 0).Select(b => b is >= 32 and < 127 ? (char)b : '?').ToArray()).Trim();

        internal static string TypeText(int type) => type switch
        {
            1 => "直行",
            2 => "换向直行",
            3 => "取货",
            4 => "放货",
            5 => "充电",
            6 => "取消充电",
            0 => "—",
            _ => $"类型{type}"
        };

        private static readonly Regex CellPattern = new(@"^\s*(\d{1,3})\s*-\s*(\d{1,3})\s*-\s*(\d{1,3})\s*$");

        /// <summary>解析「层-列-排」（如 01-03-13）</summary>
        internal static bool TryParseCell(string text, out int tier, out int bay, out int row)
        {
            tier = bay = row = 0;
            var match = CellPattern.Match(text ?? "");
            if (!match.Success)
            {
                return false;
            }
            tier = int.Parse(match.Groups[1].Value);
            bay = int.Parse(match.Groups[2].Value);
            row = int.Parse(match.Groups[3].Value);
            return true;
        }

        private static bool SameCell(int tier, int bay, int row, HfflCommand cmd) =>
            cmd != null && tier == cmd.ToTier && bay == cmd.ToBay && row == cmd.ToRow;
    }
}

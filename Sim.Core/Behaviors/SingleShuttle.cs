using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.World;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace Kean.Tools.RgvSimulatorGui.Behaviors
{
    /// <summary>
    /// 单工位穿梭车（单叉轨道车 RGV，16 字节 OPC UA 协议，字段表 <c>single-shuttle-16b</c>）。
    /// <para>口径：《单工位穿梭车.xlsx》及标准四向车后端 <c>RgvAbstractDriver</c>：</para>
    /// <list type="bullet">
    ///   <item>下行 DB1（16 字节）：0 标志位（0 运行应答/清故障前置、1 新命令、2 完成应答、4 清除故障）、1 指令（2 取货、3 送货、7 运动）、
    ///         2..3 任务号（大端 u16）、4..7 目标输送机号（大端 u32）、8 大小盘（1 小 2 大）、15 联机停车（0 急停、1 取消急停）。</item>
    ///   <item>上行 DB2（16 字节）：0 标志位（1 写入数据、2 读出数据正确）、1 设备状态（0 空闲、1 执行、2 完成、其余故障）、
    ///         2..3 任务号、4..7 当前 X 测距值/坐标（大端 u32，&gt; 0；0 判离线）、
    ///         8 开关位（.0~.2 叉 1~3 载货、.3~.5 叉 1~3 中位、.6 联机停车状态：0 停车中 / 1 正常）、9 备用开关字节。</item>
    ///   <item>位置采用连续绝对测距（默认单位 mm，可按项目 <c>params.SingleShuttle.stations</c> 覆盖为自定义 mm 或列坐标），
    ///         行驶期间每拍平滑插值，满足前端 2D/3D 连续移动动画；若目标输送线在本机 <see cref="SimWorld"/> 中运行，取/放货自动联动输送线有货位。</item>
    /// </list>
    /// </summary>
    internal sealed class SingleShuttle : IDeviceBehavior, IFieldEditable, ICargoHolder
    {
        public enum RunPhase
        {
            Idle,
            Moving,
            Forking,
            WaitingAck
        }

        /// <summary>标准四向车 1F（11001）与 3F（31001）输送线站台默认沿轨 mm 坐标（对齐前端 3d.json 布局，1 格 = 1000 mm，避开 0 离线值）</summary>
        public static readonly IReadOnlyDictionary<int, uint> DefaultStations = new Dictionary<int, uint>
        {
            // 1F（11001，轨道 x=18..113，step=11）
            [12007] = 2000,
            [12008] = 2000,
            [12011] = 2000,
            [12014] = 3000,
            [12015] = 3000,
            [12005] = 4000,
            [12006] = 4000,
            [12010] = 6000,
            [12003] = 7000,
            [12004] = 7000,
            [12001] = 9000,
            [12002] = 9000,

            // 3F（31001，轨道 x=7..113，step=11）
            [32015] = 1000,
            [32007] = 2000,
            [32008] = 2000,
            [32005] = 4000,
            [32006] = 4000,
            [32013] = 4000,
            [32003] = 7000,
            [32004] = 7000,
            [32011] = 7000,
            [32001] = 9000,
            [32002] = 9000,
            [32010] = 9000
        };

        private static readonly string[] Editable =
        {
            "flag", "state", "taskNo", "position",
            "fork1Loaded", "fork2Loaded", "fork3Loaded",
            "fork1Middle", "fork2Middle", "fork3Middle",
            "onlineStopCanceled", "sensor2"
        };

        private readonly Action<string> _log;
        private readonly Dictionary<int, uint> _stations;
        private double _exactPosition;
        private uint _startPosition;
        private uint _targetPosition;
        private double _moveElapsedMs;
        private double _moveTotalMs;
        private double _realRunMs;
        private double _forkElapsedMs;
        private bool _forkTransferred;
        private Cargo _cargo;

        public SingleShuttle(int deviceId, Action<string> log = null, IDictionary<int, uint> stations = null)
        {
            DeviceId = deviceId;
            _log = log ?? (_ => { });
            _stations = new Dictionary<int, uint>(DefaultStations);
            if (stations != null)
            {
                foreach (var (station, pos) in stations)
                {
                    if (pos > 0)
                    {
                        _stations[station] = pos;
                    }
                }
            }
            Position = 7000;
            _exactPosition = Position;
            Fork1Middle = true;
            OnlineStopCanceled = true;
        }

        public int DeviceId { get; }

        public DeviceKind Kind => DeviceKind.Car;

        public event Action<string, object> Raised;

        /// <summary>所属交互世界（可选）：取/放货完成时联动目标输送线的有货位</summary>
        public SimWorld World { get; init; }

        /// <summary>站台编号 → 轨道坐标映射表（默认单位 mm，必须 &gt; 0）</summary>
        public IReadOnlyDictionary<int, uint> StationPositions => _stations;

        // ===== 仿真参数 =====

        /// <summary>行驶速度（单位/秒，默认 1500 mm/s；随全局速度倍率缩放）</summary>
        public int SpeedMmPerSec { get; set; } = 1500;

        /// <summary>取货/送货货叉伸缩动作耗时（毫秒，随全局速度倍率缩放）</summary>
        public int ForkMs { get; set; } = 1500;

        /// <summary>任务运行态最短保持时间（真实毫秒，不随倍率缩放），确保 OPC UA 订阅（100ms）能采到状态 1</summary>
        public int AcceptHoldMs { get; set; } = 250;

        /// <summary>行驶中位置变化达到该步进才刷新上报值（默认 50 mm，减小高频抖动；到达终点总是精确吸附）</summary>
        public int ReportStepMm { get; set; } = 50;

        // ===== 测试注入开关 =====

        /// <summary>空取模拟：取货完成时不置叉1载货开关</summary>
        public bool EmptyPick { get; set; }

        /// <summary>下条任务故障注入：走到目标站后报故障码（不报完成）</summary>
        public bool FaultNext { get; set; }

        // ===== DB2 反馈字段 =====

        /// <summary>DB2[0]：读/写标志位（0 空闲，1 写入数据/报完成，2 读出数据正确/受理运行）</summary>
        public byte Flag { get; private set; }

        /// <summary>DB2[1]：设备状态（0 空闲，1 任务执行，2 任务完成，其他=故障码）</summary>
        public byte State { get; private set; }

        /// <summary>DB2[2..3]：当前任务号（1..30000）</summary>
        public ushort TaskNo { get; private set; }

        /// <summary>DB2[4..7]：当前 X 测距值/坐标（&gt; 0；0 判离线）</summary>
        public uint Position { get; private set; }

        /// <summary>DB2[8].0：叉1载货开关</summary>
        public bool Fork1Loaded { get; private set; }

        /// <summary>DB2[8].1：叉2载货开关</summary>
        public bool Fork2Loaded { get; private set; }

        /// <summary>DB2[8].2：叉3载货开关</summary>
        public bool Fork3Loaded { get; private set; }

        /// <summary>DB2[8].3：叉1中位开关</summary>
        public bool Fork1Middle { get; private set; }

        /// <summary>DB2[8].4：叉2中位开关</summary>
        public bool Fork2Middle { get; private set; }

        /// <summary>DB2[8].5：叉3中位开关</summary>
        public bool Fork3Middle { get; private set; }

        /// <summary>DB2[8].6：联机停车状态（0=联机停车中，1=取消联机停车/正常）</summary>
        public bool OnlineStopCanceled { get; private set; }

        /// <summary>DB2[9]：开关状态备用字节</summary>
        public byte Sensor2 { get; private set; }

        // ===== 运行与界面状态 =====

        public RunPhase Phase { get; private set; } = RunPhase.Idle;

        /// <summary>当前执行的指令码（2 取货、3 送货、7 运动、0 无）</summary>
        public byte ActiveCommand { get; private set; }

        /// <summary>当前任务目标输送机号</summary>
        public int TargetStation { get; private set; }

        /// <summary>最近停靠的输送机号（0 = 未知/途中）</summary>
        public int CurrentStation { get; private set; }

        /// <summary>最近收到的大小盘字段（1 小 2 大，0 未指定）</summary>
        public byte PalletSize { get; private set; }

        public int Writes { get; private set; }

        public string LastWrite { get; private set; } = "-";

        public bool OnlineStop => !OnlineStopCanceled;

        public bool HasFault => State >= 3;

        public bool IsBusy => Phase is RunPhase.Moving or RunPhase.Forking || State == 1;

        public string StateText =>
            HasFault ? $"故障 {State}" :
            OnlineStop ? "联机停车" :
            State == 2 ? "待应答" :
            Phase switch
            {
                RunPhase.Moving => $"行驶 → {TargetStation}",
                RunPhase.Forking => ActiveCommand == 2
                    ? (_forkTransferred ? $"取货缩叉 @{TargetStation}" : $"取货伸叉 @{TargetStation}")
                    : (_forkTransferred ? $"送货缩叉 @{TargetStation}" : $"送货伸叉 @{TargetStation}"),
                RunPhase.WaitingAck => "待应答",
                _ => State == 1 ? "执行中" : "空闲"
            };

        public string StateKind =>
            HasFault || OnlineStop ? "fault" :
            State == 2 ? "done" :
            State == 1 ? "run" : "idle";

        public static string CommandTextOf(byte cmd) => cmd switch
        {
            2 => "2 取货",
            3 => "3 送货",
            7 => "7 运动",
            _ => "—"
        };

        /// <summary>设置站台坐标映射（pos 必须 &gt; 0）</summary>
        public void SetStationPosition(int station, uint position)
        {
            if (station > 0 && position > 0)
            {
                _stations[station] = position;
            }
        }

        /// <summary>从 project.json 的 params.SingleShuttle.stations 加载站台坐标覆盖</summary>
        public static Dictionary<int, uint> ParseStations(JsonObject parameters)
        {
            var map = new Dictionary<int, uint>();
            if (parameters?["stations"] is not JsonObject obj)
            {
                return map;
            }
            foreach (var (key, value) in obj)
            {
                if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int station)
                    && value is JsonValue v
                    && v.TryGetValue(out long pos)
                    && pos > 0)
                {
                    map[station] = (uint)Math.Min(pos, uint.MaxValue);
                }
            }
            return map;
        }

        /// <summary>直接设定当前 X 坐标（可选指定所停站台）</summary>
        public void SetPosition(uint position, int station = 0)
        {
            Position = position;
            _exactPosition = position;
            if (station > 0)
            {
                CurrentStation = station;
            }
            else
            {
                CurrentStation = FindStationAt(position);
            }
        }

        /// <summary>按站台号设定初始/当前位置</summary>
        public bool TrySetStation(int station)
        {
            if (station <= 0)
            {
                return false;
            }
            uint pos = ResolveStationPosition(station, out _);
            SetPosition(pos, station);
            return true;
        }

        /// <summary>人工置故障（默认故障码 30）</summary>
        public void SetFault(byte code = 30)
        {
            if (code < 3)
            {
                code = 30;
            }
            State = code;
            Flag = 1;
            _log($"[穿梭车{DeviceId}] 置故障（状态 {code}）");
        }

        /// <summary>清故障并回到空闲（复位）</summary>
        public void ClearFault()
        {
            byte prev = State;
            State = 0;
            Flag = 0;
            TaskNo = 0;
            ActiveCommand = 0;
            TargetStation = 0;
            Phase = RunPhase.Idle;
            Fork1Middle = true;
            _moveElapsedMs = 0;
            _forkElapsedMs = 0;
            _forkTransferred = false;
            _log($"[穿梭车{DeviceId}] 故障复位（原状态 {prev} → 空闲 0）");
        }

        /// <summary>切换联机停车状态</summary>
        public void SetOnlineStop(bool stop)
        {
            OnlineStopCanceled = !stop;
            _log($"[穿梭车{DeviceId}] 联机停车 → {(stop ? "停车中(bit6=0)" : "已取消/正常(bit6=1)")}");
        }

        /// <summary>人工设定叉1有货状态</summary>
        public void SetLoaded(bool loaded)
        {
            Fork1Loaded = loaded;
            if (!loaded)
            {
                _cargo = null;
            }
            _log($"[穿梭车{DeviceId}] 叉1载货 → {(loaded ? "有货" : "无货")}");
        }

        /// <summary>中止当前执行中的任务并回空闲（保持当前位置与有货状态）</summary>
        public void AbortTask()
        {
            ushort prevTask = TaskNo;
            State = 0;
            Flag = 0;
            TaskNo = 0;
            ActiveCommand = 0;
            TargetStation = 0;
            Phase = RunPhase.Idle;
            Fork1Middle = true;
            _moveElapsedMs = 0;
            _forkElapsedMs = 0;
            _forkTransferred = false;
            _log($"[穿梭车{DeviceId}] 已中止任务 {prevTask}，回到空闲（当前位置 {Position}）");
        }

        /// <summary>构造一帧 16 字节 DB1 下行命令（界面手工下发与测试用）</summary>
        public static byte[] BuildCommandFrame(ProtocolTable table, byte flag, byte cmd, ushort taskNo, uint target, byte palletSize = 0, byte onlineStop = 1)
        {
            var fields = new Fields
            {
                ["flag"] = (long)flag,
                ["command"] = (long)cmd,
                ["taskNo"] = (long)taskNo,
                ["target"] = (long)target,
                ["palletSize"] = (long)palletSize,
                ["onlineStop"] = (long)onlineStop
            };
            return table.Command.Encode(fields);
        }

        /// <summary>按原始 DB2 反馈帧覆盖当前反馈状态（界面「写入反馈帧」调试用）</summary>
        public void LoadFeedbackFrame(ProtocolTable table, byte[] frame)
        {
            var fields = table.Feedback.Decode(frame);
            Flag = (byte)fields.Int("flag");
            State = (byte)fields.Int("state");
            TaskNo = (ushort)fields.Int("taskNo");
            Position = (uint)Math.Max(0, fields.Int("position"));
            _exactPosition = Position;
            CurrentStation = FindStationAt(Position);
            Fork1Loaded = fields.Int("fork1Loaded") != 0;
            Fork2Loaded = fields.Int("fork2Loaded") != 0;
            Fork3Loaded = fields.Int("fork3Loaded") != 0;
            Fork1Middle = fields.Int("fork1Middle") != 0;
            Fork2Middle = fields.Int("fork2Middle") != 0;
            Fork3Middle = fields.Int("fork3Middle") != 0;
            OnlineStopCanceled = fields.Int("onlineStopCanceled") != 0;
            Sensor2 = (byte)fields.Int("sensor2");
            Phase = State == 2 ? RunPhase.WaitingAck : RunPhase.Idle;
            ActiveCommand = 0;
            TargetStation = 0;
            _forkTransferred = false;
        }

        // ===== IDeviceBehavior =====

        public void OnWrite(Fields command)
        {
            Writes++;
            byte flag = (byte)command.Int("flag");
            byte cmd = (byte)command.Int("command");
            ushort taskNo = (ushort)Math.Clamp(command.Int("taskNo"), 0, 65535);
            uint target = (uint)Math.Max(0, command.Int("target"));
            byte palletSize = (byte)command.Int("palletSize");
            bool hasStopByte = command.ContainsKey("onlineStop");
            byte stopByte = hasStopByte ? (byte)command.Int("onlineStop") : (byte)1;

            LastWrite = $"f={flag} cmd={cmd} #{taskNo} ->{target}" + (hasStopByte ? $" stop={stopByte}" : "");

            // 1. 联机停车字节（DB1[15]）：0 紧急停车、1 取消紧急停车；仅当写入帧包含第 15 字节时处理
            if (hasStopByte)
            {
                bool wantStop = stopByte == 0;
                if (wantStop != OnlineStop)
                {
                    OnlineStopCanceled = !wantStop;
                    _log($"[穿梭车{DeviceId}] 收到联机停车字节({stopByte}) → {(wantStop ? "紧急停车中(bit6=0)" : "取消联机停车(bit6=1)")}");
                }
                if (flag == 0 && cmd == 0 && taskNo == 0 && target == 0)
                {
                    return;
                }
            }

            // 2. 标志 4：手动清除设备故障（协议要求 WCS 先发 0 再发 4；此处收到 4 即复位）
            if (flag == 4)
            {
                ClearFault();
                return;
            }

            // 3. 标志 2：上位机对完成状态的应答
            if (flag == 2)
            {
                if (State == 2)
                {
                    ushort doneTask = TaskNo;
                    Flag = 0;
                    State = 0;
                    TaskNo = 0;
                    ActiveCommand = 0;
                    TargetStation = 0;
                    Phase = RunPhase.Idle;
                    _log($"[穿梭车{DeviceId}] 收到完成应答(标志2)，任务 {doneTask} 清除 → 回空闲（位置 {Position}，{(Fork1Loaded ? "有货" : "无货")}）");
                }
                else
                {
                    _log($"[穿梭车{DeviceId}] 收到完成应答(标志2)，当前非完成态(state={State})，忽略");
                }
                return;
            }

            // 4. 标志 0：运行应答 或 清故障前置 0
            if (flag == 0)
            {
                if (State == 1)
                {
                    _log($"[穿梭车{DeviceId}] 收到运行应答(标志0)，继续执行任务 {TaskNo}");
                }
                else if (HasFault)
                {
                    _log($"[穿梭车{DeviceId}] 收到清故障前置(标志0)，等待标志 4");
                }
                return;
            }

            // 5. 标志 1：上位机写入新命令
            if (flag != 1)
            {
                _log($"[穿梭车{DeviceId}] 收到未识别标志位 {flag}（{LastWrite}），忽略");
                return;
            }

            string reject =
                OnlineStop ? "处于联机停车状态(bit6=0)" :
                HasFault ? $"处于故障状态({State})，需先复位(标志4)" :
                State == 1 ? $"正在执行任务 {TaskNo}" :
                State == 2 ? $"任务 {TaskNo} 已完成，等待上位机应答(标志2)" :
                cmd is not (2 or 3 or 7) ? $"不支持的指令码 {cmd}（应为 2 取货 / 3 送货 / 7 运动）" :
                target == 0 ? "目标输送机号为 0" :
                null;

            if (reject != null)
            {
                _log($"[穿梭车{DeviceId}] 拒收命令（{LastWrite}）：{reject}");
                return;
            }

            uint targetPos = ResolveStationPosition((int)target, out bool mapped);
            Flag = 2;                   // DB2[0]=2 读出数据正确
            State = 1;                  // DB2[1]=1 任务执行
            TaskNo = taskNo;
            ActiveCommand = cmd;
            TargetStation = (int)target;
            PalletSize = palletSize;
            _startPosition = Position > 0 ? Position : targetPos;
            _exactPosition = _startPosition;
            _targetPosition = targetPos;
            _moveElapsedMs = 0;
            _realRunMs = 0;
            _forkElapsedMs = 0;
            _forkTransferred = false;
            double distance = Math.Abs((double)_targetPosition - _startPosition);
            double speed = Math.Max(1.0, SpeedMmPerSec);
            _moveTotalMs = distance <= 0 ? 0 : SimClock.Scale(distance * 1000.0 / speed);
            Phase = RunPhase.Moving;

            _log($"[穿梭车{DeviceId}] 受理命令：{CommandTextOf(cmd)} 任务 {taskNo} → 站台 {target}（{_startPosition} → {_targetPosition} mm"
                 + (mapped ? "" : "，未配置站台表按兜底坐标") + "）");
            Raised?.Invoke("start", (int)target);
        }

        public void Tick(TimeSpan elapsed)
        {
            if (Phase is RunPhase.Idle or RunPhase.WaitingAck || HasFault || OnlineStop)
            {
                return;
            }
            double dt = elapsed.TotalMilliseconds;
            if (dt <= 0)
            {
                return;
            }
            _realRunMs += dt;

            if (Phase == RunPhase.Moving)
            {
                _moveElapsedMs += dt;
                if (_moveTotalMs > 0 && _moveElapsedMs < _moveTotalMs)
                {
                    double ratio = Math.Clamp(_moveElapsedMs / _moveTotalMs, 0.0, 1.0);
                    _exactPosition = _startPosition + (_targetPosition - (double)_startPosition) * ratio;
                    uint candidate = (uint)Math.Max(1L, (long)Math.Round(_exactPosition));
                    int step = Math.Max(1, ReportStepMm);
                    if (Math.Abs((long)candidate - (long)Position) >= step)
                    {
                        Position = candidate;
                        CurrentStation = 0;
                    }
                    return;
                }

                // 到位
                Position = _targetPosition;
                _exactPosition = _targetPosition;
                CurrentStation = TargetStation;

                if (FaultNext)
                {
                    FaultNext = false;
                    SetFault(30);
                    Phase = RunPhase.Idle;
                    return;
                }

                if (ActiveCommand == 7)
                {
                    // 运动指令无叉动作：保持至少 AcceptHoldMs 真实毫秒再报完成，避免 OPC UA 订阅漏采状态 1
                    if (_realRunMs < AcceptHoldMs)
                    {
                        return;
                    }
                    CompleteTask();
                    return;
                }

                // 取货(2) / 送货(3)：进入货叉动作阶段
                Fork1Middle = false;
                _forkElapsedMs = 0;
                _forkTransferred = false;
                Phase = RunPhase.Forking;
                return;
            }

            if (Phase == RunPhase.Forking)
            {
                _forkElapsedMs += dt;
                double forkNeed = SimClock.Scale((double)Math.Max(0, ForkMs));
                if (!_forkTransferred && _forkElapsedMs >= forkNeed * 0.5)
                {
                    if (!ExecuteForkTransfer())
                    {
                        Fork1Middle = true;
                        Phase = RunPhase.Idle;
                        return;
                    }
                    _forkTransferred = true;
                    // 交接完成时货叉仍在伸出最远端，后半段带货缩回（取货）或空叉缩回（送货）
                }
                if (_forkElapsedMs < forkNeed || _realRunMs < AcceptHoldMs)
                {
                    return;
                }
                Fork1Middle = true;
                CompleteTask();
            }
        }

        public void Fill(Fields feedback)
        {
            feedback["flag"] = (long)Flag;
            feedback["state"] = (long)State;
            feedback["taskNo"] = (long)TaskNo;
            feedback["position"] = (long)Position;
            feedback["fork1Loaded"] = Fork1Loaded;
            feedback["fork2Loaded"] = Fork2Loaded;
            feedback["fork3Loaded"] = Fork3Loaded;
            feedback["fork1Middle"] = Fork1Middle;
            feedback["fork2Middle"] = Fork2Middle;
            feedback["fork3Middle"] = Fork3Middle;
            feedback["onlineStopCanceled"] = OnlineStopCanceled;
            feedback["sensor2"] = (long)Sensor2;
        }

        public Fields FeedbackFields()
        {
            var fields = new Fields();
            Fill(fields);
            return fields;
        }

        public object Get(string name) => name switch
        {
            "flag" => (long)Flag,
            "state" => (long)State,
            "taskNo" => (long)TaskNo,
            "position" => (long)Position,
            "loaded" or "hasCargo" or "fork1Loaded" => Fork1Loaded,
            "fork1Middle" => Fork1Middle,
            "onlineStop" => OnlineStop,
            "onlineStopCanceled" => OnlineStopCanceled,
            "busy" => IsBusy,
            "fault" => HasFault,
            "cargo" => PeekCargo(),
            _ => null
        };

        public void Invoke(string operation, params object[] args)
        {
            if (operation == "set" && args.Length == 2 && args[0] is string name)
            {
                switch (name)
                {
                    case "loaded":
                    case "hasCargo":
                    case "fork1Loaded":
                        SetLoaded(Expr.Truthy(args[1]));
                        break;
                    case "onlineStop":
                        SetOnlineStop(Expr.Truthy(args[1]));
                        break;
                }
            }
        }

        // ===== IFieldEditable =====

        public IReadOnlyCollection<string> EditableFields => Editable;

        public bool TrySetField(string field, long value, out string error)
        {
            error = null;
            switch (field)
            {
                case "flag":
                    Flag = (byte)Math.Clamp(value, 0, 255);
                    break;
                case "state":
                    State = (byte)Math.Clamp(value, 0, 255);
                    if (State == 0)
                    {
                        Phase = RunPhase.Idle;
                    }
                    else if (State == 2)
                    {
                        Phase = RunPhase.WaitingAck;
                    }
                    break;
                case "taskNo":
                    TaskNo = (ushort)Math.Clamp(value, 0, 65535);
                    break;
                case "position":
                    if (value < 0 || value > uint.MaxValue)
                    {
                        error = "position 不能为负";
                        return false;
                    }
                    SetPosition((uint)value);
                    break;
                case "fork1Loaded":
                    Fork1Loaded = value != 0;
                    break;
                case "fork2Loaded":
                    Fork2Loaded = value != 0;
                    break;
                case "fork3Loaded":
                    Fork3Loaded = value != 0;
                    break;
                case "fork1Middle":
                    Fork1Middle = value != 0;
                    break;
                case "fork2Middle":
                    Fork2Middle = value != 0;
                    break;
                case "fork3Middle":
                    Fork3Middle = value != 0;
                    break;
                case "onlineStopCanceled":
                    OnlineStopCanceled = value != 0;
                    break;
                case "sensor2":
                    Sensor2 = (byte)Math.Clamp(value, 0, 255);
                    break;
                default:
                    error = $"{field} 不能手改";
                    return false;
            }
            return true;
        }

        // ===== ICargoHolder =====

        public int TransferMs => 0;

        public Cargo PeekCargo() => Fork1Loaded ? _cargo ?? new Cargo { Placeholder = true } : null;

        public bool CanGive(DeviceKind to) => Fork1Loaded && !HasFault && !OnlineStop;

        public bool CanTake(DeviceKind from) => !Fork1Loaded && !HasFault && !OnlineStop;

        public void BeginTransfer(bool asSource, Cargo cargo) { }

        public void PauseTransfer(bool asSource, bool paused, Cargo cargo) { }

        public void CancelTransfer(bool asSource) { }

        public Cargo GiveCargo(DeviceKind to)
        {
            var cargo = PeekCargo();
            Fork1Loaded = false;
            _cargo = null;
            return cargo;
        }

        public void TakeCargo(Cargo cargo, DeviceKind from, bool afterTransfer)
        {
            Fork1Loaded = true;
            _cargo = cargo ?? new Cargo { Placeholder = true };
        }

        // ===== 内部辅助 =====

        /// <summary>货叉到位：和站台输送线交接。交接不了报故障，返回 false</summary>
        private bool ExecuteForkTransfer()
        {
            if (ActiveCommand == 2 && EmptyPick)
            {
                // 空取：叉子没带上货，站台上的货不动
                Fork1Loaded = false;
                _cargo = null;
                _log($"[穿梭车{DeviceId}] 空取模拟：未置叉1载货位");
                Raised?.Invoke("lift", TargetStation);
            }
            else if (ActiveCommand == 2)
            {
                // 取货：站台上取不了按叉取故障报，不凭空变出货；站台不在本机模拟，当作取到一托不知道是什么的货
                var result = StationHandoff.Pick(World, TargetStation, out var picked);
                if (result == StationHandoff.Result.Refused)
                {
                    _log($"[穿梭车{DeviceId}] 取货站台 {TargetStation} 无货或不允许取货");
                    SetFault(StationHandoff.FaultCode);
                    return false;
                }
                Fork1Loaded = true;
                _cargo = picked ?? new Cargo { Placeholder = true };
                Raised?.Invoke("lift", TargetStation);
            }
            else if (ActiveCommand == 3)
            {
                // 送货：车上没货、口上放不下都按故障报，货留在原处
                if (!Fork1Loaded)
                {
                    _log($"[穿梭车{DeviceId}] 送货到站台 {TargetStation}，但车上没货");
                    SetFault(StationHandoff.FaultCode);
                    return false;
                }
                if (StationHandoff.Drop(World, TargetStation, PeekCargo()) == StationHandoff.Result.Refused)
                {
                    _log($"[穿梭车{DeviceId}] 送货站台 {TargetStation} 有货或不允许放货，货留在车上");
                    SetFault(StationHandoff.FaultCode);
                    return false;
                }
                Fork1Loaded = false;
                _cargo = null;
                Raised?.Invoke("lower", TargetStation);
            }
            return true;
        }

        private void CompleteTask()
        {
            Flag = 1;           // DB2[0]=1 写入数据（上报完成）
            State = 2;          // DB2[1]=2 任务完成
            Phase = RunPhase.WaitingAck;
            _log($"[穿梭车{DeviceId}] 任务 {TaskNo}（{CommandTextOf(ActiveCommand)} @{TargetStation}）完成，位置 {Position} mm，"
                 + $"叉1{(Fork1Loaded ? "有货" : "无货")}，等待上位机应答(标志2)");
            Raised?.Invoke("done", TargetStation);
        }

        private uint ResolveStationPosition(int station, out bool mapped)
        {
            if (_stations.TryGetValue(station, out uint pos) && pos > 0)
            {
                mapped = true;
                return pos;
            }
            mapped = false;
            return (uint)Math.Max(1000, (station % 100) * 500 + 1000);
        }

        private int FindStationAt(uint position)
        {
            foreach (var (station, pos) in _stations)
            {
                if (pos == position)
                {
                    return station;
                }
            }
            return 0;
        }
    }
}

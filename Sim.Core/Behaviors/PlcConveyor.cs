using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using System;

namespace Kean.Tools.RgvSimulatorGui.Behaviors
{
    /// <summary>
    /// PLC 输送线一节（字段表 plc-conveyor-10b，10 字节报文，OPC UA），由原 ConveyorDevice + ConveyorFlow 里"一节自己的逻辑"迁来：
    /// <para>1. 只在空闲时接 WCS 指令（运行中、完成未应答、故障、被预约、在交接、停着等时拒收）；收到指令开始运行，货按 <see cref="RunMs"/> 每格匀速往前走。</para>
    /// <para>2. 货走到末格：是终点就报完成（保持到 WCS 应答后清 DB 区）；没货就停着等货；没有下一节、也不在提升机口、目标又不在本机，货离开模拟范围。
    /// 其余情况停在末格（上报空闲 + 有货 + 保留指令号）并发 <c>atEnd</c>，交给交互规则（交下一节、经提升机换层）。</para>
    /// <para>3. "运行（1）"只表示真的在转，停着等一律报空闲。</para>
    /// <para>4. 货的位置是连续的（<see cref="Position"/>，单位格）：交接时上下两节一起转，货从上一节末格中心匀速走到下一节首格中心，
    /// 下一节占着就停在自己的末格等。</para>
    /// </summary>
    /// <remarks>交给下一节、和提升机交接的流程原来写在 ConveyorFlow / HoistTransferLink 里，现在是 rules/standard.json 的规则。</remarks>
    internal sealed class PlcConveyor : IDeviceBehavior, ICargoHolder, IFieldEditable
    {
        private double _stayMs;                  // 路径终点：货停着多久了
        private bool _hasCargo;
        private bool _waitingForCargo;
        private byte _direction = 1;             // 本次指令的运行方向：停着等时 Action 报 0，恢复运行、交出去时用它
        private double _transferEnd;             // 交接中货走到哪里为止

        public PlcConveyor()
        {
        }

        public DeviceKind Kind => DeviceKind.Conveyor;

        public event Action<string, object> Raised;

        public Action<string> Log { get; set; } = _ => { };

        /// <summary>设备号是否在本机模拟（判断目标在不在本机）</summary>
        public Func<int, bool> Exists { get; set; } = _ => false;

        /// <summary>这节是不是提升机的对接口（docks 里有）</summary>
        public bool IsDock { get; set; }

        /// <summary>线路表（conveyorRoutes）里从本节能不能走向这个目标</summary>
        public Func<int, bool> HasRoute { get; set; } = _ => false;

        // ===== 设备表 =====

        public int DeviceId;
        public string Project;                   // 归属项目（追踪文件名用）；null = 手工建的
        public Protocol.ProtocolTable Table;     // 字段表（project.json 的 protocol）；null = 用 plc-conveyor-10b
        public string Server = "S7 connection_20";
        public string ReadTag = "DB2.0,b,10";
        public string WriteTag = "DB1.0,b,10";
        public int Next;                         // 下一节设备号；0 = 没有

        /// <summary>货走一格的耗时（毫秒，随速度倍率缩放）</summary>
        public int RunMs = 1500;

        /// <summary>路径终点：WCS 应答后货再停多久自动清掉（毫秒，随速度倍率缩放），当作现场取走；0 = 不清（project.json 的 params.PlcConveyor.takeAwayMs 按设备号配）</summary>
        public int TakeAwayMs;
        /// <summary>这一节有几格（地图上占的货位数，至少 1）</summary>
        public int Cells = 1;

        // ===== 反馈字段 =====

        public byte State;                       // 0 空闲 1 运行 2 完成 ≥30 故障
        public ushort Instruction;
        public byte Action;                      // 1 正转 2 反转 0 停

        /// <summary>有货位。直接置有货（车放货、人工）货落在末格；清掉则位置归零，停在末格的等待也结束</summary>
        public bool HasCargo
        {
            get => _hasCargo;
            set
            {
                if (_hasCargo != value)
                {
                    _hasCargo = value;
                    _stayMs = 0;
                    Position = value ? LastCell : 0;
                    if (!value)
                    {
                        WaitingDownstream = false;
                        Note = null;
                    }
                }
            }
        }

        public int Destination;                  // 最近一次指令的目标设备号；0 = 未指定

        // ===== 内部状态 / 界面 =====

        /// <summary>货中心在本节上的位置（格）：0 = 进口边界，<see cref="Cells"/> = 出口边界；交接中会越过边界</summary>
        public double Position { get; private set; }

        /// <summary>货在本节上走了多少（0–100，界面进度条用）</summary>
        public double Progress => Math.Clamp(Position / Cells, 0, 1) * 100;

        /// <summary>末格中心：货在这里停下（到目标、等下游、车取放货）</summary>
        private double LastCell => Cells - 0.5;

        public bool WaitingDownstream;           // 停在末格等（等下一节、等提升机、等货）
        public bool Reserved;                    // 被交接预约为接货端：不接别的货、不接 WCS 指令、不允许放货
        public bool InTransfer;                  // 正在交接（向提升机送货 / 从提升机接货）
        public string Note;                      // 状态说明（界面），null = 无
        public int Writes;
        public string LastWrite = "-";
        public byte[] LastWrittenBytes;

        public bool WaitingForCargo => _waitingForCargo;
        public int RunLeftMs => State == 1 ? (int)Math.Max(0, ((InTransfer ? _transferEnd : LastCell) - Position) * Math.Max(1, World.SimClock.Scale(RunMs))) : 0;

        /// <summary>节点名模板（{server}、{tag}）；项目设备按 appsettings 的 OpcUaNode / project.json 的 nodeTemplate 给</summary>
        public string NodeTemplate = Transport.OpcNodeName.Legacy;

        public string ReadNodeId => Transport.OpcNodeName.Of(NodeTemplate, Server, ReadTag);

        /// <summary>写节点名；没有写标签（这节没有下行）为 null，不建写节点</summary>
        public string WriteNodeId => Transport.OpcNodeName.Of(NodeTemplate, Server, WriteTag);

        /// <summary>反馈帧长度跟读标签走（10 / 扫描器 30 / 安全门 11），解析不出来按 10</summary>
        public int FrameLength => Transport.OpcNodeName.BytesOf(ReadTag);

        /// <summary>开关位（data[4]）：bit0 有货；bit1 允许取货；bit3 允许放货。非 10 字节报文只给 bit0</summary>
        public byte Sensor
        {
            get
            {
                int bits = HasCargo ? 1 : 0;
                if (FrameLength == 10)
                {
                    if (AllowPick)
                    {
                        bits |= 1 << 1;
                    }
                    if (AllowDrop)
                    {
                        bits |= 1 << 3;
                    }
                }
                return (byte)bits;
            }
        }

        public bool AllowPick => HasCargo && State != 1 && State < 30 && !Reserved && !InTransfer && !WaitingDownstream;

        public bool AllowDrop => !HasCargo && State == 0 && !Reserved && !InTransfer;

        /// <summary>反馈字段（字段名同 plc-conveyor-10b）</summary>
        public Fields FeedbackFields()
        {
            byte sensor = Sensor;
            return new()
            {
                ["flag"] = FrameLength == 10 ? 1L : 0L,   // 输送线的头常 1；扫码器（30）、安全门（11）的头另有含义，不写
                ["state"] = (long)State,
                ["instruction"] = (long)Instruction,
                ["hasCargo"] = (sensor & 1) != 0,
                ["allowPick"] = (sensor & 2) != 0,
                ["allowDrop"] = (sensor & 8) != 0,
                ["action"] = (long)Action
            };
        }

        /// <summary>按字段表编反馈帧（长度取字段表和读标签里大的那个）；没指定字段表用 plc-conveyor-10b</summary>
        public byte[] BuildFrame()
        {
            var table = Table ?? Protocol.ProtocolCatalog.Current?.PlcConveyor
                        ?? throw new InvalidOperationException("没有加载字段表，编不了输送线反馈帧");
            var frame = new byte[Math.Max(table.Feedback.FrameBytes, FrameLength)];
            table.Feedback.EncodeInto(frame, FeedbackFields());
            return frame;
        }

        // ===== IDeviceBehavior =====

        public void OnWrite(Fields command)
        {
            var header = (int)command.Int("header");
            if (header == 2)
            {
                Ack();
                return;
            }
            var type = (int)command.Int("type");
            var number = (int)command.Int("number");
            var destination = (int)command.Int("destination");
            // 只有 1=下达 且带有效指令号/类型/目标的帧才是指令。
            // 2=应答 已在上面处理；0=清空、4=复位、以及没有指令号的空帧都是清除动作，
            // 不能当 Start(编号0) 执行，否则 12034→12006 这类层间线会在无指令时自动交接，
            // 让 WMS 的 ConveyorSend 发送检测看到“源已空、目标已满”。
            if (header != 1 || number <= 0 || type <= 0 || destination <= 0)
            {
                Log($"输送线{DeviceId} 收到的不是有效指令，忽略：标志位 {header}、类型 {type}、指令号 {number}、目标 {destination}");
                return;
            }
            string rejected = Start(type, number, destination);
            Log($"输送线{DeviceId} 收到 WCS 指令：{TypeText(type)}、指令号 {number}、目标 {destination}，"
                + (rejected != null ? $"不接收：{rejected}" : HasCargo ? "有货 → 运行" : "没货 → 等货送来"));
        }

        private static string TypeText(int type) => type switch
        {
            1 => "正转 1201",
            2 => "反转 1202",
            6 => "送出 1206",
            _ => $"类型 {type}"
        };

        public void Tick(TimeSpan elapsed)
        {
            TakeAway(elapsed);
            if (State == 0 && _waitingForCargo && HasCargo)
            {
                Run();                           // 收到指令时没货，货送来了接着走
            }
            if (State != 1)
            {
                return;
            }
            if (InTransfer)
            {
                Move(elapsed, _transferEnd);     // 什么时候交接完由规则引擎定
                return;
            }
            if (!HasCargo || Move(elapsed, LastCell))
            {
                AtEnd();
            }
        }

        /// <summary>货匀速往前走，最多走到 end；返回到了没有</summary>
        private bool Move(TimeSpan elapsed, double end)
        {
            Position = Math.Min(end, Position + elapsed.TotalMilliseconds / Math.Max(1, World.SimClock.Scale(RunMs)));
            return Position >= end;
        }

        /// <summary>按本次指令的方向转起来</summary>
        private void Run()
        {
            State = 1;
            Action = _direction;
            WaitingDownstream = false;
            _waitingForCargo = false;
            Note = null;
        }

        /// <summary>路径终点上的货停够时间就清掉。没应答（完成状态）、在运行、等下一节时不计时</summary>
        private void TakeAway(TimeSpan elapsed)
        {
            if (TakeAwayMs <= 0 || !HasCargo || State != 0 || WaitingDownstream)
            {
                _stayMs = 0;
                return;
            }
            _stayMs += elapsed.TotalMilliseconds;
            if (_stayMs >= World.SimClock.Scale(TakeAwayMs))
            {
                HasCargo = false;
                _stayMs = 0;
                Log($"输送线{DeviceId} 是路径终点，货已停 {TakeAwayMs / 1000.0:0.#} 秒，自动清掉");
            }
        }

        public void Fill(Fields feedback)
        {
            foreach (var pair in FeedbackFields())
            {
                feedback[pair.Key] = pair.Value;
            }
        }

        /// <summary>WCS 下指令：只在空闲时接。返回 null 表示已开始运行，否则返回拒收原因</summary>
        public string Start(int type, int instruction, int destination)
        {
            string reason =
                State == 1 ? $"正在执行指令 {Instruction}" :
                State == 2 ? $"指令 {Instruction} 已完成、还没收到 WCS 应答" :
                State >= 30 ? $"故障 {State}" :
                Reserved ? "已被交接预约为接货端" :
                InTransfer ? $"正在交接（指令 {Instruction}）" :
                WaitingDownstream ? $"指令 {Instruction} 停着等待中（{Note}）" :
                null;
            if (reason != null)
            {
                return reason;
            }
            Instruction = (ushort)Math.Clamp(instruction, 0, 65535);
            Destination = destination;
            _direction = (byte)(type == 2 ? 2 : 1);  // 2 = 反转，其余按正转走
            Run();
            return null;
        }

        /// <summary>
        /// 测试用：把一节输送线彻底清回空闲（含内部“收到指令等货”标志）。
        /// 仅在一次 WMS 任务已经结束后由测试控制口调用，避免下一单复用同一节时被上一单的残留在位状态提前交接。
        /// </summary>
        public void ResetLineToIdle()
        {
            HasCargo = false;
            State = 0;
            Instruction = 0;
            Destination = 0;
            Action = 0;
            _direction = 1;
            _waitingForCargo = false;
            WaitingDownstream = false;
            InTransfer = false;
            Reserved = false;
            Note = null;
        }

        /// <summary>WCS 应答（标志位 2）：完成状态下清 DB 区回空闲（有货位保持）；返回是否处理了</summary>
        public bool Ack()
        {
            if (State != 2)
            {
                return false;
            }
            State = 0;
            Instruction = 0;
            Action = 0;
            Destination = 0;
            WaitingDownstream = false;
            Note = null;
            return true;
        }

        /// <summary>置故障（状态 30）</summary>
        public void Fault()
        {
            State = 30;
            WaitingDownstream = false;
        }

        /// <summary>清故障回空闲</summary>
        public void ClearFault()
        {
            State = 0;
            Action = 0;
            WaitingDownstream = false;
        }

        /// <summary>清反馈区（DB2）</summary>
        public void ClearFeedback()
        {
            State = 0;
            Instruction = 0;
            Action = 0;
            HasCargo = false;
            Destination = 0;
            WaitingDownstream = false;
            _waitingForCargo = false;
            Note = null;
        }

        /// <summary>界面直接改读区：按帧设状态</summary>
        public void SetFrame(byte[] frame)
        {
            State = frame[1];
            Instruction = (ushort)((frame[2] << 8) | frame[3]);
            HasCargo = (frame[4] & 1) == 1;
            Action = frame[6];
            Destination = 0;
            WaitingDownstream = false;
        }

        /// <summary>
        /// 本节货到末格（老代码 ConveyorFlow.TryHandOver 里"一节自己"的部分）：
        /// 终点报完成；没货停着等货；没有下一节且不在提升机口时目标在本机就停（配置问题）、不在本机货离开模拟范围；
        /// 其余停在末格发 atEnd 交给规则
        /// </summary>
        private void AtEnd()
        {
            if (!HasCargo)
            {
                _waitingForCargo = true;
                Wait("无货，等来货", $"输送线{DeviceId} 收到指令 {Instruction} 但本节没货，不运行，等货送来");
                return;
            }
            _waitingForCargo = false;
            if (Instruction == 0)
            {
                // 没有有效指令号时绝不能自动交接。否则上一单/空命令留下的“等货再走”状态
                // 会让 12034 在车刚放货时就把货交给 12006，WMS 随后的 ConveyorSend 发送检测
                // 就会看到“源已空、目标已满”。把货留在本节目录端头空闲，等 WCS 正式指令。
                State = 0;
                Action = 0;
                _direction = 1;
                WaitingDownstream = false;
                Note = "无指令，等WCS";
                Log($"输送线{DeviceId} 货到端头但没有有效指令号，停住等WCS下指令（目标 {Destination}）");
                return;
            }
            if (Destination == DeviceId)
            {
                Finish("到达目标，货停在本节");
                return;
            }
            // yzc 线路表里走得到目标就交给规则（按线路交下一节 / 过提升机），没配线路才看设备表的"下一节"
            bool hasNext = (Destination > 0 && HasRoute(Destination)) || (Next > 0 && Exists(Next));
            if (!hasNext && !IsDock)
            {
                if (Destination > 0 && Exists(Destination))
                {
                    Wait("下一节配置到不了目标", $"输送线{DeviceId} 线路表（conveyorRoutes）里走不到目标 {Destination}，也没有配下一节（或下一节 {Next} 不在表里），请补线路");
                    return;
                }
                HasCargo = false;
                Finish(Destination > 0 ? $"目标 {Destination} 不在本机设备表里，货离开模拟范围" : "没有目标、没有下一节，货离开模拟范围");
                return;
            }
            // yzc 交给交互规则：先停在末格（上报空闲 + 有货 + 保留指令号），规则在同一拍里能交出去就看不到这一帧
            Wait("到末格，等交接", null);
            Raised?.Invoke("atEnd", DeviceId);
        }

        /// <summary>停着等：上报空闲（0）、方向 0，有货位和指令号保留</summary>
        private void Wait(string note, string message)
        {
            WaitingDownstream = true;
            if (State == 1)
            {
                State = 0;
            }
            Action = 0;
            if (Note != note && message != null)
            {
                Log(message);
            }
            Note = note;
        }

        private void Finish(string why)
        {
            State = 2;
            Action = 0;
            WaitingDownstream = false;
            Note = null;
            Log($"输送线{DeviceId} 报完成：指令号 {Instruction}（{why}），等 WCS 应答后清除");
        }

        /// <summary>货交出去、本节不是终点：回空闲并清指令号（指令只由终点报完成）</summary>
        private void Release(string why)
        {
            var instruction = Instruction;
            HasCargo = false;
            State = 0;
            Instruction = 0;
            Destination = 0;
            Action = 0;
            WaitingDownstream = false;
            _waitingForCargo = false;
            Note = null;
            InTransfer = false;
            Log($"输送线{DeviceId} 回空闲（{why}；不是终点不报完成，指令号 {instruction} 由终点报完成）");
        }

        /// <summary>收到货（从上一节或从提升机）：带上指令号与目标，接着往末格走。经过交接阶段的货已经在首格，否则刚到进口边界</summary>
        private void Receive(Cargo cargo, bool afterTransfer)
        {
            InTransfer = false;
            HasCargo = true;
            Position = afterTransfer ? 0.5 : 0;
            Instruction = cargo.Instruction;
            Destination = cargo.Destination;
            _direction = cargo.Action == 0 ? (byte)1 : cargo.Action;
            Run();
        }

        // ===== 交互层 =====

        // yzc 字段表页手改：有货位；状态只认 30（置故障）和 0（清故障回空闲），其余状态由流转逻辑管
        private static readonly string[] Editable = { "hasCargo", "state" };

        public System.Collections.Generic.IReadOnlyCollection<string> EditableFields => Editable;

        public bool TrySetField(string field, long value, out string error)
        {
            error = null;
            switch (field)
            {
                case "hasCargo": HasCargo = value != 0; break;
                case "state" when value >= 30: Fault(); break;
                case "state" when value == 0: ClearFault(); break;
                case "state": error = "状态只能手改成 0（清故障）或 ≥30（故障）"; return false;
                default: error = $"{field} 不能手改"; return false;
            }
            return true;
        }

        public object Get(string name) => name switch
        {
            "hasCargo" => HasCargo,
            "busy" => State == 1,
            "state" => (int)State,
            "allowPick" => AllowPick,
            "allowDrop" => AllowDrop,
            "cargo" => PeekCargo(),
            "reserved" => Reserved,
            "fault" => State >= 30,
            "next" => Next,
            "layer" => null,                     // 层由交互层按 docks / 地图查
            _ => null
        };

        public void Invoke(string operation, params object[] args)
        {
            switch (operation)
            {
                case "set":
                    switch ((string)args[0])
                    {
                        case "reserved": Reserved = Expr.Truthy(args[1]); break;
                        case "hasCargo": HasCargo = Expr.Truthy(args[1]); break;
                        default: throw new ArgumentException($"输送线不能 set {args[0]}");
                    }
                    break;
                case "run":
                    Run();
                    break;
                case "stop":
                    if (State == 1)
                    {
                        State = 0;
                    }
                    Action = 0;
                    break;
                default:
                    throw new ArgumentException($"输送线没有操作 {operation}");
            }
        }

        // ===== 交接 =====

        /// <summary>交接要走一格：从上一台的末格中心到下一台的首格中心</summary>
        public int TransferMs => World.SimClock.Scale(RunMs);

        public Cargo PeekCargo() => HasCargo
            ? new Cargo { Destination = Destination, Instruction = Instruction, Action = _direction }
            : null;

        // yzc 车来取货按"允许取货"判；规则驱动的交接（交下一节、交给提升机）源是停在末格的，只要有货、没在转、没故障
        public bool CanGive(DeviceKind to) => to == DeviceKind.Car ? AllowPick : HasCargo && State != 1 && State < 30;

        public bool CanTake(DeviceKind from) => from == DeviceKind.Car ? AllowDrop : !HasCargo && State == 0 && !InTransfer;

        public void BeginTransfer(bool asSource, Cargo cargo)
        {
            State = 1;
            InTransfer = true;
            WaitingDownstream = false;
            if (asSource)
            {
                Action = _direction;             // 收到允许，按原方向重新启动
                _transferEnd = LastCell + 1;     // 下一台的首格中心
                Note = "向下游送货";
            }
            else
            {
                Instruction = cargo?.Instruction ?? 0;   // 接货端启动接货：上报运行 + 指令号（货在往这一节进）
                Destination = cargo?.Destination ?? 0;
                Action = cargo?.Action ?? 1;
                Position = -0.5;                 // 上一台的末格中心
                _transferEnd = 0.5;
                Note = "接货中";
            }
        }

        public void PauseTransfer(bool asSource, bool paused, Cargo cargo)
        {
            if (paused)
            {
                Action = 0;
                if (State == 1)
                {
                    State = 0;                   // 停住：上报空闲（故障的保持故障）
                }
                return;
            }
            State = 1;
            Action = cargo?.Action ?? 1;
            if (!asSource)
            {
                Instruction = cargo?.Instruction ?? Instruction;
                Destination = cargo?.Destination ?? Destination;
            }
        }

        public void CancelTransfer(bool asSource)
        {
            InTransfer = false;
            Action = 0;
            if (State == 1)
            {
                State = 0;
            }
            if (HasCargo && asSource)
            {
                Position = LastCell;             // 货还在源上：退回末格接着等
                WaitingDownstream = true;
            }
            else if (!HasCargo)
            {
                Position = 0;
                Instruction = 0;
                Destination = 0;
                Note = null;
            }
        }

        public Cargo GiveCargo(DeviceKind to)
        {
            var cargo = PeekCargo();
            if (State == 2)
            {
                HasCargo = false;                // 完成还没应答就被取走：完成状态和指令号留给 WCS 应答
                Log($"输送线{DeviceId} 货被取走，指令 {Instruction} 的完成状态保持到 WCS 应答");
                Raised?.Invoke("cargoOut", DeviceId);
                return cargo;
            }
            Release(to == DeviceKind.Car ? "货被车取走" : $"货已交给{(to == DeviceKind.Hoist ? "提升机" : "下一节")}");
            Raised?.Invoke("cargoOut", DeviceId);
            return cargo;
        }

        public void TakeCargo(Cargo cargo, DeviceKind from, bool afterTransfer)
        {
            cargo ??= new Cargo();
            if (from == DeviceKind.Car)
            {
                // yzc 车放货到口上：只是有货，不运行（等 WCS 下指令；指令已经先到、在等货的，按那条指令走）
                HasCargo = true;
                Log($"输送线{DeviceId} 车放下一托货");
            }
            else
            {
                Receive(cargo, afterTransfer);
            }
            Raised?.Invoke("cargoIn", DeviceId);
        }
    }
}

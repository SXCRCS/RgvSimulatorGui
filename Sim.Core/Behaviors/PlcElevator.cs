using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.World;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Kean.Tools.RgvSimulatorGui.Behaviors
{
    /// <summary>
    /// 标准提升机（四向车换层）PLC：16 字节协议，WCS 按单字节节点写 DB1，整块读 DB2。
    /// 口径：《凯乐士托盘提升机协议 正式.xlsx》（2026-12-24）。
    /// <para>只模拟 PLC 侧：取车(2) / 送车(3) → 运行 → 完成(2)；收到头 2 应答回空闲。送车要等入车完成 5 才动。
    /// 车进 / 出轿厢由标准规则设置 hasCar，反馈位 .0 跟着变。</para>
    /// <para>接受取车后锁定，不接托盘，直到收到出车完成 6：自清字节 8~11、解锁。取消取车也是写 6：还没执行的命令丢掉，
    /// 在路上的走完直接回空闲，不报完成。故障和复位不解锁、不清 5。</para>
    /// <para>托盘换层不走 WCS：输送线把货交到提升机口时，由交互规则叫层（call）、接货、送货。这期间反馈报运行、不到位、不允许进出，
    /// 托盘在轿厢里时报有物，任务号不动，送完不报完成；WCS 此时下的命令先记着，送完（release）直接转去执行。
    /// 反过来，从接受取车到收到出车完成 6 之间不给托盘用。</para>
    /// </summary>
    internal sealed class PlcElevator : IDeviceBehavior, IByteWriteBehavior, IFieldEditable, ICargoHolder, IOperationStatus
    {
        private const int EntryDoneOffset = 8, SignalBytes = 4;    // 字节 8~11：入车、出车、出库、入库完成

        private readonly byte[] _command = new byte[16];
        private readonly Dictionary<int, int> _targets;
        private readonly IReadOnlyCollection<string> _editable = new[]
        {
            "state", "instruction", "layer", "cabinOccupied", "atLayer", "allowEnter", "allowExit"
        };

        private int _fromLayer;
        private double _moveElapsedMs;
        private double _moveStepMs;
        private int _commandType;
        private bool _hasCar;
        private Cargo _cargo;               // 轿厢里的托盘
        private bool _carRun;               // 正在给四向车换层：从接受取车到出车完成 6
        private bool _palletRun;            // 正在给输送线运托盘：从第一次 call 到 release
        private bool _calling;              // 叫层还没到
        private bool _commandWaiting;       // WCS 的命令收下了还不能执行：在运托盘，或送车没等到入车完成 5
        private bool _enterOpen;            // 提升机自己这边可以进车（到位、没锁）
        private bool _lineBusy;             // 本层层间线不空闲（状态不是 0）

        public PlcElevator(int deviceId, ProtocolTable table, string project, IReadOnlyDictionary<int, int> targets,
            int layerMs, int startLayer, Action<string> log = null, SimWorld world = null)
        {
            DeviceId = deviceId;
            Table = table ?? throw new ArgumentNullException(nameof(table));
            Project = project;
            _targets = targets != null ? new Dictionary<int, int>(targets) : new Dictionary<int, int>();
            LayerMs = Math.Max(1, layerMs);
            Log = log ?? (_ => { });
            World = world;
            int maxLayer = _targets.Count > 0 ? _targets.Values.Max() : 1;
            CurrentLayer = Math.Clamp(startLayer, 1, Math.Max(1, maxLayer));
            TargetLayer = CurrentLayer;
            _fromLayer = CurrentLayer;
            AtFloor = true;
            _enterOpen = true;      // 初始同现场口径：空闲、到位、允许进车
            AllowExit = false;
            State = 0;
            Instruction = 0;
        }

        public int DeviceId { get; }
        public ProtocolTable Table { get; }
        public string Project { get; }
        public int LayerMs { get; }
        public Action<string> Log { get; }
        public SimWorld World { get; set; }
        public DeviceKind Kind => DeviceKind.Hoist;

        public event Action<string, object> Raised;

        public byte State { get; private set; }
        public ushort Instruction { get; private set; }
        public int CurrentLayer { get; private set; }
        public int TargetLayer { get; private set; }
        public bool AtFloor { get; private set; }
        /// <summary>允许进车：提升机自己可以进，并且本层层间线空闲（停着等提升机的托盘不算占用）</summary>
        public bool AllowEnter => _enterOpen && !_lineBusy;
        public bool AllowExit { get; private set; }
        public bool HasCar => _hasCar;

        public bool HasCargo => _cargo != null;

        /// <summary>正在给输送线运托盘</summary>
        public bool PalletRun => _palletRun;

        /// <summary>上报给 WCS 的状态：运托盘期间空闲也报运行</summary>
        public byte ReportedState => State == 0 && _palletRun ? (byte)1 : State;

        private bool Busy => State == 1 || _palletRun;

        private bool EntryDone => _command[EntryDoneOffset] == 5;

        // ===== IDeviceBehavior =====

        /// <summary>单字节写由宿主走 <see cref="OnByteWrite"/>，整块写节点不用</summary>
        public void OnWrite(Fields command)
        {
        }

        public void Tick(TimeSpan elapsed)
        {
            Move(elapsed);
            CheckLine();
        }

        /// <summary>
        /// 看本层层间线空不空闲。只能在 Tick（时钟线程）里读别的设备：界面线程也会调 Fill，
        /// 那时拿着提升机的锁再去要输送线的锁，会和时钟线程互相等死
        /// </summary>
        private void CheckLine()
        {
            int line = _targets.FirstOrDefault(t => t.Value == CurrentLayer).Key;
            bool busy = World?.Find(line)?.Read(b => Convert.ToInt32(b.Get("state"))) is > 0;
            if (busy != _lineBusy && _carRun && _enterOpen)
            {
                Log($"[提升机{DeviceId}] 层间线 {line} {(busy ? "不空闲，暂不允许进车" : "空闲，允许进车")}");
            }
            _lineBusy = busy;
        }

        private void Move(TimeSpan elapsed)
        {
            bool moving = _calling || (State == 1 && CurrentLayer != TargetLayer);
            if (!moving || State >= 30)
            {
                return;                     // 叫层途中故障：停在原地，复位后接着走
            }
            _moveElapsedMs += elapsed.TotalMilliseconds;
            int total = Math.Abs(TargetLayer - _fromLayer);
            int done = Math.Min(total, (int)(_moveElapsedMs / Math.Max(1, _moveStepMs)));
            CurrentLayer = _fromLayer + Math.Sign(TargetLayer - _fromLayer) * done;
            if (done >= total)
            {
                Arrive();
            }
        }

        private void MoveTo(int layer)
        {
            _fromLayer = CurrentLayer;
            TargetLayer = layer;
            AtFloor = _fromLayer == TargetLayer;
            _moveElapsedMs = 0;
            _moveStepMs = Math.Max(1, SimClock.Scale(LayerMs));
        }

        public void Fill(Fields feedback)
        {
            feedback["flag"] = 1L;
            feedback["state"] = (long)ReportedState;
            feedback["instruction"] = (long)Instruction;
            feedback["layer"] = (long)CurrentLayer;
            feedback["cabinOccupied"] = _hasCar || HasCargo ? 1L : 0L;
            feedback["atLayer"] = AtFloor && !_palletRun ? 1L : 0L;
            feedback["allowEnter"] = AllowEnter && !_palletRun ? 1L : 0L;
            feedback["allowExit"] = AllowExit && !_palletRun ? 1L : 0L;
        }

        public object Get(string name) => name switch
        {
            "layer" => (long)CurrentLayer,
            "busy" => Busy,
            "ready" => State == 0 && AtFloor && !_hasCar && !_carRun && !_palletRun,
            "hasCar" => _hasCar,
            "hasCargo" => HasCargo,
            "cargo" => _cargo,
            "fault" => State >= 30,
            _ => null
        };

        public void Invoke(string operation, params object[] args)
        {
            switch (operation)
            {
                case "set" when args.Length == 2 && args[0] is string name:
                    if (string.Equals(name, "hasCar", StringComparison.OrdinalIgnoreCase))
                    {
                        SetHasCar(Expr.Truthy(args[1]));
                    }
                    else
                    {
                        throw new ArgumentException($"提升机没有状态 {name}");
                    }
                    break;
                case "setHasCar" when args.Length == 1:
                    SetHasCar(Expr.Truthy(args[0]));
                    break;
                case "call":
                    Call(Convert.ToInt32(args[0]));
                    break;
                case "release":
                    ReleasePalletRun();
                    break;
                default:
                    throw new ArgumentException($"提升机没有操作 {operation}");
            }
        }

        // ===== 托盘换层（交互规则驱动，WCS 不参与）=====

        private void Call(int layer)
        {
            if (!_palletRun)
            {
                _palletRun = true;
                Log($"[提升机{DeviceId}] 开始运托盘");
            }
            Log($"[提升机{DeviceId}] 输送线叫层：{CurrentLayer} 层 → {layer} 层{(HasCargo ? "，载货" : "")}");
            MoveTo(layer);
            _calling = CurrentLayer != TargetLayer;
        }

        private void ReleasePalletRun()
        {
            if (!_palletRun)
            {
                return;
            }
            _palletRun = false;
            _calling = false;
            TargetLayer = CurrentLayer;
            AtFloor = true;
            Log($"[提升机{DeviceId}] 运托盘结束，停在 {CurrentLayer} 层");
            RunWaiting();
        }

        /// <summary>收下没执行的命令，条件变了再试一次；还不行会接着等</summary>
        private void RunWaiting()
        {
            if (_commandWaiting && !_palletRun && State == 0)
            {
                _commandWaiting = false;
                NewCommand();
            }
        }

        public bool Done(string operation) => operation != "call" || !_calling;

        public int TransferMs => 0;     // 按输送线走一格的时间

        public Cargo PeekCargo() => _cargo;

        public bool CanGive(DeviceKind to) => _cargo != null && !_calling && State < 30;

        public bool CanTake(DeviceKind from) => _palletRun && _cargo == null && !_hasCar && !_calling && State < 30;

        public void BeginTransfer(bool asSource, Cargo cargo) { }

        public void PauseTransfer(bool asSource, bool paused, Cargo cargo) { }

        public void CancelTransfer(bool asSource) { }

        public Cargo GiveCargo(DeviceKind to)
        {
            var cargo = _cargo;
            _cargo = null;
            Log($"[提升机{DeviceId}] {CurrentLayer} 层送出托盘，目标 {cargo?.Destination}");
            return cargo;
        }

        public void TakeCargo(Cargo cargo, DeviceKind from, bool afterTransfer)
        {
            _cargo = cargo ?? new Cargo();
            Log($"[提升机{DeviceId}] {CurrentLayer} 层接入托盘，目标 {_cargo.Destination}");
        }

        // ===== IByteWriteBehavior：WCS 按单字节写 DB1 =====

        public void OnByteWrite(int offset, byte value)
        {
            if (offset < 0 || offset >= _command.Length)
            {
                return;
            }
            _command[offset] = value;
            switch (offset)
            {
                case 0:
                    if (value == 1) NewCommand();
                    else if (value == 2) Ack();
                    else if (value == 4) Reset();
                    _command[0] = 0;
                    break;
                case EntryDoneOffset:
                    if (value == 5)
                    {
                        Log($"[提升机{DeviceId}] 收到入车完成 5");
                        RunWaiting();
                    }
                    break;
                case 9:
                    if (value == 6) ExitDone();
                    break;
            }
        }

        /// <summary>出车完成 6：换层结束或取消，解锁</summary>
        private void ExitDone()
        {
            Log($"[提升机{DeviceId}] 收到出车完成 6，解锁{(_commandWaiting ? "，还没执行的命令作废" : "")}");
            _commandWaiting = false;
            _carRun = false;
            _enterOpen = false;
            AllowExit = false;
            Array.Clear(_command, EntryDoneOffset, SignalBytes);
            if (State == 2)
            {
                State = 0;      // 完成还没应答就取消：不再等应答，否则一直接不了托盘
            }
        }

        public byte ReadByte(int offset) => _command[offset];

        private void NewCommand()
        {
            if (_palletRun)
            {
                _commandWaiting = true;
                Log($"[提升机{DeviceId}] 正在运托盘，WCS 命令等送完再执行");
                return;
            }
            if (State != 0)
            {
                Log($"[提升机{DeviceId}] 当前状态 {State}，拒收新命令");
                return;
            }
            var command = Table.Command.Decode(_command);
            int type = (int)command.Int("type");
            int number = (int)command.Int("number");
            uint destination = (uint)command.Int("destination");
            if (type is not (2 or 3))
            {
                SetFault(31, $"不支持指令类型 {type}");
                return;
            }
            if (!_targets.TryGetValue((int)destination, out int layer))
            {
                SetFault(31, $"目标 {destination} 不在 conveyor{{层}} 参数里");
                return;
            }
            if (type == 2 && _hasCar)
            {
                SetFault(32, "轿厢有车，不能取车");
                return;
            }
            if (type == 3 && !EntryDone)
            {
                _commandWaiting = true;
                Log($"[提升机{DeviceId}] 收到送车，等入车完成 5 再动");
                return;
            }
            if (type == 3 && !_hasCar)
            {
                SetFault(33, "轿厢无车，不能送车");
                return;
            }

            Instruction = (ushort)Math.Clamp(number, 0, 65535);
            _commandType = type;
            _enterOpen = false;
            AllowExit = false;
            _carRun = true;
            MoveTo(layer);
            State = 1;
            Log($"[提升机{DeviceId}] 受理{(type == 2 ? "取车" : "送车")}，任务号 {Instruction}，目标输送机 {destination}（{layer} 层）");
            if (CurrentLayer == TargetLayer)
            {
                Arrive();
            }
        }

        private void Ack()
        {
            if (State == 2)
            {
                State = 0;
                Log($"[提升机{DeviceId}] 收到完成应答 2，回空闲");
            }
        }

        private void Reset()
        {
            if (State < 30)
            {
                Log($"[提升机{DeviceId}] 收到复位 4，当前无故障");
                return;
            }
            State = 0;
            if (!_calling)
            {
                TargetLayer = CurrentLayer;
                AtFloor = true;
                _moveElapsedMs = 0;
            }
            _enterOpen = false;
            AllowExit = false;
            Log($"[提升机{DeviceId}] 收到复位 4，故障清除");
            RunWaiting();
        }

        private void Arrive()
        {
            CurrentLayer = TargetLayer;
            AtFloor = true;
            if (_calling)
            {
                _calling = false;
                Log($"[提升机{DeviceId}] 叫层到 {CurrentLayer} 层");
                Raised?.Invoke("arrive", CurrentLayer);
                return;
            }
            if (_commandType == 2 && !_carRun)
            {
                State = 0;
                Log($"[提升机{DeviceId}] 取车已取消，停在 {CurrentLayer} 层");
                return;
            }
            State = 2;
            _enterOpen = _commandType == 2;
            AllowExit = !_enterOpen;
            Log($"[提升机{DeviceId}] 到 {CurrentLayer} 层，任务号 {Instruction} 完成");
            Raised?.Invoke("arrive", CurrentLayer);
        }

        private void SetHasCar(bool value)
        {
            if (_hasCar == value)
            {
                return;
            }
            _hasCar = value;
            Log($"[提升机{DeviceId}] 轿厢{(value ? "有车" : "无车")}");
        }

        private void SetFault(byte code, string reason)
        {
            State = code;
            AtFloor = true;
            _enterOpen = false;
            AllowExit = false;
            Log($"[提升机{DeviceId}] 故障 {code}：{reason}");
        }

        // ===== IFieldEditable（字段表页手改用）=====

        public IReadOnlyCollection<string> EditableFields => _editable;

        public bool TrySetField(string field, long value, out string error)
        {
            error = null;
            switch (field)
            {
                case "state":
                    State = (byte)Math.Clamp(value, 0, 255);
                    if (State != 1 && !_calling)
                    {
                        TargetLayer = CurrentLayer;
                    }
                    return true;
                case "instruction":
                    Instruction = (ushort)Math.Clamp(value, 0, 65535);
                    return true;
                case "layer":
                    CurrentLayer = Math.Clamp((int)value, 1, Math.Max(1, _targets.Values.DefaultIfEmpty(1).Max()));
                    if (_calling)
                    {
                        MoveTo(TargetLayer);    // 叫层途中改层：从新的层接着走
                        return true;
                    }
                    TargetLayer = CurrentLayer;
                    AtFloor = true;
                    return true;
                case "cabinOccupied":
                    _hasCar = value != 0;
                    if (!_hasCar)
                    {
                        _cargo = null;      // 规则中途终止时滞留在轿厢里的托盘也一起清掉
                    }
                    return true;
                case "atLayer":
                    AtFloor = value != 0;
                    return true;
                case "allowEnter":
                    _enterOpen = value != 0;
                    return true;
                case "allowExit":
                    AllowExit = value != 0;
                    return true;
                default:
                    error = $"不能改字段 {field}";
                    return false;
            }
        }
    }
}

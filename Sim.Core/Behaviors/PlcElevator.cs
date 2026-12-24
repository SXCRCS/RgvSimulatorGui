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
    /// 口径：StandCodeSXC ElevatorProtocol / S7LiftChannel（2026-12-18）。
    /// <para>只模拟 PLC 侧：取车(2) / 送车(3) → 运行 → 完成(2)；收到头 2 应答回空闲；
    /// 收到出车完成 6 后自清字节 8、9（协议口径）。车进 / 出轿厢由标准规则设置 hasCar，反馈位 .0 跟着变。</para>
    /// </summary>
    internal sealed class PlcElevator : IDeviceBehavior, IByteWriteBehavior, IFieldEditable
    {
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
        private bool _entryDone;
        private bool _hasCar;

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
            AllowEnter = true;      // 初始同现场口径：空闲、到位、允许进车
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
        public bool AllowEnter { get; private set; }
        public bool AllowExit { get; private set; }
        public bool HasCar => _hasCar;

        public bool HasCargo => false;
        public Cargo PeekCargo() => null;

        // ===== IDeviceBehavior =====

        /// <summary>单字节写由宿主走 <see cref="OnByteWrite"/>，整块写节点不用</summary>
        public void OnWrite(Fields command)
        {
        }

        public void Tick(TimeSpan elapsed)
        {
            if (State != 1 || CurrentLayer == TargetLayer)
            {
                return;
            }
            _moveElapsedMs += elapsed.TotalMilliseconds;
            int total = Math.Abs(TargetLayer - _fromLayer);
            int done = Math.Min(total, (int)(_moveElapsedMs / Math.Max(1, _moveStepMs)));
            CurrentLayer = _fromLayer + Math.Sign(TargetLayer - _fromLayer) * done;
            if (done >= total)
            {
                CurrentLayer = TargetLayer;
                Arrive();
            }
        }

        public void Fill(Fields feedback)
        {
            feedback["flag"] = 1L;
            feedback["state"] = (long)State;
            feedback["instruction"] = (long)Instruction;
            feedback["layer"] = (long)CurrentLayer;
            feedback["cabinOccupied"] = _hasCar ? 1L : 0L;
            feedback["atLayer"] = AtFloor ? 1L : 0L;
            feedback["allowEnter"] = AllowEnter ? 1L : 0L;
            feedback["allowExit"] = AllowExit ? 1L : 0L;
        }

        public object Get(string name) => name switch
        {
            "layer" => (long)CurrentLayer,
            "busy" => State == 1,
            "ready" => State == 0 && AtFloor && !_hasCar,
            "hasCar" => _hasCar,
            "hasCargo" => false,
            "cargo" => null,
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
                    else if (string.Equals(name, "hasCargo", StringComparison.OrdinalIgnoreCase))
                    {
                        // 本协议只做四向车换层，托盘过渡不走 WCS
                    }
                    else
                    {
                        throw new ArgumentException($"提升机没有状态 {name}");
                    }
                    break;
                case "setHasCar" when args.Length == 1:
                    SetHasCar(Expr.Truthy(args[0]));
                    break;
                case "release":
                    break;
                default:
                    throw new ArgumentException($"提升机没有操作 {operation}");
            }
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
                    break;
                case 8:
                    if (value == 5)
                    {
                        _entryDone = true;
                        Log($"[提升机{DeviceId}] 收到入车完成 5");
                    }
                    break;
                case 9:
                    if (value == 6)
                    {
                        _entryDone = false;
                        AllowExit = false;
                        AllowEnter = false;
                        _command[8] = _command[9] = 0;
                        Log($"[提升机{DeviceId}] 收到出车完成 6，解锁");
                    }
                    break;
            }
        }

        public byte ReadByte(int offset) => _command[offset];

        private void NewCommand()
        {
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
            if (type == 3 && !_hasCar)
            {
                SetFault(33, "轿厢无车，不能送车");
                return;
            }
            if (type == 3 && !_entryDone)
            {
                SetFault(34, "未收到入车完成 5，不能送车");
                return;
            }

            Instruction = (ushort)Math.Clamp(number, 0, 65535);
            _commandType = type;
            _fromLayer = CurrentLayer;
            TargetLayer = layer;
            AllowEnter = false;
            AllowExit = false;
            AtFloor = _fromLayer == TargetLayer;
            _moveElapsedMs = 0;
            _moveStepMs = Math.Max(1, SimClock.Scale(LayerMs));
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
            TargetLayer = CurrentLayer;
            AtFloor = true;
            AllowEnter = false;
            AllowExit = false;
            _moveElapsedMs = 0;
            Log($"[提升机{DeviceId}] 收到复位 4，故障清除");
        }

        private void Arrive()
        {
            CurrentLayer = TargetLayer;
            State = 2;
            AtFloor = true;
            if (_commandType == 2)
            {
                AllowEnter = true;
                AllowExit = false;
            }
            else
            {
                AllowEnter = false;
                AllowExit = true;
            }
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
            AllowEnter = false;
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
                    if (State != 1)
                    {
                        TargetLayer = CurrentLayer;
                    }
                    return true;
                case "instruction":
                    Instruction = (ushort)Math.Clamp(value, 0, 65535);
                    return true;
                case "layer":
                    CurrentLayer = Math.Clamp((int)value, 1, Math.Max(1, _targets.Values.DefaultIfEmpty(1).Max()));
                    TargetLayer = CurrentLayer;
                    AtFloor = true;
                    return true;
                case "cabinOccupied":
                    _hasCar = value != 0;
                    return true;
                case "atLayer":
                    AtFloor = value != 0;
                    return true;
                case "allowEnter":
                    AllowEnter = value != 0;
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

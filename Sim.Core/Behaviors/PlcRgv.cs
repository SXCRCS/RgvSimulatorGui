using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.World;
using System;
using System.Collections.Generic;

namespace Kean.Tools.RgvSimulatorGui.Behaviors
{
    /// <summary>
    /// 单工位标准 RGV（16 字节 OPC，对齐 RCS RgvAbstractDriver / 《通信协议/单工位穿梭车.xlsx》）。
    /// 取货/送货时与同进程的 PlcConveyor 交接货物。
    /// </summary>
    internal sealed class PlcRgv : IDeviceBehavior, ICargoHolder, IFieldEditable
    {
        public const int FrameBytes = 16;
        private static readonly HashSet<string> Editable = new(StringComparer.Ordinal)
        {
            "state", "instruction", "position", "fork1Loaded"
        };

        private int _runLeftMs;
        private Cargo _cargo;
        private bool _inTransfer;
        private int _pendingType;          // 2 pickup / 3 send / 7 move；0 = 无
        private int _pendingDestination;
        private bool _handoffDone;

        public int DeviceId { get; init; }
        public ProtocolTable Table { get; init; }
        public string Project { get; init; }
        public int RunMs { get; init; } = 800;
        public Action<string> Log { get; set; }
        /// <summary>同进程仿真世界；取/送货时找输送线</summary>
        public SimWorld World { get; set; }

        public byte State { get; private set; }           // 0/1/2/>=30
        public ushort Instruction { get; private set; }
        public uint Position { get; private set; } = 1000; // 非 0，避免 RCS 判离线
        public bool HasCargo => _cargo != null && !_cargo.Placeholder;

        public DeviceKind Kind => DeviceKind.Car;
        public event Action<string, object> Raised;

        public void OnWrite(Fields command)
        {
            int header = (int)command.Int("header");
            if (header == 2)
            {
                // 完成应答：回到空闲，保留载货
                if (State == 2)
                {
                    State = 0;
                    Instruction = 0;
                    _pendingType = 0;
                    _pendingDestination = 0;
                    _handoffDone = false;
                    _runLeftMs = 0;
                }
                return;
            }
            if (header == 4)
            {
                if (State >= 30) State = 0;
                return;
            }
            if (header != 1) return;

            if (State == 1) { Log?.Invoke($"RGV{DeviceId} 正在执行指令 {Instruction}，拒收新命令"); return; }
            if (State == 2) { Log?.Invoke($"RGV{DeviceId} 等待完成应答，拒收新命令"); return; }
            if (State >= 30) { Log?.Invoke($"RGV{DeviceId} 故障 {State}，拒收新命令"); return; }

            int type = (int)command.Int("type");
            int number = (int)command.Int("number");
            int destination = (int)command.Int("destination");
            if (type is not (2 or 3 or 7))
            {
                Log?.Invoke($"RGV{DeviceId} 不支持指令类型 {type}");
                return;
            }
            if (type == 2 && HasCargo)
            {
                Log?.Invoke($"RGV{DeviceId} 车上有货，不能取货");
                State = 31;
                return;
            }
            if (type == 3 && !HasCargo)
            {
                Log?.Invoke($"RGV{DeviceId} 车上无货，不能送货");
                State = 32;
                return;
            }

            Instruction = (ushort)Math.Clamp(number, 0, 65535);
            _pendingType = type;
            _pendingDestination = destination;
            _handoffDone = false;
            State = 1;
            _runLeftMs = Scale(RunMs);
            Log?.Invoke($"RGV{DeviceId} 受理指令 {Instruction} 类型 {type} 目标 {destination}");
        }

        public void Tick(TimeSpan elapsed)
        {
            if (State != 1) return;
            if (!_handoffDone)
            {
                string err = TryHandoff();
                if (err != null)
                {
                    Log?.Invoke($"RGV{DeviceId} 交接失败：{err}");
                    State = 33;
                    _runLeftMs = 0;
                    return;
                }
                _handoffDone = true;
            }
            _runLeftMs -= (int)elapsed.TotalMilliseconds;
            if (_runLeftMs > 0) return;
            State = 2;
            Log?.Invoke($"RGV{DeviceId} 指令 {Instruction} 完成（类型 {_pendingType} 目标 {_pendingDestination}）");
        }

        private string TryHandoff()
        {
            if (_pendingType == 7)
            {
                // 运动：不碰货
                return null;
            }
            if (_pendingDestination <= 0) return "目标设备号无效";
            var handle = World?.Find(_pendingDestination);
            if (handle == null) return $"目标 {_pendingDestination} 不在本仿真世界";
            if (handle.Kind != DeviceKind.Conveyor) return $"目标 {_pendingDestination} 不是输送线（{handle.Kind}）";

            if (_pendingType == 2)
            {
                // 取货：从输送线拿货
                string fail = null;
                handle.Mutate(b =>
                {
                    if (b is not ICargoHolder belt)
                    {
                        fail = "目标无货接口";
                        return;
                    }
                    if (!belt.CanGive(DeviceKind.Car))
                    {
                        fail = $"输送线 {_pendingDestination} 当前不能取货";
                        return;
                    }
                    _cargo = belt.GiveCargo(DeviceKind.Car);
                });
                handle.Commit();
                return fail;
            }
            if (_pendingType == 3)
            {
                string fail = null;
                var cargo = _cargo;
                handle.Mutate(b =>
                {
                    if (b is not ICargoHolder belt)
                    {
                        fail = "目标无货接口";
                        return;
                    }
                    if (!belt.CanTake(DeviceKind.Car))
                    {
                        fail = $"输送线 {_pendingDestination} 当前不能接货";
                        return;
                    }
                    belt.TakeCargo(cargo ?? new Cargo { Destination = _pendingDestination, Instruction = Instruction, Action = 1 },
                        DeviceKind.Car, afterTransfer: false);
                });
                handle.Commit();
                if (fail == null) _cargo = null;
                return fail;
            }
            return $"未知类型 {_pendingType}";
        }

        public void Fill(Fields feedback)
        {
            feedback["flag"] = 1;
            feedback["state"] = State;
            feedback["instruction"] = Instruction;
            feedback["position"] = Position;
            feedback["fork1Loaded"] = HasCargo ? 1 : 0;
            feedback["fork2Loaded"] = 0;
            feedback["fork3Loaded"] = 0;
            feedback["onlineOk"] = 1; // bit6 = 1 → 未联机停车
        }

        public object Get(string name) => name switch
        {
            "state" => State,
            "instruction" => Instruction,
            "position" => Position,
            "cargo" => HasCargo,
            "hasCargo" => HasCargo,
            _ => null
        };

        public void Invoke(string operation, params object[] args)
        {
            if (operation == "fault") State = 30;
            else if (operation == "clear") { State = 0; Instruction = 0; }
            else if (operation == "injectCargo") _cargo = new Cargo { Placeholder = false, Destination = DeviceId, Instruction = 1 };
            else if (operation == "clearCargo") _cargo = null;
        }

        public IReadOnlyCollection<string> EditableFields => Editable;

        public bool TrySetField(string field, long value, out string error)
        {
            error = null;
            switch (field)
            {
                case "state": State = (byte)Math.Clamp(value, 0, 255); return true;
                case "instruction": Instruction = (ushort)Math.Clamp(value, 0, 65535); return true;
                case "position": Position = (uint)Math.Max(0, value); return true;
                case "fork1Loaded":
                    if (value != 0) _cargo ??= new Cargo { Placeholder = false, Destination = DeviceId };
                    else _cargo = null;
                    return true;
                default:
                    error = $"不可改 {field}";
                    return false;
            }
        }

        public Cargo PeekCargo() => _cargo;
        public bool CanGive(DeviceKind to) => HasCargo && !_inTransfer && State != 1;
        public bool CanTake(DeviceKind from) => !HasCargo && !_inTransfer && State != 1;
        public void BeginTransfer(bool asSource, Cargo cargo) => _inTransfer = true;
        public void PauseTransfer(bool asSource, bool paused, Cargo cargo) { }
        public void CancelTransfer(bool asSource) => _inTransfer = false;
        public Cargo GiveCargo(DeviceKind to)
        {
            var c = _cargo;
            _cargo = null;
            _inTransfer = false;
            return c;
        }
        public void TakeCargo(Cargo cargo, DeviceKind from, bool afterTransfer)
        {
            _cargo = cargo;
            _inTransfer = false;
        }
        public int TransferMs => RunMs;

        private static int Scale(int ms) => Math.Max(50, SimClock.Scale(ms));
    }
}

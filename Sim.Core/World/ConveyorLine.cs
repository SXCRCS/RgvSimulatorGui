using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Trace;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>
    /// 输送线宿主：一个 OPC 服务器上的一组输送线共用一把锁（同一个 PLC），挂在全局 50 ms 时钟上推进。
    /// 每次推进：各节 Tick → 交互规则 Pump → 把反馈帧推给 OPC（帧没变不推，由服务器判断）。
    /// 传输（OPC 节点、写入回调）由界面工程的 ConveyorOpcServer 负责，这里通过 <see cref="Push"/> 推帧。
    /// </summary>
    internal sealed class ConveyorLine : IDisposable
    {
        private readonly SimClock _clock;
        private readonly Action<TimeSpan> _tick;
        private readonly Dictionary<int, Handle> _handles = new();

        public ConveyorLine(IEnumerable<PlcConveyor> devices, Action<PlcConveyor> push, SimClock clock, SimWorld world, Action<string> log)
        {
            Devices = devices.ToList();
            Push = push ?? (_ => { });
            World = world;
            _clock = clock;
            _tick = Advance;
            foreach (var device in Devices)
            {
                device.Log = log ?? (_ => { });
                device.Exists = id => Devices.Any(d => d.DeviceId == id) || world?.Find(id) != null;
                device.IsDock = world?.Docks.Any(d => d.Conveyor == device.DeviceId) == true;
                device.HasRoute = destination => world?.Routes.NextToward(device.DeviceId, destination) != null;
                var handle = new Handle(this, device);
                _handles[device.DeviceId] = handle;
                device.Raised += handle.OnRaised;
            }
        }

        public IReadOnlyList<PlcConveyor> Devices { get; }

        public Action<PlcConveyor> Push { get; }

        public SimWorld World { get; }

        /// <summary>这组输送线的锁：状态只在这把锁里改</summary>
        public object Gate { get; } = new();

        /// <summary>登记到交互层、挂上时钟</summary>
        public void Start()
        {
            foreach (var handle in _handles.Values)
            {
                World?.Register(handle);
            }
            _clock?.Add(_tick);
        }

        /// <summary>界面 / 注入 / WCS 命令：在锁里改，马上推帧</summary>
        public void Update(PlcConveyor device, Action change)
        {
            lock (Gate)
            {
                change();
                Push(device);
            }
        }

        public T Read<T>(Func<T> read)
        {
            lock (Gate)
            {
                return read();
            }
        }

        public void Advance(TimeSpan elapsed)
        {
            lock (Gate)
            {
                foreach (var device in Devices)
                {
                    device.Tick(elapsed);
                }
                // yzc 到端头的 atEnd 马上交给规则：能交出去的在同一拍里交掉，推帧前看不到"停在端头"
                World?.Engine.Pump();
                foreach (var device in Devices)
                {
                    Push(device);
                }
            }
        }

        public void Dispose()
        {
            _clock?.Remove(_tick);
            foreach (var handle in _handles.Values)
            {
                handle.Device.Raised -= handle.OnRaised;
                World?.Unregister(handle.Device.DeviceId);
            }
        }

        private sealed class Handle(ConveyorLine line, PlcConveyor device) : IDeviceHandle
        {
            public PlcConveyor Device { get; } = device;

            int IDeviceHandle.Device => Device.DeviceId;

            public string TraceFile => Device.Tracer?.File ?? MessageTrace.FileName(Device.Project, Device.Table?.Name ?? Protocol.ProtocolCatalog.PlcConveyorName, Device.DeviceId);

            public DeviceKind Kind => DeviceKind.Conveyor;

            public IDeviceBehavior Behavior => Device;

            public void Mutate(Action<IDeviceBehavior> change)
            {
                lock (line.Gate)
                {
                    change(Device);
                }
            }

            public T Read<T>(Func<IDeviceBehavior, T> read)
            {
                lock (line.Gate)
                {
                    return read(Device);
                }
            }

            public void Commit()
            {
                lock (line.Gate)
                {
                    line.Push(Device);
                }
            }

            public void OnRaised(string name, object arg)
            {
                line.World?.Engine.Enqueue(Device.DeviceId, name, arg);
                MessageTrace.Write(TraceFile, Device.DeviceId, "event", w => w.WriteString("name", name));
            }
        }
    }
}

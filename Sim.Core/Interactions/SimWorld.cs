using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.World;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Kean.Tools.RgvSimulatorGui.Interactions
{
    /// <summary>规则里对一台在跑的设备的引用</summary>
    internal sealed record DeviceRef(int Id, DeviceKind Kind)
    {
        public string KindName => Kind.ToString().ToLowerInvariant();

        public override string ToString() => $"{KindName} {Id}";
    }

    /// <summary>dock(conveyor) 的返回值</summary>
    internal sealed record DockValue(int Hoist, int Tier, string Side, int Conveyor);

    /// <summary>
    /// 交互层的世界：在跑的设备（注册表）、货位地图、对接关系，以及 5 个关系函数（设计文档第 7.2 节）。
    /// 设备启动时 Register，停止时 Unregister；规则引擎通过它找设备、求关系。
    /// </summary>
    internal sealed class SimWorld
    {
        private readonly Dictionary<int, IDeviceHandle> _devices = new();
        private readonly object _lock = new();

        public SimWorld(CellMap map, IReadOnlyList<Dock> docks, RuleSet rules, Action<string> log)
        {
            Map = map;
            Docks = docks ?? Array.Empty<Dock>();
            Log = log ?? (_ => { });
            Engine = new RuleEngine(this, rules ?? new RuleSet(), Log);
        }

        public CellMap Map { get; }

        public IReadOnlyList<Dock> Docks { get; }

        /// <summary>输送线实物线路（project.json 的 conveyorRoutes）；没配是空的</summary>
        public ConveyorRoutes Routes { get; init; } = ConveyorRoutes.Empty;

        public RuleEngine Engine { get; }

        public Action<string> Log { get; }

        public void Register(IDeviceHandle device)
        {
            lock (_lock)
            {
                _devices[device.Device] = device;
            }
        }

        public void Unregister(int device)
        {
            lock (_lock)
            {
                _devices.Remove(device);
            }
            Engine.DeviceGone(device);
        }

        public IDeviceHandle Find(int device)
        {
            lock (_lock)
            {
                return _devices.TryGetValue(device, out var handle) ? handle : null;
            }
        }

        public DeviceRef Ref(int device) => Find(device) is { } h ? new DeviceRef(h.Device, h.Kind) : null;

        // ===== 关系函数 =====

        /// <summary>deviceAt(cell)：货位关联的设备（cells.csv 的 device 列）；设备没在跑返回 null</summary>
        public DeviceRef DeviceAt(object cell, int preferTier) => ToCell(cell, preferTier)?.Device is int id ? Ref(id) : null;

        /// <summary>dock(conveyor)：这节输送线对接的 { hoist, tier, side }</summary>
        public DockValue DockOf(object conveyor) =>
            IdOf(conveyor) is int id && Docks.FirstOrDefault(d => d.Conveyor == id) is { } dock
                ? new DockValue(dock.Hoist, dock.Tier, dock.Side, dock.Conveyor)
                : null;

        /// <summary>dockAt(hoist, tier, side)：提升机在某层某侧对接的输送线（设备没在跑返回 null）</summary>
        public DeviceRef DockAt(object hoist, object tier, object side)
        {
            if (IdOf(hoist) is not int h || Expr.ToNumber(tier) is not double t)
            {
                return null;
            }
            var dock = Docks.FirstOrDefault(d => d.Hoist == h && d.Tier == (int)t && string.Equals(d.Side, side as string, StringComparison.OrdinalIgnoreCase));
            return dock == null ? null : Ref(dock.Conveyor);
        }

        /// <summary>next(conveyor)：下一节输送线（设备表里的"下一节"）</summary>
        public DeviceRef Next(object conveyor)
        {
            if (IdOf(conveyor) is not int id || Find(id) is not { } handle)
            {
                return null;
            }
            return handle.Read(b => b.Get("next")) is int next && next > 0 ? Ref(next) : null;
        }

        /// <summary>
        /// toward(device, destination)：按线路表从 device 去 destination 的下一台（输送线或提升机）；
        /// 没配线路、走不到、或下一台没在跑返回 null
        /// </summary>
        public DeviceRef Toward(object device, object destination) =>
            IdOf(device) is int from && IdOf(destination) is int to && Routes.NextToward(from, to) is int next ? Ref(next) : null;

        /// <summary>layerOf(device)：设备所在层。在跑的设备先问它自己（车、提升机），再查 docks、地图</summary>
        public object LayerOf(object device)
        {
            if (IdOf(device) is not int id)
            {
                return null;
            }
            if (Find(id) is { } handle && handle.Kind != DeviceKind.Conveyor && handle.Read(b => b.Get("layer")) is { } layer)
            {
                return Convert.ToInt64(layer);
            }
            if (Docks.FirstOrDefault(d => d.Conveyor == id) is { } dock)
            {
                return (long)dock.Tier;
            }
            var tiers = Map?.Cells.Where(c => c.Device == id).Select(c => c.Tier).Distinct().ToList();
            return tiers?.Count == 1 ? tiers[0] : null;
        }

        /// <summary>货位：Cell、货位编码、码值（按 preferTier 取共用码）都行</summary>
        public Cell ToCell(object value, int preferTier)
        {
            if (Map == null)
            {
                return null;
            }
            switch (value)
            {
                case Cell cell:
                    return cell;
                case string name:
                    return Map.TryGetCell(name, out var byName) ? byName : null;
            }
            return Expr.ToNumber(value) is double code && Map.TryGetCell((int)code, preferTier, out var byCode) ? byCode : null;
        }

        public static int? IdOf(object value) => value switch
        {
            DeviceRef d => d.Id,
            long l => (int)l,
            int i => i,
            double d => (int)d,
            _ => null
        };
    }
}

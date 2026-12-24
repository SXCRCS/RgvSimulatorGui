using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Kean.Tools.RgvSimulatorGui.Protocol
{
    /// <summary>
    /// 协议字段表（config/protocols/ 下的全部 *.json）。启动时加载并校验，任一份不通过就拒绝启动。
    /// “必须有哪些字段”按行为类登记（行为类读写的字段，表里缺了就报错），不按文件名：
    /// 同一类设备换一种报文布局，只要加一份字段表、在 project.json 的 behaviors 里把 protocol 指过去（阶段 6 补）。
    /// 四份缺省表（智世车、世仓车、智世提升机、PLC 输送线）给界面参数框 / --scenario 手工建的设备用。
    /// </summary>
    internal sealed class ProtocolCatalog
    {
        public const string ZhishiRgvName = "zhishi-rgv-1.1", ShicangRgvName = "shicang-rgv", ZhishiHoistName = "zhishi-hoist-2.3", PlcConveyorName = "plc-conveyor-10b",
            PlcRgvName = "plc-rgv-16b", PlcElevatorName = "plc-elevator-16b", GalaxisShuttleName = "galaxis-shuttle", SingleShuttleName = "single-shuttle-16b";

        /// <summary>行为类 → 它要的字段（命令区、反馈区；按字段的 as 名，没有 as 按 name）+ 传输方式 + 缺省字段表</summary>
        private static readonly Dictionary<string, (string[] Command, string[] Feedback, string Transport, string Default)> Behaviors = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ZhishiRgv"] = (
                new[] { "taskType", "startQrCode", "endQrCode", "direction", "palletPlace", "chargeOn", "update" },
                new[] { "work", "location", "battery", "warnType", "warnCode", "middle", "lift", "turn", "chargeOn", "chargeOk", "pallet" },
                "modbus", ZhishiRgvName),
            ["ShicangRgv"] = (
                new[] { "CommandID", "CommandType", "TaskID", "FromBay", "FromRow", "FromTier", "ToBay", "ToRow", "ToTier", "PalletID", "Point_Count" },
                new[] { "HeartBeat", "CommandID", "instruction", "CommandState", "BufCommandID", "BufCommandState", "TaskID", "TaskFlag", "Bay", "Row", "Tier",
                        "HighStatus", "BatteryStatus", "PalletState", "ControlMode", "FaultState", "EStop", "MotionStatus", "LowBattery", "ChargeStatus",
                        "TowardX", "FullBattery", "CallBackStatus", "CyclicDischarge", "Speed", "FaultCode1", "FaultCode2", "barcode", "Weight",
                        "TotalMileage", "TotalRunTime" },
                "opcua", ShicangRgvName),
            ["ZhishiHoist"] = (
                new[] { "lifterCode", "taskCode", "taskType", "layer", "taskUpdate", "stepType", "stepUpdate", "sysStop", "sysRest", "taskInit" },
                new[] { "lifeCount", "lifterCode", "model", "warnType", "cargo", "vehicle", "taskCode", "layerCount", "currentLayer", "platformPos",
                        "chainRun", "ready", "sysStatus", "updateCode", "taskType", "taskStatus", "stepType", "taskUpdate", "stepUpdate", "warnCode" },
                "modbus", ZhishiHoistName),
            ["PlcConveyor"] = (
                new[] { "header", "type", "number", "destination" },
                new[] { "state", "instruction", "hasCargo", "allowPick", "allowDrop", "action" },
                "opcua", PlcConveyorName),
            ["PlcRgv"] = (
                new[] { "header", "type", "number", "destination" },
                new[] { "state", "instruction", "position", "fork1Loaded", "onlineOk" },
                "opcua", PlcRgvName),
            ["PlcElevator"] = (
                new[] { "header", "type", "number", "destination", "entryDone", "exitDone" },
                new[] { "flag", "state", "instruction", "layer", "cabinOccupied", "atLayer", "allowEnter", "allowExit" },
                "opcua", PlcElevatorName),
            // yzc GALAXIS 穿梭板（自定义 TCP）：hasRack、taskEndNodeType、异常位等示例版没有的字段不算必要字段
            ["GalaxisShuttle"] = (
                new[] { "seqNo", "deviceNo", "taskNo", "taskType", "distance", "startX", "startY", "startZ", "endX", "endY", "endZ" },
                new[] { "seqNo", "deviceNo", "taskNo", "taskResult", "curX", "curY", "curZ", "distance", "curBarcode", "carStatus", "palletStatus",
                        "reserveStatus", "driveDirection", "electric" },
                "tcp", GalaxisShuttleName),
            // 单工位穿梭车（单叉轨道车 RGV，OPC UA 16 字节，DB1 下行 / DB2 上行）
            ["SingleShuttle"] = (
                new[] { "flag", "command", "taskNo", "target" },
                new[] { "flag", "state", "taskNo", "position", "fork1Loaded", "fork2Loaded", "fork3Loaded",
                        "fork1Middle", "fork2Middle", "fork3Middle", "onlineStopCanceled" },
                "opcua", SingleShuttleName)
        };

        /// <summary>不用字段表的行为类（字节数取标签）</summary>
        public const string PassiveName = "Passive";

        /// <summary>通用握手型（行为由 config/behaviors/{spec}.json 描述，字段表也由它指定）</summary>
        public const string HandshakeName = "Handshake";

        private readonly Dictionary<string, ProtocolTable> _tables = new(StringComparer.OrdinalIgnoreCase);

        private ProtocolCatalog()
        {
        }

        /// <summary>启动时加载的那一份（App.OnStartup）；加载失败则模拟器不启动</summary>
        public static ProtocolCatalog Current { get; set; }

        /// <summary>认识的行为类名（含 Passive）</summary>
        public static IEnumerable<string> BehaviorNames => Behaviors.Keys.Append(PassiveName).Append(HandshakeName);

        public string Folder { get; private set; }
        public ProtocolTable ZhishiRgv => Find(ZhishiRgvName);
        public ProtocolTable ShicangRgv => Find(ShicangRgvName);
        public ProtocolTable ZhishiHoist => Find(ZhishiHoistName);
        public ProtocolTable PlcConveyor => Find(PlcConveyorName);
        public ProtocolTable PlcRgv => Find(PlcRgvName);
        public ProtocolTable PlcElevator => Find(PlcElevatorName);
        public ProtocolTable GalaxisShuttle => Find(GalaxisShuttleName);
        public ProtocolTable SingleShuttle => Find(SingleShuttleName);

        /// <summary>能给某行为类用的全部字段表（界面下拉选字段表用）</summary>
        public IEnumerable<ProtocolTable> TablesFor(string behavior) => _tables.Values.Where(t => Check(behavior, t) == null).OrderBy(t => t.Name, NaturalComparer.Instance);

        /// <summary>加载的全部字段表</summary>
        public IReadOnlyCollection<ProtocolTable> Tables => _tables.Values;

        /// <summary>按名字（文件名，也是 project.json behaviors 里的 protocol）找字段表；没有返回 null</summary>
        public ProtocolTable Find(string name) => name != null && _tables.TryGetValue(name, out var table) ? table : null;

        /// <summary>行为类的缺省字段表名（Passive / 不认识的返回 null）</summary>
        public static string DefaultFor(string behavior) => behavior != null && Behaviors.TryGetValue(behavior, out var b) ? b.Default : null;

        /// <summary>缺省目录：程序目录下的 config/protocols（工程里的 config 随编译复制过去）</summary>
        public static string DefaultFolder => Path.Combine(AppContext.BaseDirectory, "config", "protocols");

        /// <summary>
        /// 某行为类能不能用这份字段表：传输方式要对（智世车、提升机是 Modbus 从站，世仓车、输送线是 OPC 节点），行为类要的字段都要有。
        /// 能用返回 null，否则返回原因
        /// </summary>
        public static string Check(string behavior, ProtocolTable table)
        {
            if (!Behaviors.TryGetValue(behavior ?? "", out var need))
            {
                return $"行为类 {behavior} 不用字段表";
            }
            var problems = new List<string>();
            if (!string.Equals(table.Transport, need.Transport, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"transport 是 {table.Transport}，{behavior} 要 {need.Transport}");
            }
            var command = need.Command.Where(f => table.Command.Find(f) == null).ToList();
            var feedback = need.Feedback.Where(f => table.Feedback.Find(f) == null).ToList();
            if (command.Count > 0)
            {
                problems.Add($"命令区缺字段 {string.Join("、", command)}");
            }
            if (feedback.Count > 0)
            {
                problems.Add($"反馈区缺字段 {string.Join("、", feedback)}");
            }
            return problems.Count == 0 ? null : string.Join("；", problems);
        }

        /// <summary>加载并校验目录下全部字段表（四份缺省表必须在、且满足各自行为类）；错误全部收齐后一起抛出（每行一条，带文件名和行号）</summary>
        public static ProtocolCatalog Load(string folder = null)
        {
            folder ??= DefaultFolder;
            var catalog = new ProtocolCatalog { Folder = folder };
            var errors = new List<string>();
            var files = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList() : new List<string>();
            foreach (var path in files)
            {
                string name = Path.GetFileNameWithoutExtension(path);
                // 缺省表按行为类的必要字段校验（报错带行号）；其他表先只校验格式，用到时（project.json 指过去）再按行为类查字段
                var owner = Behaviors.FirstOrDefault(b => string.Equals(b.Value.Default, name, StringComparison.OrdinalIgnoreCase));
                try
                {
                    var table = owner.Key != null
                        ? ProtocolTable.Load(path, owner.Value.Command, owner.Value.Feedback)
                        : ProtocolTable.Load(path);
                    if (!string.Equals(table.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        errors.Add($"{name}.json 里的 name 是【{table.Name}】，应与文件名一致");
                        continue;
                    }
                    catalog._tables[name] = table;
                }
                catch (ProtocolException ex)
                {
                    errors.Add(ex.Message);
                }
            }
            foreach (var name in Behaviors.Values.Select(b => b.Default))
            {
                if (!files.Any(f => string.Equals(Path.GetFileNameWithoutExtension(f), name, StringComparison.OrdinalIgnoreCase)))
                {
                    errors.Add($"找不到字段表 {Path.Combine(folder, name + ".json")}");
                }
            }
            if (errors.Count > 0)
            {
                throw new ProtocolException(string.Join(Environment.NewLine, errors));
            }
            return catalog;
        }
    }
}

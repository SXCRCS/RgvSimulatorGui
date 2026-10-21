using System;
using System.Collections.Generic;
using System.IO;

namespace Kean.Tools.RgvSimulatorGui.Protocol
{
    /// <summary>
    /// 模拟器用到的四份字段表（config/protocols/）。启动时加载并校验，任一份不通过就拒绝启动。
    /// 每份表登记"行为类要用的字段"：行为类（ZhishiRgv / ShicangRgv / ZhishiHoist / PlcConveyor）读写的字段，表里缺了就报错。
    /// </summary>
    internal sealed class ProtocolCatalog
    {
        public const string ZhishiRgvName = "zhishi-rgv-1.1", ShicangRgvName = "shicang-rgv", ZhishiHoistName = "zhishi-hoist-2.3", PlcConveyorName = "plc-conveyor-10b";

        private static readonly Dictionary<string, (string[] Command, string[] Feedback)> Required = new()
        {
            [ZhishiRgvName] = (
                new[] { "taskType", "startQrCode", "endQrCode", "direction", "palletPlace", "chargeOn", "update" },
                new[] { "work", "location", "battery", "warnType", "warnCode", "middle", "lift", "turn", "chargeOn", "chargeOk", "pallet" }),
            [ShicangRgvName] = (
                new[] { "CommandID", "CommandType", "TaskID", "FromBay", "FromRow", "FromTier", "ToBay", "ToRow", "ToTier", "PalletID", "Point_Count" },
                new[] { "HeartBeat", "CommandID", "instruction", "CommandState", "BufCommandID", "BufCommandState", "TaskID", "TaskFlag", "Bay", "Row", "Tier",
                        "HighStatus", "BatteryStatus", "PalletState", "ControlMode", "FaultState", "EStop", "MotionStatus", "LowBattery", "ChargeStatus",
                        "TowardX", "FullBattery", "CallBackStatus", "CyclicDischarge", "Speed", "FaultCode1", "FaultCode2", "barcode", "Weight",
                        "TotalMileage", "TotalRunTime" }),
            [ZhishiHoistName] = (
                new[] { "lifterCode", "taskCode", "taskType", "layer", "taskUpdate", "stepType", "stepUpdate", "sysStop", "sysRest", "taskInit" },
                new[] { "lifeCount", "lifterCode", "model", "warnType", "cargo", "vehicle", "taskCode", "layerCount", "currentLayer", "platformPos",
                        "chainRun", "ready", "sysStatus", "updateCode", "taskType", "taskStatus", "stepType", "taskUpdate", "stepUpdate", "warnCode" }),
            [PlcConveyorName] = (
                new[] { "header", "type", "number", "destination" },
                new[] { "state", "instruction", "hasCargo", "allowPick", "allowDrop", "action" })
        };

        private ProtocolCatalog()
        {
        }

        /// <summary>启动时加载的那一份（App.OnStartup）；加载失败则模拟器不启动</summary>
        public static ProtocolCatalog Current { get; set; }

        public string Folder { get; private set; }
        public ProtocolTable ZhishiRgv { get; private set; }
        public ProtocolTable ShicangRgv { get; private set; }
        public ProtocolTable ZhishiHoist { get; private set; }
        public ProtocolTable PlcConveyor { get; private set; }

        /// <summary>按名字（project.json behaviors 里的 protocol）找字段表；没有返回 null</summary>
        public ProtocolTable Find(string name) => name switch
        {
            ZhishiRgvName => ZhishiRgv,
            ShicangRgvName => ShicangRgv,
            ZhishiHoistName => ZhishiHoist,
            PlcConveyorName => PlcConveyor,
            _ => null
        };

        /// <summary>缺省目录：程序目录下的 config/protocols（工程里的 config 随编译复制过去）</summary>
        public static string DefaultFolder => Path.Combine(AppContext.BaseDirectory, "config", "protocols");

        /// <summary>加载并校验四份表；错误全部收齐后一起抛出（每行一条，带文件名和行号）</summary>
        public static ProtocolCatalog Load(string folder = null)
        {
            folder ??= DefaultFolder;
            var catalog = new ProtocolCatalog { Folder = folder };
            var errors = new List<string>();
            ProtocolTable Load(string name)
            {
                var path = Path.Combine(folder, name + ".json");
                if (!File.Exists(path))
                {
                    errors.Add($"找不到字段表 {path}");
                    return null;
                }
                try
                {
                    var (command, feedback) = Required[name];
                    var table = ProtocolTable.Load(path, command, feedback);
                    if (table.Name != name)
                    {
                        errors.Add($"{name}.json 里的 name 是【{table.Name}】，应与文件名一致");
                    }
                    return table;
                }
                catch (ProtocolException ex)
                {
                    errors.Add(ex.Message);
                    return null;
                }
            }
            catalog.ZhishiRgv = Load(ZhishiRgvName);
            catalog.ShicangRgv = Load(ShicangRgvName);
            catalog.ZhishiHoist = Load(ZhishiHoistName);
            catalog.PlcConveyor = Load(PlcConveyorName);
            if (errors.Count > 0)
            {
                throw new ProtocolException(string.Join(Environment.NewLine, errors));
            }
            return catalog;
        }
    }
}

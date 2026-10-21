using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>devices.json 里的一台设备，加上按 project.json 匹配出的行为类、字段表和监听端点</summary>
    internal sealed record ProjectDevice(
        int Id, string Type, string Connection, string Server,
        string Behavior, string Protocol, string Endpoint, JsonObject Params, string Spec = null);

    /// <summary>输送线 ⇄ 提升机对接（库里没有，project.json 手写）</summary>
    internal sealed record Dock(int Hoist, int Tier, string Side, int Conveyor);

    /// <summary>
    /// 项目配置 project.json（设计文档第 6 节）：货位地图、设备清单、行为匹配、参数、sharedCodes、docks、车的初始位置；
    /// 监听端点读 RCS 的 appsettings.json（Connections 段：server 名 → 地址）。
    /// 加载不抛异常：问题分成 Errors（有就拒绝启动）和 Warnings（只提示）。
    /// </summary>
    internal sealed class SimProject
    {
        private static readonly JsonDocumentOptions JsonOptions = new()
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        /// <summary>本项目的交互层（界面按项目建，设备启动时登记进来；规则不跨项目）</summary>
        public Interactions.SimWorld World { get; set; }

        public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "config", "chongqing", "project.json");

        public string FilePath { get; private set; }
        public string Name { get; private set; }
        public CellMap Map { get; private set; }
        public IReadOnlyList<ProjectDevice> Devices { get; private set; } = Array.Empty<ProjectDevice>();
        public string AppsettingsPath { get; private set; }
        public int OpcNamespace { get; private set; } = 3;
        public string NodeTemplate { get; private set; } = "{server}.{tag}";

        /// <summary>行为类名 → 参数（如 ZhishiRgv → { stepMs, workMs, busyHoldMs }）</summary>
        public Dictionary<string, JsonObject> Params { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>某个行为类的参数；没配返回 null</summary>
        public JsonObject ParamsOf(string behavior) => Params.TryGetValue(behavior, out var value) ? value : null;

        public Dictionary<int, int?> SharedCodes { get; } = new();
        public List<Dock> Docks { get; } = new();

        /// <summary>车号 → 初始码值（project.json 的 start，已换算成码值）</summary>
        public SortedDictionary<int, int> Start { get; } = new();

        /// <summary>规则文件（绝对路径，按加载顺序）</summary>
        public List<string> Rules { get; } = new();

        /// <summary>加载、校验过的交互规则（有错时 Errors 里会有，拒绝启动）</summary>
        public Interactions.RuleSet RuleSet { get; private set; } = new();
        public List<string> Errors { get; } = new();
        public List<string> Warnings { get; } = new();
        public bool Ok => Errors.Count == 0;

        /// <summary>地图、设备清单的来源（日志 / 界面显示）：库 xxx，或快照</summary>
        public string DataSource { get; private set; } = "快照";

        /// <summary>这次是从 RCS 库读出来的（false = 用的快照）</summary>
        public bool FromDatabase { get; private set; }

        /// <summary>快照时间（snapshot.json 里记的读库时间；没有就取 cells 文件的修改时间）</summary>
        public DateTime? SnapshotTime { get; private set; }

        /// <param name="offline">--offline：只用快照，不连库（回放一律走离线）</param>
        public static SimProject Load(string path = null, bool offline = false)
        {
            path = Path.GetFullPath(path ?? DefaultPath);
            var project = new SimProject { FilePath = path };
            try
            {
                project.LoadCore(path, offline);
            }
            catch (Exception ex)
            {
                project.Errors.Add($"{Path.GetFileName(path)} 读不了：{ex.Message}");
            }
            return project;
        }

        private void LoadCore(string path, bool offline)
        {
            string folder = Path.GetDirectoryName(path);
            var root = JsonNode.Parse(File.ReadAllText(path), documentOptions: JsonOptions)?.AsObject()
                       ?? throw new InvalidDataException("不是 JSON 对象");
            Name = (string)root["project"] ?? Path.GetFileName(folder);

            if (root["opcua"] is JsonObject opc)
            {
                OpcNamespace = (int?)opc["namespaceIndex"] ?? OpcNamespace;
                NodeTemplate = (string)opc["nodeTemplate"] ?? NodeTemplate;
            }
            if (root["params"] is JsonObject parameters)
            {
                foreach (var (behavior, value) in parameters)
                {
                    if (value is JsonObject obj)
                    {
                        Params[behavior] = obj;
                    }
                }
            }
            if (root["sharedCodes"] is JsonObject shared)
            {
                foreach (var (key, value) in shared)
                {
                    if (!int.TryParse(key, out int hoist))
                    {
                        Errors.Add($"sharedCodes 的键 {key} 不是提升机号");
                        continue;
                    }
                    SharedCodes[hoist] = value == null ? null : (int?)value;
                }
            }
            if (root["rules"] is JsonArray rules)
            {
                Rules.AddRange(rules.Select(r => (string)r).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => Resolve(folder, r)));
                // yzc 规则加载时校验：引用的设备类、状态、事件、操作、函数不存在就拒绝启动
                RuleSet = Interactions.RuleSet.Load(Rules, Errors);
            }

            // 先找 RCS 的 appsettings（监听端点、库连接都从它来），再从库读地图和设备清单（读不到用快照）
            var connections = LoadConnections(folder, (string)root["rcsAppsettings"]);
            string cellsPath = Resolve(folder, (string)root["cells"] ?? "cells.csv");
            string devicesPath = Resolve(folder, (string)root["devices"] ?? "devices.json");
            ReadDatabase(root["database"] as JsonObject, folder, cellsPath, devicesPath, offline);

            // 设备清单 + 行为匹配 + 监听端点
            var devices = LoadDevices(devicesPath);
            var behaviors = (root["behaviors"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new List<JsonObject>();
            CheckBehaviors(behaviors);
            Devices = devices.Select(d => Match(d, behaviors, connections)).ToList();

            // 货位地图（提升机车位缺层按 devices.json 里的提升机查）
            var hoists = Devices.Where(d => string.Equals(d.Type, "Elevator", StringComparison.OrdinalIgnoreCase)).Select(d => d.Id).ToList();
            Map = CellMap.Load(cellsPath, SharedCodes, hoists, Errors);

            LoadDocks(root["docks"] as JsonArray);
            LoadStart(root["start"] as JsonObject);
        }

        /// <summary>
        /// project.json 的 database 段（cells、devices 两条 select）：从 RCS 库读，读成功写快照（cells.csv / devices.json 同格式 + snapshot.json 记时间）；
        /// 连不上、或 --offline 时用快照。没有 database 段就只用 cells / devices 文件。
        /// </summary>
        private void ReadDatabase(JsonObject database, string folder, string cellsPath, string devicesPath, bool offline)
        {
            string metaPath = Path.Combine(folder, "snapshot.json");
            SnapshotTime = ReadSnapshotTime(metaPath, cellsPath);
            if (database == null)
            {
                DataSource = "配置目录里的文件";
                return;
            }
            string cellsSql = (string)database["cells"], devicesSql = (string)database["devices"];
            if (string.IsNullOrWhiteSpace(cellsSql) || string.IsNullOrWhiteSpace(devicesSql))
            {
                Errors.Add("project.json 的 database 段要有 cells、devices 两条 select");
                return;
            }
            string snapshot = SnapshotTime is DateTime time ? $"快照（{time:yyyy-MM-dd HH:mm:ss}）" : "快照（时间未知）";
            if (offline)
            {
                DataSource = snapshot + "，--offline 不连库";
                return;
            }
            if (AppsettingsPath == null)
            {
                DataSource = snapshot;
                Warnings.Add($"找不到 RCS 的 appsettings.json，连不了库，用{snapshot}启动");
                return;
            }
            string description = "RCS 库";
            try
            {
                var db = RcsDatabase.FromAppsettings(AppsettingsPath);
                description = db.Description;
                var cells = db.Select(cellsSql);
                var devices = db.Select(devicesSql);
                string csv = CellsCsv(cells);
                string json = DevicesJson(devices);
                // yzc 快照：内容变了才重写 cells / devices（文件时间不乱跳），snapshot.json 每次记读库时间
                WriteIfChanged(cellsPath, csv);
                WriteIfChanged(devicesPath, json);
                var now = DateTime.Now;
                var meta = new JsonObject
                {
                    ["time"] = now.ToString("yyyy-MM-dd HH:mm:ss"),
                    ["from"] = description,
                    ["cells"] = cells.Count,
                    ["devices"] = devices.Count
                };
                File.WriteAllText(metaPath, meta.ToJsonString(PrettyJson) + "\n", new System.Text.UTF8Encoding(false));
                SnapshotTime = now;
                FromDatabase = true;
                DataSource = $"{description}（{cells.Count} 格、{devices.Count} 台，已写快照）";
            }
            catch (Exception ex)
            {
                DataSource = snapshot;
                Warnings.Add($"读 {description} 失败：{RcsDatabase.Explain(ex)}；用{snapshot}启动");
            }
        }

        private static readonly JsonSerializerOptions PrettyJson = new()
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private static DateTime? ReadSnapshotTime(string metaPath, string cellsPath)
        {
            try
            {
                if (File.Exists(metaPath) && JsonNode.Parse(File.ReadAllText(metaPath))?["time"] is JsonNode time
                    && DateTime.TryParse((string)time, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                {
                    return parsed;
                }
            }
            catch
            {
                // snapshot.json 坏了就退回文件时间
            }
            return File.Exists(cellsPath) ? File.GetLastWriteTime(cellsPath) : null;
        }

        private static void WriteIfChanged(string path, string text)
        {
            if (File.Exists(path) && File.ReadAllText(path) == text)
            {
                return;
            }
            File.WriteAllText(path, text, new System.Text.UTF8Encoding(false));
        }

        /// <summary>cells 查询结果 → cells.csv（列：cell,tier,bay,row,code,device）</summary>
        private static string CellsCsv(List<Dictionary<string, object>> rows)
        {
            var columns = CellMap.Header.Split(',');
            var text = new System.Text.StringBuilder(CellMap.Header).Append('\n');
            foreach (var row in rows)
            {
                foreach (var column in columns)
                {
                    if (!row.ContainsKey(column))
                    {
                        throw new InvalidDataException($"cells 查询结果缺列 {column}（要有 {CellMap.Header}）");
                    }
                }
                text.Append(string.Join(",", columns.Select(c => Convert.ToString(row[c], CultureInfo.InvariantCulture)?.Trim() ?? ""))).Append('\n');
            }
            return text.ToString();
        }

        /// <summary>devices 查询结果 → devices.json（列：id,source,type,driver,name,disabled,params；params 是 RCS 的 device_params 原文）</summary>
        private static string DevicesJson(List<Dictionary<string, object>> rows)
        {
            var array = new JsonArray();
            foreach (var row in rows)
            {
                if (!row.TryGetValue("id", out var id) || id == null)
                {
                    throw new InvalidDataException("devices 查询结果缺列 id");
                }
                var item = new JsonObject { ["id"] = Convert.ToInt32(id, CultureInfo.InvariantCulture) };
                foreach (var key in new[] { "source", "type", "name", "driver" })
                {
                    if (row.TryGetValue(key, out var value) && value != null)
                    {
                        item[key] = Convert.ToString(value, CultureInfo.InvariantCulture);
                    }
                }
                if (row.TryGetValue("disabled", out var disabled) && disabled != null)
                {
                    item["disabled"] = disabled is bool b ? b : Convert.ToInt64(disabled, CultureInfo.InvariantCulture) != 0;
                }
                string parameters = row.TryGetValue("params", out var p) ? Convert.ToString(p, CultureInfo.InvariantCulture) : null;
                JsonNode node = null;
                if (!string.IsNullOrWhiteSpace(parameters))
                {
                    try
                    {
                        node = JsonNode.Parse(parameters, documentOptions: JsonOptions);
                    }
                    catch (JsonException)
                    {
                        node = JsonValue.Create(parameters);   // 不是 JSON：原样留着，加载时当没有参数
                    }
                }
                item["params"] = node ?? new JsonObject();
                array.Add(item);
            }
            return array.ToJsonString(PrettyJson) + "\n";
        }

        private List<(int Id, string Type, JsonObject Params)> LoadDevices(string path)
        {
            var list = new List<(int, string, JsonObject)>();
            if (!File.Exists(path))
            {
                Errors.Add($"设备清单不存在：{path}");
                return list;
            }
            var array = JsonNode.Parse(File.ReadAllText(path), documentOptions: JsonOptions) as JsonArray
                        ?? throw new InvalidDataException($"{Path.GetFileName(path)} 应为 JSON 数组");
            foreach (var item in array.OfType<JsonObject>())
            {
                int id = (int?)item["id"] ?? 0;
                if (id == 0)
                {
                    Warnings.Add($"{Path.GetFileName(path)} 有一项没有 id，已跳过");
                    continue;
                }
                // yzc RCS 里停用的设备（wcs_device 的 devce_disable）不模拟
                if ((bool?)item["disabled"] == true)
                {
                    Warnings.Add($"设备 {id} 在 RCS 里已停用，不模拟");
                    continue;
                }
                list.Add((id, (string)item["type"] ?? "", item["params"] as JsonObject ?? new JsonObject()));
            }
            foreach (var dup in list.GroupBy(d => d.Item1).Where(g => g.Count() > 1))
            {
                Warnings.Add($"设备号 {dup.Key} 重复 {dup.Count()} 次");
            }
            return list;
        }

        /// <summary>appsettings.json 的 Connections 段：(Modbus|OpcUa, server 名) → 地址</summary>
        private Dictionary<(string Kind, string Server), string> LoadConnections(string folder, string relative)
        {
            var result = new Dictionary<(string, string), string>(new KindServerComparer());
            if (string.IsNullOrWhiteSpace(relative))
            {
                Warnings.Add("project.json 没有 rcsAppsettings，监听端点取不到");
                return result;
            }
            string path = Resolve(folder, relative);
            if (!File.Exists(path))
            {
                // yzc 输出目录里的 project.json 按相对路径找不到 RCS 源码：沿上级目录找同样的尾部路径（如 SXC_CQ/RCS.Presentation.Rest/appsettings.json）
                string tail = string.Join(Path.DirectorySeparatorChar, relative.Replace('\\', '/').Split('/').SkipWhile(p => p == ".." || p == "."));
                path = null;
                for (var dir = new DirectoryInfo(folder); dir != null && path == null; dir = dir.Parent)
                {
                    string candidate = Path.Combine(dir.FullName, tail);
                    if (File.Exists(candidate))
                    {
                        path = candidate;
                    }
                }
            }
            if (path == null)
            {
                Warnings.Add($"RCS 的 appsettings.json 找不到（{relative}），监听端点取不到");
                return result;
            }
            AppsettingsPath = path;
            var root = JsonNode.Parse(File.ReadAllText(path), documentOptions: JsonOptions);
            if (root?["Connections"] is not JsonObject sections)
            {
                Warnings.Add($"{path} 没有 Connections 段");
                return result;
            }
            foreach (var (kind, section) in sections)
            {
                if (section is JsonObject servers)
                {
                    foreach (var (server, address) in servers)
                    {
                        result[(kind, server)] = (string)address;
                    }
                }
            }
            return result;
        }

        private ProjectDevice Match((int Id, string Type, JsonObject Params) device, List<JsonObject> behaviors,
            Dictionary<(string, string), string> connections)
        {
            string connection = (string)device.Params["connection"] ?? "";
            string server = (string)device.Params["server"] ?? "";
            string behavior = null, protocol = null, spec = null;
            foreach (var rule in behaviors)
            {
                // yzc 行为匹配：match 里每一项都要满足（| 分隔可选值，* 通配），取第一条匹配的
                if (rule["match"] is JsonObject match && match.All(m => Like(m.Key switch
                    {
                        "connection" => connection,
                        "type" => device.Type,
                        _ => (string)device.Params[m.Key] ?? ""
                    }, (string)m.Value)))
                {
                    behavior = (string)rule["behavior"];
                    protocol = (string)rule["protocol"] ?? Protocol.ProtocolCatalog.DefaultFor(behavior);
                    spec = (string)rule["spec"];
                    if (spec != null && Behaviors.HandshakeSpec.Current.TryGetValue(spec, out var handshake))
                    {
                        protocol = handshake.Protocol;   // 握手型设备的字段表由行为配置指定
                    }
                    break;
                }
            }
            string endpoint = null;
            if (behavior != null && server.Length > 0)
            {
                // yzc 传输方式取字段表的 transport（modbus / opcua）；没有字段表（被动设备）按 OPC；字段表没加载时才按连接名猜
                var table = Protocol.ProtocolCatalog.Current?.Find(protocol);
                string kind = table != null ? (table.IsModbus ? "Modbus" : "OpcUa")
                    : protocol != null && Protocol.ProtocolCatalog.Current == null && connection.Contains("Modbus", StringComparison.OrdinalIgnoreCase) ? "Modbus" : "OpcUa";
                if (!connections.TryGetValue((kind, server), out endpoint) && AppsettingsPath != null)
                {
                    Warnings.Add($"设备 {device.Id}（{behavior}）的 server「{server}」在 appsettings 的 Connections:{kind} 里没有");
                }
            }
            return new ProjectDevice(device.Id, device.Type, connection, server, behavior, protocol, endpoint, device.Params, spec);
        }

        /// <summary>
        /// behaviors 每一条：行为类要认识；protocol 指的字段表要在 config/protocols 下、传输方式对、行为类要的字段都有
        /// （没写 protocol 用该行为类的缺省表）。不对就拒绝启动
        /// </summary>
        private void CheckBehaviors(List<JsonObject> behaviors)
        {
            var catalog = Protocol.ProtocolCatalog.Current;
            for (int i = 0; i < behaviors.Count; i++)
            {
                string behavior = (string)behaviors[i]["behavior"];
                string protocol = (string)behaviors[i]["protocol"];
                string where = $"behaviors 第 {i + 1} 条";
                if (!Protocol.ProtocolCatalog.BehaviorNames.Contains(behavior ?? "", StringComparer.OrdinalIgnoreCase))
                {
                    Errors.Add($"{where}：行为类「{behavior}」不认识（可用：{string.Join("、", Protocol.ProtocolCatalog.BehaviorNames)}）");
                    continue;
                }
                if (string.Equals(behavior, Protocol.ProtocolCatalog.HandshakeName, StringComparison.OrdinalIgnoreCase))
                {
                    // yzc 握手型：spec 指 config/behaviors 下的行为配置（加载时已按它的字段表校验过），字段表跟着它走
                    string spec = (string)behaviors[i]["spec"];
                    if (spec == null)
                    {
                        Errors.Add($"{where}：Handshake 要写 spec（config/behaviors 下的行为配置名）");
                    }
                    else if (catalog != null && !Behaviors.HandshakeSpec.Current.ContainsKey(spec))
                    {
                        Errors.Add($"{where}：行为配置「{spec}」不存在（config/behaviors 下没有 {spec}.json，或它没通过校验）");
                    }
                    else if (protocol != null && Behaviors.HandshakeSpec.Current.TryGetValue(spec, out var handshake) && !string.Equals(protocol, handshake.Protocol, StringComparison.OrdinalIgnoreCase))
                    {
                        Errors.Add($"{where}：Handshake 的字段表由行为配置「{spec}」指定（{handshake.Protocol}），这里不要另写 protocol");
                    }
                    continue;
                }
                if (catalog == null || string.Equals(behavior, Protocol.ProtocolCatalog.PassiveName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                protocol ??= Protocol.ProtocolCatalog.DefaultFor(behavior);
                // yzc 同一类设备换报文布局：加一份字段表、protocol 指过去即可；字段表缺行为类要的字段或传输方式不对，拒绝启动
                if (catalog.Find(protocol) is not { } table)
                {
                    Errors.Add($"{where}：字段表「{protocol}」不存在（{catalog.Folder} 下没有 {protocol}.json）");
                }
                else if (Protocol.ProtocolCatalog.Check(behavior, table) is string problem)
                {
                    Errors.Add($"{where}：字段表「{protocol}」不能给 {behavior} 用：{problem}");
                }
            }
        }

        private void LoadDocks(JsonArray docks)
        {
            foreach (var item in docks?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
            {
                var dock = new Dock((int?)item["hoist"] ?? 0, (int?)item["tier"] ?? 0, (string)item["side"] ?? "", (int?)item["conveyor"] ?? 0);
                Docks.Add(dock);
                if (!Devices.Any(d => d.Id == dock.Hoist && string.Equals(d.Type, "Elevator", StringComparison.OrdinalIgnoreCase)))
                {
                    Errors.Add($"docks：提升机 {dock.Hoist} 不在设备清单里");
                }
                if (!Devices.Any(d => d.Id == dock.Conveyor && string.Equals(d.Type, "Conveyor", StringComparison.OrdinalIgnoreCase)))
                {
                    Errors.Add($"docks：输送线 {dock.Conveyor} 不在设备清单里");
                }
                if (Map != null && !Map.Tiers.Contains(dock.Tier))
                {
                    Errors.Add($"docks：提升机 {dock.Hoist} 的第 {dock.Tier} 层不在地图上");
                }
            }
        }

        private void LoadStart(JsonObject start)
        {
            foreach (var (key, value) in start ?? new JsonObject())
            {
                if (!int.TryParse(key, out int device))
                {
                    Errors.Add($"start 的键 {key} 不是车号");
                    continue;
                }
                // yzc 车的初始位置：货位编码（01-03-13）或码值都行，不在图上拒绝启动
                string text = value?.ToString() ?? "";
                Cell cell = null;
                bool found = Map != null && (int.TryParse(text, out int code) ? Map.TryGetCell(code, 0, out cell) : Map.TryGetCell(text, out cell));
                if (!found)
                {
                    Errors.Add($"start：车 {device} 的初始位置 {text} 不在图上");
                    continue;
                }
                Start[device] = cell.Code;
                if (!Devices.Any(d => d.Id == device && d.Behavior != null))
                {
                    Warnings.Add($"start：车 {device} 不在设备清单里（或没有匹配的行为类）");
                }
            }
        }

        /// <summary>一行摘要，界面日志用</summary>
        public string Summary()
        {
            var simulated = Devices.Where(d => d.Behavior != null).GroupBy(d => d.Behavior).Select(g => $"{g.Key} {g.Count()}");
            return $"项目 {Name}：货位 {Map?.Cells.Count ?? 0} 格（{Map?.Tiers.Count ?? 0} 层），设备 {Devices.Count} 台，"
                   + $"模拟 {Devices.Count(d => d.Behavior != null)} 台（{string.Join("、", simulated)}），交互规则 {RuleSet.Rules.Count} 条";
        }

        private static string Resolve(string folder, string relative) => Path.GetFullPath(Path.Combine(folder, relative));

        /// <summary>value 是否匹配 pattern：| 分隔多个可选值，* 通配任意字符，不分大小写</summary>
        internal static bool Like(string value, string pattern)
        {
            if (pattern == null)
            {
                return false;
            }
            return pattern.Split('|').Any(p => Regex.IsMatch(value ?? "",
                "^" + Regex.Escape(p.Trim()).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase));
        }

        private sealed class KindServerComparer : IEqualityComparer<(string Kind, string Server)>
        {
            public bool Equals((string Kind, string Server) x, (string Kind, string Server) y) =>
                string.Equals(x.Kind, y.Kind, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Server, y.Server, StringComparison.OrdinalIgnoreCase);

            public int GetHashCode((string Kind, string Server) obj) =>
                HashCode.Combine(obj.Kind?.ToUpperInvariant(), obj.Server?.ToUpperInvariant());
        }
    }
}

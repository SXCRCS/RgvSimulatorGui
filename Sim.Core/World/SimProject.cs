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
        string Behavior, string Protocol, string Endpoint, JsonObject Params, string Spec = null, string NodeTemplate = null)
    {
        /// <summary>读节点名（按 <see cref="NodeTemplate"/> 拼）；没有读标签为 null</summary>
        public string ReadNode => Transport.OpcNodeName.Of(NodeTemplate, Server, (string)Params["readTag"]);

        /// <summary>写节点名；没有写标签（没有下行）为 null</summary>
        public string WriteNode => Transport.OpcNodeName.Of(NodeTemplate, Server, (string)Params["writeTag"]);
    }

    /// <summary>输送线 ⇄ 提升机对接（project.json 的 docks 手写，或按 docksFromParams 从提升机参数生成）</summary>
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
        public Interactions.SimWorld World { get; private set; }

        /// <summary>建交互层并挂到时钟上（clock = null：由调用方自己推进）。规则不跨项目，每个项目一个</summary>
        public Interactions.SimWorld OpenWorld(SimClock clock, Action<string> log)
        {
            World = new Interactions.SimWorld(Map, Docks, RuleSet, log) { Routes = Routes };
            clock?.Add(World.Engine.Advance);
            return World;
        }

        /// <summary>从时钟上摘下来；要先停掉这个项目的设备</summary>
        public void CloseWorld(SimClock clock)
        {
            if (World != null)
            {
                clock.Remove(World.Engine.Advance);
                World = null;
            }
        }

        public string FilePath { get; private set; }
        public string Name { get; private set; }
        public CellMap Map { get; private set; }
        public IReadOnlyList<ProjectDevice> Devices { get; private set; } = Array.Empty<ProjectDevice>();
        public string AppsettingsPath { get; private set; }
        public int OpcNamespace { get; private set; } = 3;
        /// <summary>OPC 节点名模板（project.json 的 opcua.nodeTemplate）；appsettings 的 Connections:OpcUaNode 按 server 覆盖它</summary>
        public string NodeTemplate { get; private set; } = Transport.OpcNodeName.Legacy;

        /// <summary>行为类名 → 参数（如 ZhishiRgv → { stepMs, workMs, busyHoldMs }）</summary>
        public Dictionary<string, JsonObject> Params { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>某个行为类的参数；没配返回 null</summary>
        public JsonObject ParamsOf(string behavior) => Params.TryGetValue(behavior, out var value) ? value : null;

        public Dictionary<int, int?> SharedCodes { get; } = new();

        /// <summary>RFID 读写器：appsettings 的 Connections:Rfid（名称 → 现场地址 IP:端口）</summary>
        public SortedDictionary<string, string> RfidReaders { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>引用某台 RFID 读写器的设备（设备参数 rfid = 名称，即入口输送线）</summary>
        public IEnumerable<int> RfidEntriesOf(string reader) =>
            Devices.Where(d => string.Equals(d.Params?["rfid"]?.ToString(), reader, StringComparison.OrdinalIgnoreCase)).Select(d => d.Id);
        public List<Dock> Docks { get; } = new();

        /// <summary>输送线实物线路（conveyorRoutes）；没配是空的，输送线按设备表的"下一节"走</summary>
        public ConveyorRoutes Routes { get; private set; } = ConveyorRoutes.Empty;

        /// <summary>线路里挨着提升机、不在提升机参数里的输送线所在层（docksFromParams.floorTier）；null = 不自动补</summary>
        private int? _floorTier;

        /// <summary>从库读到的 WCS 路径（database.routes），线路自检用；没读库是 null</summary>
        private List<(int Start, int End)> _rcsRoutes;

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
        /// <param name="readDatabase">一定读库，不管 database.refresh 和快照（命令行入口要真实库，不接受快照）</param>
        public static SimProject Load(string path, bool offline = false, bool readDatabase = false)
        {
            path = Path.GetFullPath(path);
            var project = new SimProject { FilePath = path };
            try
            {
                project.LoadCore(path, offline, readDatabase);
            }
            catch (Exception ex)
            {
                project.Errors.Add($"{Path.GetFileName(path)} 读不了：{ex.Message}");
            }
            return project;
        }

        /// <summary>
        /// 读 project.json。写了 "extends" 就以那份为底，本文件里的顶层项整项覆盖它（现场只差连接、说明的项目共用一份）。
        /// 里面的相对路径都按本项目自己的目录算，所以地图、设备快照仍是各用各的
        /// </summary>
        internal static JsonObject ReadConfig(string path, int depth = 0)
        {
            var root = JsonNode.Parse(File.ReadAllText(path), documentOptions: JsonOptions)?.AsObject()
                       ?? throw new InvalidDataException("不是 JSON 对象");
            if ((string)root["extends"] is not { Length: > 0 } parent)
            {
                return root;
            }
            if (depth >= 4)
            {
                throw new InvalidDataException("extends 层数太多，可能互相引用了");
            }
            var merged = ReadConfig(Resolve(Path.GetDirectoryName(path), parent), depth + 1);
            foreach (var (key, value) in root)
            {
                merged[key] = value?.DeepClone();
            }
            return merged;
        }

        private void LoadCore(string path, bool offline, bool readDatabase)
        {
            string folder = Path.GetDirectoryName(path);
            var root = ReadConfig(path);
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
            MergeFallbackEndpoints(connections, root["fallbackEndpoints"] as JsonObject);
            string cellsPath = Resolve(folder, (string)root["cells"] ?? "cells.csv");
            string devicesPath = Resolve(folder, (string)root["devices"] ?? "devices.json");
            ReadDatabase(root["database"] as JsonObject, folder, cellsPath, devicesPath, offline, readDatabase);

            // 设备清单 + 行为匹配 + 监听端点
            var devices = LoadDevices(devicesPath);
            var behaviors = (root["behaviors"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new List<JsonObject>();
            CheckBehaviors(behaviors);
            Devices = devices.Select(d => Match(d, behaviors, connections)).ToList();

            // yzc RFID 读写器不在设备表里：取 appsettings 的 Connections:Rfid（名称 → 现场地址），入口输送线参数 rfid 引用名称
            foreach (var ((kind, server), address) in connections)
            {
                if (string.Equals(kind, "Rfid", StringComparison.OrdinalIgnoreCase))
                {
                    RfidReaders[server] = address;
                }
            }

            // 货位地图（提升机车位缺层按 devices.json 里的提升机查）
            var hoists = Devices.Where(d => string.Equals(d.Type, "Elevator", StringComparison.OrdinalIgnoreCase)).Select(d => d.Id).ToList();
            Map = CellMap.Load(cellsPath, SharedCodes, hoists, Errors);

            LoadDocks(root["docks"] as JsonArray);
            DocksFromParams(root["docksFromParams"] as JsonObject);
            LoadRoutes(root["conveyorRoutes"] as JsonArray);
            LoadStart(root["start"] as JsonObject);
        }

        /// <summary>
        /// project.json 的 database 段（cells、devices 两条 select）：从 RCS 库读，读成功写快照（cells.csv / devices.json 同格式 + snapshot.json 记时间）；
        /// 连不上、或 --offline 时用快照。没有 database 段就只用 cells / devices 文件。
        /// database.refresh：always（缺省，每次加载读库）、missing（快照存在就不连库，缺失时才读一次）、never（从不读库）。
        /// </summary>
        private void ReadDatabase(JsonObject database, string folder, string cellsPath, string devicesPath, bool offline, bool readDatabase)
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
            string refresh = ((string)database["refresh"])?.Trim();
            bool always = string.IsNullOrWhiteSpace(refresh) || string.Equals(refresh, "always", StringComparison.OrdinalIgnoreCase);
            bool missing = string.Equals(refresh, "missing", StringComparison.OrdinalIgnoreCase);
            bool never = string.Equals(refresh, "never", StringComparison.OrdinalIgnoreCase);
            if (!always && !missing && !never)
            {
                Errors.Add("project.json 的 database.refresh 只能是 always、missing 或 never");
                return;
            }
            bool hasSnapshot = File.Exists(cellsPath) && File.Exists(devicesPath);
            if (!readDatabase && (never || (missing && hasSnapshot)))
            {
                DataSource = snapshot + (never ? "，配置不读库" : "，快照优先");
                return;
            }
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
                ReadRcsRoutes(db, (string)database["routes"]);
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
                        // 模拟车主动连接 RCS 的 Tcp:Server，忽略反向连接的 Tcp:Client。
                        // 保留旧版 Tcp:{名字} 写法，同名时优先用显式监听地址。
                        if (kind.Equals("Tcp", StringComparison.OrdinalIgnoreCase) &&
                            server.Equals("Server", StringComparison.OrdinalIgnoreCase) &&
                            address is JsonObject listeners)
                        {
                            foreach (var (name, listener) in listeners)
                            {
                                if (listener is JsonValue item && item.TryGetValue(out string endpoint))
                                    result[(kind, name)] = endpoint;
                            }
                        }
                        if (address is JsonValue value && value.TryGetValue(out string text))
                        {
                            result.TryAdd((kind, server), text);
                        }
                    }
                }
            }
            return result;
        }

        /// <summary>project.json 可选的 fallbackEndpoints（与 appsettings 的 Connections 同结构）：仅当 appsettings 未配置该 server 时兜底</summary>
        private void MergeFallbackEndpoints(Dictionary<(string Kind, string Server), string> connections, JsonObject fallback)
        {
            if (fallback == null)
            {
                return;
            }
            foreach (var (kind, section) in fallback)
            {
                if (section is not JsonObject servers)
                {
                    continue;
                }
                foreach (var (server, address) in servers)
                {
                    if (address is JsonValue value && value.TryGetValue(out string text) && !string.IsNullOrWhiteSpace(text))
                    {
                        if (connections.TryAdd((kind, server), text))
                        {
                            Warnings.Add($"appsettings 未启用 Connections:{kind}:{server}，已按 project.json 的 fallbackEndpoints 兜底为 {text}");
                        }
                    }
                }
            }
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
                string kind = table != null ? (table.IsModbus ? "Modbus" : table.IsTcp ? "Tcp" : "OpcUa")
                    : protocol != null && Protocol.ProtocolCatalog.Current == null && connection.Contains("Modbus", StringComparison.OrdinalIgnoreCase) ? "Modbus" : "OpcUa";
                if (!connections.TryGetValue((kind, server), out endpoint) && AppsettingsPath != null)
                {
                    Warnings.Add($"设备 {device.Id}（{behavior}）的 server「{server}」在 appsettings 的 Connections:{kind} 里没有");
                }
            }
            return new ProjectDevice(device.Id, device.Type, connection, server, behavior, protocol, endpoint, device.Params, spec, NodeTemplateOf(server, connections));
        }

        /// <summary>
        /// 这个 server 上的 OPC 节点名模板：appsettings 配了 Connections:OpcUaNode:{server}（如 ns=3;s="{tag}"）就按它，
        /// 否则用 project.json 的 opcua.nodeTemplate。ns 和本项目的 namespaceIndex 不一致时提示一次（模拟器只开 ns=3）
        /// </summary>
        private string NodeTemplateOf(string server, Dictionary<(string, string), string> connections)
        {
            if (string.IsNullOrEmpty(server) || !connections.TryGetValue(("OpcUaNode", server), out var nodeId))
            {
                return NodeTemplate;
            }
            var (ns, template) = Transport.OpcNodeName.Split(nodeId);
            if (ns is int index && index != OpcNamespace)
            {
                string warning = $"appsettings 的 Connections:OpcUaNode:{server} 是 ns={index}，模拟器只开 ns={OpcNamespace}，RCS 会订阅不到";
                if (!Warnings.Contains(warning))
                {
                    Warnings.Add(warning);
                }
            }
            return template;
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

        /// <summary>
        /// docksFromParams：{ "prefix": "conveyor", "side": "rack" } —— 提升机参数里"前缀N = 输送线号"就是第 N 层的对接口
        /// （合肥 conveyor1..5）。docks 里手写过的输送线不重复生成。
        /// </summary>
        private void DocksFromParams(JsonObject config)
        {
            if (config == null)
            {
                return;
            }
            string prefix = (string)config["prefix"] ?? "conveyor";
            string side = (string)config["side"] ?? "rack";
            // 线路里挨着提升机、又不在参数里的输送线在第几层（合肥：出库都下到一层、入库都从一层上，所以是 1）；写 null 关掉
            _floorTier = config.ContainsKey("floorTier") ? (int?)config["floorTier"] : 1;
            foreach (var hoist in Devices.Where(d => string.Equals(d.Type, "Elevator", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var (key, value) in hoist.Params)
                {
                    if (!key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !int.TryParse(key[prefix.Length..], out int tier))
                    {
                        continue;
                    }
                    if (!int.TryParse(value?.ToString(), out int conveyor) || conveyor <= 0)
                    {
                        Warnings.Add($"docksFromParams：提升机 {hoist.Id} 的 {key}「{value}」不是设备号，跳过");
                        continue;
                    }
                    if (Docks.Any(d => d.Conveyor == conveyor))
                    {
                        continue;
                    }
                    if (!Devices.Any(d => d.Id == conveyor && string.Equals(d.Type, "Conveyor", StringComparison.OrdinalIgnoreCase)))
                    {
                        Warnings.Add($"docksFromParams：提升机 {hoist.Id} 的 {key} = {conveyor} 不在设备清单的输送线里，跳过");
                        continue;
                    }
                    if (Map != null && !Map.Tiers.Contains(tier))
                    {
                        Warnings.Add($"docksFromParams：提升机 {hoist.Id} 的第 {tier} 层不在地图上，跳过 {conveyor}");
                        continue;
                    }
                    Docks.Add(new Dock(hoist.Id, tier, side, conveyor));
                }
                // yzc 重庆：提升机参数 cargoPorts 里 entry=true 的口是底层进出口（{"22010": {"entry": true, "layer": 1, ...}}），按 floor 侧对接
                if (hoist.Params["cargoPorts"] is JsonObject ports)
                {
                    foreach (var (key, value) in ports)
                    {
                        if (value is not JsonObject port || port["entry"] is not JsonValue entry || !entry.TryGetValue(out bool isEntry) || !isEntry)
                        {
                            continue;
                        }
                        if (!int.TryParse(key, out int conveyor) || Docks.Any(d => d.Conveyor == conveyor))
                        {
                            continue;
                        }
                        int tier = port["layer"] is JsonValue layer && layer.TryGetValue(out int l) ? l : 1;
                        if (!Devices.Any(d => d.Id == conveyor && string.Equals(d.Type, "Conveyor", StringComparison.OrdinalIgnoreCase)))
                        {
                            Warnings.Add($"docksFromParams：提升机 {hoist.Id} 的 cargoPorts 入口 {conveyor} 不在设备清单的输送线里，跳过");
                            continue;
                        }
                        if (Map != null && !Map.Tiers.Contains(tier))
                        {
                            Warnings.Add($"docksFromParams：提升机 {hoist.Id} 的第 {tier} 层不在地图上，跳过入口 {conveyor}");
                            continue;
                        }
                        Docks.Add(new Dock(hoist.Id, tier, "floor", conveyor));
                    }
                }
            }
        }

        /// <summary>
        /// conveyorRoutes：解析线路；设备要在清单里（输送线或提升机）；提升机前后两台都要是它的对接口（层从对接关系来）。
        /// 读了库就拿 WCS 的路径逐条自检，走不通的列为提示。
        /// </summary>
        private void LoadRoutes(JsonArray node)
        {
            if (node == null)
            {
                return;
            }
            Routes = ConveyorRoutes.Parse(node, Errors);
            bool IsType(int id, string type) => Devices.Any(d => d.Id == id && string.Equals(d.Type, type, StringComparison.OrdinalIgnoreCase));
            foreach (int id in Routes.Devices)
            {
                if (!IsType(id, "Conveyor") && !IsType(id, "Elevator"))
                {
                    Errors.Add($"conveyorRoutes：设备 {id} 不在设备清单的输送线 / 提升机里");
                }
            }
            foreach (int hoist in Routes.Devices.Where(id => IsType(id, "Elevator")))
            {
                foreach (var (before, after) in Routes.Neighbors(hoist))
                {
                    if (before == 0 || after == 0)
                    {
                        Errors.Add($"conveyorRoutes：提升机 {hoist} 不能在线路的头尾（要有进货、出货的输送线）");
                        continue;
                    }
                    foreach (int conveyor in new[] { before, after })
                    {
                        if (Docks.Any(d => d.Hoist == hoist && d.Conveyor == conveyor))
                        {
                            continue;
                        }
                        // yzc 不在提升机参数里的那一头：按 docksFromParams.floorTier（缺省 1 层）对接
                        if (_floorTier is int floor && IsType(conveyor, "Conveyor"))
                        {
                            Docks.Add(new Dock(hoist, floor, "floor", conveyor));
                            continue;
                        }
                        Errors.Add($"conveyorRoutes：{conveyor} 不是提升机 {hoist} 的对接口（提升机参数 conveyorN / docks 里没有），不知道在第几层");
                    }
                }
            }
            if (Routes.IsEmpty)
            {
                return;
            }
            if (_rcsRoutes == null)
            {
                Warnings.Add("线路自检：没从库读到 WCS 路径（没连库，或 database 段没写 routes），跳过");
                return;
            }
            // yzc 线路自检：WCS 路径两头都是输送线的，在实物线路上要走得通
            var checkable = _rcsRoutes.Where(r => IsType(r.Start, "Conveyor") && IsType(r.End, "Conveyor")).Distinct().ToList();
            var broken = checkable.Where(r => !Routes.Connected(r.Start, r.End)).ToList();
            Warnings.Add($"线路自检：WCS 输送线路径 {checkable.Count} 条，线路表走得通 {checkable.Count - broken.Count} 条" +
                         (broken.Count > 0 ? $"，走不通 {broken.Count} 条（见下）" : ""));
            foreach (var (start, end) in broken)
            {
                Warnings.Add($"线路自检：{start} → {end} 在 conveyorRoutes 里走不通" +
                             (Routes.Contains(start) ? "" : $"（{start} 不在任何线路里）"));
            }
        }

        /// <summary>database.routes：WCS 路径（两列 start、dst），只读</summary>
        private void ReadRcsRoutes(RcsDatabase db, string sql)
        {
            if (string.IsNullOrWhiteSpace(sql))
            {
                return;
            }
            try
            {
                _rcsRoutes = db.Select(sql)
                    .Where(r => r.ContainsKey("start") && r.ContainsKey("dst"))
                    .Select(r => (Start: ToInt(r["start"]), End: ToInt(r["dst"])))
                    .Where(r => r.Start > 0 && r.End > 0)
                    .ToList();
            }
            catch (Exception ex)
            {
                Warnings.Add($"线路自检：读 WCS 路径失败：{RcsDatabase.Explain(ex)}");
            }

            static int ToInt(object value) => int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim().TrimEnd('*'), out int id) ? id : 0;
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

        /// <summary>输送线口和提升机的对接关系</summary>
        public string DescribeDocks() => string.Join("；", Docks.GroupBy(d => d.Hoist)
            .Select(g => $"{g.Key}：" + string.Join("、", g.Select(d => $"{d.Tier}层{d.Side} {d.Conveyor}"))));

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

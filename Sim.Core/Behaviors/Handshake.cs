using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kean.Tools.RgvSimulatorGui.Behaviors
{
    /// <summary>
    /// 通用握手型设备的配置（config/behaviors/{name}.json）：不写代码，用配置描述“收到什么命令 → 按步骤改反馈字段”。
    /// 适合 PLC 那种“下达 → 运行中 → 完成 → WCS 应答 → 空闲”的设备（合肥 OPC 提升机是第一个例子）。
    /// <code>
    /// {
    ///   "name": "hefei-elevator", "kind": "hoist", "protocol": "hefei-elevator-10b",
    ///   "params":   { "layerMs": 1500 },                   // 步骤里按名字引用；project.json 的 params.{行为名} 可覆盖
    ///   "init":     { "state": 0, "layer": 1 },            // 反馈字段 / 变量的初值
    ///   "editable": ["state", "hasCargo"],                  // 字段表页可手改的反馈字段（缺省全部）
    ///   "commands": [                                      // 每次收到命令，取第一条 when 成立的
    ///     { "name": "应答", "when": "cmd.header == 2 &amp;&amp; state == 2", "anytime": true,
    ///       "steps": [ { "set": { "state": 0, "instruction": 0 } } ] }
    ///   ]
    /// }
    /// </code>
    /// 步骤（按顺序执行，可带 "if": 条件，不成立就跳过这一步）：
    /// set {字段: 表达式}；let {变量: 表达式}；wait 毫秒或表达式；move { field, to, stepMs, also: [...] } 每 stepMs 走 1 并同步 also 里的字段；
    /// event 名字（发给交互层）；stop true（结束这条命令）。
    /// 表达式同交互规则（第 7.2 节）：cmd.字段 是命令，裸名字是反馈字段 / 变量 / 参数，device.参数名 是设备清单的 params；
    /// 函数：keyIndex('前缀', 值)（设备参数里“前缀N = 值”的 N）、abs、add、sub、mul、min、max。
    /// 命令规则：anytime = 执行中也受理；abort = 先打断正在执行的；没有 anytime 时执行中收到命令忽略。
    /// <para>interaction（可选，kind = hoist 时用）：让设备参与交互层——输送线叫层（call）、接货 / 送货（transfer），
    /// 用于 PLC 自己联动的过提升机（WCS 只给输送线下指令，不给提升机下）。写明各标准状态对应的反馈字段：</para>
    /// <code>
    /// "interaction": { "layer": "layer", "also": ["positionlayer"], "atLayer": "atLayer", "hasCargo": "hasCargo",
    ///                  "state": "state", "idle": 0, "busy": 1, "faultFrom": 30, "layerMs": "layerMs", "dockMs": "workMs" }
    /// </code>
    /// </summary>
    internal sealed class HandshakeSpec
    {
        /// <summary>interaction 段：交互层标准状态 ↔ 反馈字段；layerMs / dockMs 是参数名或毫秒数</summary>
        internal sealed record Interaction(string Layer, IReadOnlyList<string> Also, string AtLayer, string HasCargo, string State,
            long Idle, long Busy, long FaultFrom, object LayerMs, object DockMs);

        public Interaction Interact { get; private set; }

        private static readonly JsonDocumentOptions JsonOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

        /// <summary>步骤表达式里能用的函数</summary>
        public static readonly string[] Functions = { "keyIndex", "abs", "add", "sub", "mul", "min", "max" };

        public string Name { get; private set; }
        public DeviceKind Kind { get; private set; } = DeviceKind.Passive;
        public string Protocol { get; private set; }
        public string File { get; private set; }

        /// <summary>Modbus 时写入覆盖哪个命令字段才算新命令（OPC 每次写都算）</summary>
        public string Trigger { get; private set; }

        public Dictionary<string, object> Params { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Expr> Init { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Editable { get; private set; }
        public List<CommandRule> Commands { get; } = new();

        internal sealed record CommandRule(string Name, Expr When, bool Anytime, bool Abort, IReadOnlyList<Step> Steps);

        internal sealed class Step
        {
            public Expr If;
            public List<(string Name, Expr Value)> Set;
            public List<(string Name, Expr Value)> Let;
            public Expr Wait;
            public string MoveField;
            public Expr MoveTo, MoveStepMs;
            public List<string> MoveAlso;
            public string Event;
            public bool Stop;
        }

        /// <summary>启动时加载的全部（名字 → 配置）</summary>
        public static Dictionary<string, HandshakeSpec> Current { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public static string DefaultFolder => Path.Combine(AppContext.BaseDirectory, "config", "behaviors");

        /// <summary>加载目录下全部配置并按字段表校验（字段名、表达式、命令字段）；错误收齐一起返回，有错拒绝启动</summary>
        public static Dictionary<string, HandshakeSpec> Load(string folder, ProtocolCatalog catalog, List<string> errors)
        {
            var result = new Dictionary<string, HandshakeSpec>(StringComparer.OrdinalIgnoreCase);
            if (!Directory.Exists(folder))
            {
                return result;
            }
            foreach (var path in Directory.GetFiles(folder, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var problems = new List<string>();
                var spec = Parse(path, catalog, problems);
                errors.AddRange(problems.Select(p => $"{Path.GetFileName(path)}：{p}"));
                if (problems.Count == 0)
                {
                    result[spec.Name] = spec;
                }
            }
            return result;
        }

        internal static HandshakeSpec Parse(string path, ProtocolCatalog catalog, List<string> errors)
        {
            var spec = new HandshakeSpec { File = path };
            JsonObject root;
            try
            {
                root = JsonNode.Parse(System.IO.File.ReadAllText(path), documentOptions: JsonOptions) as JsonObject
                       ?? throw new InvalidDataException("根节点应为对象");
            }
            catch (Exception ex)
            {
                errors.Add($"读不了：{ex.Message}");
                return spec;
            }
            spec.Name = (string)root["name"] ?? Path.GetFileNameWithoutExtension(path);
            if (!string.Equals(spec.Name, Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"name 是【{spec.Name}】，应与文件名一致");
            }
            string kind = (string)root["kind"] ?? "passive";
            if (!Enum.TryParse(kind, true, out DeviceKind parsedKind))
            {
                errors.Add($"kind「{kind}」不认识（car / hoist / conveyor / passive）");
            }
            spec.Kind = parsedKind;
            spec.Protocol = (string)root["protocol"];
            spec.Trigger = (string)root["trigger"];
            var table = catalog?.Find(spec.Protocol);
            if (table == null)
            {
                errors.Add($"protocol「{spec.Protocol}」在字段表目录里没有");
            }
            else if (table.IsModbus && spec.Trigger == null)
            {
                errors.Add("Modbus 字段表要写 trigger（写入覆盖哪个命令字段才算新命令）");
            }
            else if (spec.Trigger != null && table.Command.Find(spec.Trigger) == null)
            {
                errors.Add($"trigger「{spec.Trigger}」不在命令区");
            }

            foreach (var (name, value) in root["params"] as JsonObject ?? new JsonObject())
            {
                spec.Params[name] = Value(value);
            }
            var variables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in table?.Feedback.Fields ?? Enumerable.Empty<ProtocolField>())
            {
                variables.Add(field.Key);
            }
            foreach (var (name, value) in root["init"] as JsonObject ?? new JsonObject())
            {
                spec.Init[name] = ParseExpr(value, $"init.{name}", errors);
                variables.Add(name);
            }
            if (root["interaction"] is JsonObject interaction)
            {
                spec.Interact = ParseInteraction(interaction, spec, variables, errors);
            }
            spec.Editable = (root["editable"] as JsonArray)?.Select(n => (string)n).ToList();
            foreach (var name in spec.Editable ?? new List<string>())
            {
                if (table != null && table.Feedback.Find(name) == null)
                {
                    errors.Add($"editable 里的「{name}」不是反馈字段");
                }
            }

            var commands = root["commands"] as JsonArray;
            if (commands == null || commands.Count == 0)
            {
                errors.Add("没有 commands");
            }
            int index = 0;
            foreach (var item in commands?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
            {
                index++;
                string where = $"commands 第 {index} 条";
                string name = (string)item["name"] ?? where;
                var when = ParseExpr(item["when"], $"{where}.when", errors);
                var steps = new List<Step>();
                foreach (var stepNode in (item["steps"] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
                {
                    steps.Add(ParseStep(stepNode, $"{where}（{name}）第 {steps.Count + 1} 步", variables, errors));
                }
                spec.Commands.Add(new CommandRule(name, when, (bool?)item["anytime"] ?? false, (bool?)item["abort"] ?? false, steps));
            }

            // yzc 加载时校验：表达式里 cmd.xxx 要在命令区，裸名字要是反馈字段 / init 里的变量 / let 的变量 / 参数
            if (table != null)
            {
                foreach (var expr in spec.AllExpressions())
                {
                    foreach (var member in expr.Walk().OfType<MemberRef>().Where(m => m.Target is RootRef { Name: "cmd" }))
                    {
                        if (table.Command.Find(member.Name) == null)
                        {
                            errors.Add($"「{expr.Text}」里的 cmd.{member.Name} 不在命令区");
                        }
                    }
                    foreach (var call in expr.Walk().OfType<FunctionCall>().Where(c => !Functions.Contains(c.Name)))
                    {
                        errors.Add($"「{expr.Text}」里的函数 {call.Name} 不认识（可用：{string.Join("、", Functions)}）");
                    }
                    foreach (var root2 in expr.Walk().OfType<RootRef>().Where(r => r.Name is not ("cmd" or "device")))
                    {
                        if (!variables.Contains(root2.Name) && !spec.Params.ContainsKey(root2.Name))
                        {
                            errors.Add($"「{expr.Text}」里的 {root2.Name} 不是反馈字段、变量或参数");
                        }
                    }
                }
            }
            return spec;
        }

        private static Interaction ParseInteraction(JsonObject node, HandshakeSpec spec, HashSet<string> variables, List<string> errors)
        {
            if (spec.Kind != DeviceKind.Hoist)
            {
                errors.Add("interaction 目前只给 kind = hoist 用");
            }
            string Field(string key, string fallback)
            {
                string name = (string)node[key] ?? fallback;
                if (!variables.Contains(name))
                {
                    errors.Add($"interaction.{key}「{name}」不是反馈字段，也没在 init 里声明");
                }
                return name;
            }
            object Ms(string key, object fallback)
            {
                var value = node[key] is JsonNode n ? Value(n) : fallback;
                if (value is string name && !spec.Params.ContainsKey(name))
                {
                    errors.Add($"interaction.{key}「{name}」不是 params 里的参数");
                }
                return value;
            }
            var also = (node["also"] as JsonArray)?.Select(n => (string)n).ToList() ?? new List<string>();
            foreach (var name in also.Where(n => !variables.Contains(n ?? "")))
            {
                errors.Add($"interaction.also 里的「{name}」不是反馈字段，也没在 init 里声明");
            }
            return new Interaction(
                Field("layer", "layer"), also, Field("atLayer", "atLayer"), Field("hasCargo", "hasCargo"), Field("state", "state"),
                (long?)node["idle"] ?? 0, (long?)node["busy"] ?? 1, (long?)node["faultFrom"] ?? 30,
                Ms("layerMs", 1500L), Ms("dockMs", 0L));
        }

        private static Step ParseStep(JsonObject node, string where, HashSet<string> variables, List<string> errors)
        {
            var step = new Step();
            if (node.ContainsKey("if"))
            {
                step.If = ParseExpr(node["if"], $"{where}.if", errors);
            }
            if (node["set"] is JsonObject set)
            {
                step.Set = set.Select(p => (p.Key, ParseExpr(p.Value, $"{where}.set.{p.Key}", errors))).ToList();
                foreach (var name in set.Select(p => p.Key).Where(n => !variables.Contains(n)))
                {
                    errors.Add($"{where}：set 的「{name}」不是反馈字段，也没在 init 里声明");
                }
            }
            if (node["let"] is JsonObject let)
            {
                step.Let = let.Select(p => (p.Key, ParseExpr(p.Value, $"{where}.let.{p.Key}", errors))).ToList();
                foreach (var name in let.Select(p => p.Key))
                {
                    variables.Add(name);
                }
            }
            if (node.ContainsKey("wait"))
            {
                step.Wait = ParseExpr(node["wait"], $"{where}.wait", errors);
            }
            if (node["move"] is JsonObject move)
            {
                step.MoveField = (string)move["field"];
                step.MoveTo = ParseExpr(move["to"], $"{where}.move.to", errors);
                step.MoveStepMs = ParseExpr(move["stepMs"], $"{where}.move.stepMs", errors);
                step.MoveAlso = (move["also"] as JsonArray)?.Select(n => (string)n).ToList() ?? new List<string>();
                foreach (var name in step.MoveAlso.Prepend(step.MoveField).Where(n => n == null || !variables.Contains(n)))
                {
                    errors.Add($"{where}：move 的字段「{name}」不是反馈字段，也没在 init 里声明");
                }
            }
            step.Event = (string)node["event"];
            step.Stop = (bool?)node["stop"] ?? false;
            if (step.Set == null && step.Let == null && step.Wait == null && step.MoveField == null && step.Event == null && !step.Stop)
            {
                errors.Add($"{where}：没有 set / let / wait / move / event / stop");
            }
            return step;
        }

        private IEnumerable<Expr> AllExpressions()
        {
            foreach (var expr in Init.Values)
            {
                yield return expr;
            }
            foreach (var rule in Commands)
            {
                yield return rule.When;
                foreach (var step in rule.Steps)
                {
                    foreach (var expr in new[] { step.If, step.Wait, step.MoveTo, step.MoveStepMs }
                                 .Concat(step.Set?.Select(s => s.Value) ?? Enumerable.Empty<Expr>())
                                 .Concat(step.Let?.Select(s => s.Value) ?? Enumerable.Empty<Expr>()))
                    {
                        if (expr != null)
                        {
                            yield return expr;
                        }
                    }
                }
            }
        }

        /// <summary>数字 / 布尔是常量；字符串是表达式（要文字写 'abc'）</summary>
        private static Expr ParseExpr(JsonNode node, string where, List<string> errors)
        {
            if (node is JsonValue value && !value.TryGetValue(out string _))
            {
                return new Literal(Value(node)) { Text = node.ToJsonString() };
            }
            string text = (string)node;
            if (string.IsNullOrWhiteSpace(text))
            {
                errors.Add($"{where} 是空的");
                return new Literal(null);
            }
            try
            {
                var expr = Expr.Parse(text);
                expr.Text ??= text;
                return expr;
            }
            catch (Exception ex)
            {
                errors.Add($"{where}「{text}」：{ex.Message}");
                return new Literal(null);
            }
        }

        private static object Value(JsonNode node) => node switch
        {
            null => null,
            JsonValue v when v.TryGetValue(out bool b) => b ? 1L : 0L,
            JsonValue v when v.TryGetValue(out long l) => l,
            JsonValue v when v.TryGetValue(out double d) => d,
            JsonValue v when v.TryGetValue(out string s) => s,
            _ => node.ToJsonString()
        };
    }

    /// <summary>
    /// 通用握手型设备（行为类名 Handshake）：按 <see cref="HandshakeSpec"/> 运行。状态全在变量表里，反馈字段同名的变量编进反馈帧。
    /// </summary>
    internal sealed class Handshake : IDeviceBehavior, IFieldEditable, IExprContext, ICargoHolder, IOperationStatus
    {
        private readonly Dictionary<string, object> _vars = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, object> _params;
        private readonly ProtocolTable _table;
        private readonly JsonObject _deviceParams;
        private readonly Action<string> _log;
        private Fields _command = new();
        private HandshakeSpec.CommandRule _running;
        private int _step;
        private double _waitMs = -1;

        public Handshake(int deviceId, HandshakeSpec spec, ProtocolTable table, JsonObject deviceParams, JsonObject overrides, Action<string> log)
        {
            DeviceId = deviceId;
            Spec = spec;
            _table = table;
            _deviceParams = deviceParams ?? new JsonObject();
            _log = log ?? (_ => { });
            _params = new Dictionary<string, object>(spec.Params, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in overrides ?? new JsonObject())
            {
                _params[name] = value is JsonValue v && v.TryGetValue(out long l) ? l : value?.ToString();
            }
            foreach (var field in table.Feedback.Fields)
            {
                _vars[field.Key] = 0L;
            }
            foreach (var (name, expr) in spec.Init)
            {
                _vars[name] = Norm(expr.Eval(this));
            }
            _editable = spec.Editable ?? table.Feedback.Fields.Select(f => f.Key).ToList();
        }

        private readonly List<string> _editable;

        public int DeviceId { get; }

        public HandshakeSpec Spec { get; }

        public DeviceKind Kind => Spec.Kind;

        public event Action<string, object> Raised;

        /// <summary>正在执行的命令（界面显示）；null = 空闲</summary>
        public string Running => _running == null ? null : $"{_running.Name} 第 {_step + 1}/{_running.Steps.Count} 步";

        // ===== IDeviceBehavior =====

        public void OnWrite(Fields command)
        {
            _command = command;
            var rule = Spec.Commands.FirstOrDefault(r => Expr.Truthy(r.When.Eval(this)));
            if (rule == null)
            {
                _log($"[设备{DeviceId}] 收到命令 {Describe(command)}，没有匹配的命令规则，忽略");
                return;
            }
            if (_running != null && !rule.Anytime)
            {
                _log($"[设备{DeviceId}] 正在执行「{_running.Name}」，收到「{rule.Name}」忽略");
                return;
            }
            if (_running != null && rule.Abort)
            {
                _log($"[设备{DeviceId}] 「{rule.Name}」打断正在执行的「{_running.Name}」");
                _running = null;
            }
            if (_running != null)
            {
                // anytime 但不打断：插队执行这条的立即步骤（不能有等待）
                RunImmediate(rule);
                return;
            }
            _log($"[设备{DeviceId}] 收到「{rule.Name}」：{Describe(command)}");
            _running = rule;
            _step = 0;
            _waitMs = -1;
            Advance(0);
        }

        public void Tick(TimeSpan elapsed)
        {
            Advance(elapsed.TotalMilliseconds);
            AdvanceCall(elapsed.TotalMilliseconds);
        }

        public void Fill(Fields feedback)
        {
            foreach (var field in _table.Feedback.Fields)
            {
                if (_vars.TryGetValue(field.Key, out var value) && value != null)
                {
                    feedback[field.Key] = field.IsBit ? Expr.Truthy(value) : value is double d ? d : (object)Convert.ToInt64(value);
                }
            }
        }

        public Fields FeedbackFields()
        {
            var fields = new Fields();
            Fill(fields);
            return fields;
        }

        public object Get(string name)
        {
            var it = Spec.Interact;
            if (it != null)
            {
                switch (name)
                {
                    case "ready": return _running == null && !_held && !_calling && Num(it.State) == it.Idle;
                    case "busy": return _calling;
                    case "hasCargo": return Num(it.HasCargo) != 0;
                    case "hasCar": return _hasCar;
                    case "cargo": return PeekCargo();
                    case "fault": return Num(it.State) >= it.FaultFrom;
                    case "layer": return (long)Num(it.Layer);
                }
            }
            return _vars.TryGetValue(name, out var value) ? value : null;
        }

        public void Invoke(string operation, params object[] args)
        {
            switch (operation)
            {
                // 交互层的操作：set(字段, 值)
                case "set" when args.Length == 2 && args[0] is string name:
                    if (Spec.Interact != null && name == "hasCar")
                    {
                        _hasCar = Expr.Truthy(args[1]);
                    }
                    else
                    {
                        _vars[Spec.Interact != null && name == "hasCargo" ? Spec.Interact.HasCargo : name] = Norm(args[1]);
                    }
                    break;
                case "setHasCar" when args.Length == 1:
                    _hasCar = Expr.Truthy(args[0]);
                    break;
                case "call":
                    Call(args.Length > 0 ? Expr.ToNumber(args[0]) : null);
                    break;
                case "release":
                    ReleaseHold();
                    break;
            }
        }

        // ===== 交互层：输送线叫层、接货 / 送货（spec 有 interaction 段时）=====

        private bool _held;                      // 被输送线占用（叫层到送完货）：上报 busy，不接 WCS 命令
        private bool _calling;                   // 在升降
        private long _callTarget;
        private double _callMs;
        private double _dockLeftMs;              // 到层后的对接时间
        private bool _hasCar;
        private Cargo _cargo;

        private double Num(string field) => Expr.ToNumber(_vars.TryGetValue(field, out var v) ? v : null) ?? 0;

        private double Ms(object value) => World.SimClock.Scale((int)(Expr.ToNumber(value is string name ? Root(name) : value) ?? 0));

        private void Call(double? layer)
        {
            var it = Spec.Interact ?? throw new ArgumentException($"设备{DeviceId} 的行为配置「{Spec.Name}」没有 interaction 段，不能被输送线叫层");
            if (layer is not double target || target < 1)
            {
                throw new ArgumentException($"提升机{DeviceId} 叫层：层号「{layer}」不对");
            }
            if (!_held)
            {
                _held = true;
                _vars[it.State] = it.Busy;       // yzc 占用期间上报运行：WCS 看到忙就不会派车 / 下命令
                _log($"[设备{DeviceId}] 输送线占用提升机（过提升机），上报运行");
            }
            _callTarget = (long)target;
            if ((long)Num(it.Layer) == _callTarget)
            {
                _calling = false;
                _dockLeftMs = Ms(it.DockMs);
                return;
            }
            _calling = true;
            _callMs = 0;
            _vars[it.AtLayer] = 0L;
            _log($"[设备{DeviceId}] 输送线叫层：{(long)Num(it.Layer)} 层 → {_callTarget} 层");
        }

        private void AdvanceCall(double elapsedMs)
        {
            var it = Spec.Interact;
            if (it == null)
            {
                return;
            }
            if (_calling)
            {
                _callMs += elapsedMs;
                double stepMs = Math.Max(1, Ms(it.LayerMs));
                while (_callMs >= stepMs && (long)Num(it.Layer) != _callTarget)
                {
                    _callMs -= stepMs;
                    long next = (long)Num(it.Layer) + Math.Sign(_callTarget - (long)Num(it.Layer));
                    _vars[it.Layer] = next;
                    foreach (var also in it.Also)
                    {
                        _vars[also] = next;
                    }
                }
                if ((long)Num(it.Layer) == _callTarget)
                {
                    _calling = false;
                    _vars[it.AtLayer] = 1L;
                    _dockLeftMs = Ms(it.DockMs);
                    _log($"[设备{DeviceId}] 到 {_callTarget} 层");
                }
            }
            else if (_dockLeftMs > 0)
            {
                _dockLeftMs -= elapsedMs;
            }
        }

        /// <summary>占用结束（送完货，或规则实例终止时的兜底）：没货就回空闲</summary>
        private void ReleaseHold()
        {
            var it = Spec.Interact;
            if (it == null || !_held)
            {
                return;
            }
            _held = false;
            _calling = false;
            _dockLeftMs = 0;
            _vars[it.AtLayer] = 1L;
            if (Num(it.HasCargo) == 0 && Num(it.State) == it.Busy)
            {
                _vars[it.State] = it.Idle;
            }
            _log($"[设备{DeviceId}] 输送线释放提升机");
        }

        public bool Done(string operation) => operation != "call" || (!_calling && _dockLeftMs <= 0);

        public int TransferMs => 0;

        public Cargo PeekCargo() => Spec.Interact != null && Num(Spec.Interact.HasCargo) != 0 ? _cargo ?? new Cargo { Placeholder = true } : null;

        public bool CanGive(DeviceKind to) => Spec.Interact != null && Num(Spec.Interact.HasCargo) != 0 && !_calling && _dockLeftMs <= 0;

        public bool CanTake(DeviceKind from) =>
            Spec.Interact != null && Num(Spec.Interact.HasCargo) == 0 && !_calling && _dockLeftMs <= 0 && _running == null
            && Num(Spec.Interact.State) < Spec.Interact.FaultFrom;

        public void BeginTransfer(bool asSource, Cargo cargo)
        {
        }

        public void PauseTransfer(bool asSource, bool paused, Cargo cargo)
        {
        }

        public void CancelTransfer(bool asSource)
        {
        }

        public Cargo GiveCargo(DeviceKind to)
        {
            var cargo = PeekCargo();
            _vars[Spec.Interact.HasCargo] = 0L;
            _cargo = null;
            ReleaseHold();                       // 送出去了：这次过提升机结束
            return cargo;
        }

        public void TakeCargo(Cargo cargo, DeviceKind from, bool afterTransfer)
        {
            _vars[Spec.Interact.HasCargo] = 1L;
            _cargo = cargo;
        }

        // ===== 执行步骤 =====

        private void Advance(double elapsedMs)
        {
            int guard = 0;
            while (_running != null && guard++ < 100)
            {
                if (_step >= _running.Steps.Count)
                {
                    _running = null;
                    return;
                }
                var step = _running.Steps[_step];
                if (_waitMs < 0 && step.If != null && !Expr.Truthy(step.If.Eval(this)))
                {
                    _step++;
                    continue;
                }
                if (!Run(step, ref elapsedMs))
                {
                    return;   // 在等
                }
                if (step.Stop)
                {
                    _running = null;
                    return;
                }
                _step++;
                _waitMs = -1;
            }
        }

        /// <summary>执行一步；要等（wait / move 没走完）返回 false</summary>
        private bool Run(HandshakeSpec.Step step, ref double elapsedMs)
        {
            if (_waitMs < 0)
            {
                foreach (var (name, value) in step.Let ?? Enumerable.Empty<(string, Expr)>())
                {
                    _vars[name] = Norm(value.Eval(this));
                }
                foreach (var (name, value) in step.Set ?? Enumerable.Empty<(string, Expr)>())
                {
                    _vars[name] = Norm(value.Eval(this));
                }
                if (step.Event != null)
                {
                    Raised?.Invoke(step.Event, null);
                }
                if (step.Wait == null && step.MoveField == null)
                {
                    return true;
                }
                _waitMs = 0;
            }
            if (step.Wait != null)
            {
                double total = World.SimClock.Scale((int)(Expr.ToNumber(step.Wait.Eval(this)) ?? 0));
                _waitMs += elapsedMs;
                elapsedMs = 0;
                return _waitMs >= total;
            }
            // yzc move：每 stepMs 往目标走 1，also 里的字段跟着同步（如提升机层、位置层逐层上报）
            double stepMs = World.SimClock.Scale((int)(Expr.ToNumber(step.MoveStepMs?.Eval(this)) ?? 1000));
            double target = Expr.ToNumber(step.MoveTo.Eval(this)) ?? 0;
            _waitMs += elapsedMs;
            elapsedMs = 0;
            while (true)
            {
                double current = Expr.ToNumber(Get(step.MoveField)) ?? 0;
                if (current == target)
                {
                    return true;
                }
                if (_waitMs < stepMs)
                {
                    return false;
                }
                _waitMs -= stepMs;
                long next = (long)current + Math.Sign(target - current);
                _vars[step.MoveField] = next;
                foreach (var also in step.MoveAlso)
                {
                    _vars[also] = next;
                }
            }
        }

        private void RunImmediate(HandshakeSpec.CommandRule rule)
        {
            _log($"[设备{DeviceId}] 收到「{rule.Name}」（执行中也受理）");
            foreach (var step in rule.Steps.Where(s => s.Wait == null && s.MoveField == null))
            {
                if (step.If != null && !Expr.Truthy(step.If.Eval(this)))
                {
                    continue;
                }
                double none = 0;
                Run(step, ref none);
                if (step.Stop)
                {
                    break;
                }
            }
        }

        // ===== 表达式环境 =====

        public object Root(string name)
        {
            if (name == "cmd")
            {
                return _command;
            }
            if (name == "device")
            {
                return _deviceParams;
            }
            if (_vars.TryGetValue(name, out var value))
            {
                return value;
            }
            return _params.TryGetValue(name, out var param) ? Norm(param) : null;
        }

        public object Member(object target, string name) => target switch
        {
            Fields fields => fields.TryGetValue(name, out var value) ? Norm(value) : null,
            JsonObject json => json[name] is JsonValue v ? (v.TryGetValue(out long l) ? l : v.TryGetValue(out string s) ? (long.TryParse(s, out long n) ? n : s) : null) : null,
            _ => null
        };

        public object Call(string function, object[] args)
        {
            double? Num(int i) => i < args.Length ? Expr.ToNumber(args[i]) : null;
            switch (function)
            {
                case "keyIndex":
                    {
                        // 设备参数里“前缀N = 值”的 N（合肥提升机 conveyor3 = 32001 → keyIndex('conveyor', 32001) = 3）
                        string prefix = args.Length > 0 ? args[0] as string : null;
                        if (prefix == null || args.Length < 2)
                        {
                            return null;
                        }
                        foreach (var (key, value) in _deviceParams)
                        {
                            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && long.TryParse(key[prefix.Length..], out long n)
                                && Expr.Same(Member(_deviceParams, key), Norm(args[1])))
                            {
                                return n;
                            }
                        }
                        return null;
                    }
                case "abs": return Num(0) is double a ? (long)Math.Abs(a) : null;
                case "add": return Num(0) is double x1 && Num(1) is double y1 ? (long)(x1 + y1) : null;
                case "sub": return Num(0) is double x2 && Num(1) is double y2 ? (long)(x2 - y2) : null;
                case "mul": return Num(0) is double x3 && Num(1) is double y3 ? (long)(x3 * y3) : null;
                case "min": return Num(0) is double x4 && Num(1) is double y4 ? (long)Math.Min(x4, y4) : null;
                case "max": return Num(0) is double x5 && Num(1) is double y5 ? (long)Math.Max(x5, y5) : null;
                default: throw new InvalidOperationException($"不认识的函数 {function}");
            }
        }

        private static object Norm(object value) => value switch
        {
            int i => (long)i,
            ushort u => (long)u,
            byte b => (long)b,
            uint u => (long)u,
            bool b => b ? 1L : 0L,
            _ => value
        };

        private static string Describe(Fields command) => string.Join(" ", command.Select(p => $"{p.Key}={p.Value}"));

        // ===== IFieldEditable =====

        public IReadOnlyCollection<string> EditableFields => _editable;

        public bool TrySetField(string field, long value, out string error)
        {
            error = null;
            if (!_editable.Contains(field, StringComparer.OrdinalIgnoreCase))
            {
                error = $"{field} 不可改";
                return false;
            }
            _vars[field] = value;
            return true;
        }
    }
}

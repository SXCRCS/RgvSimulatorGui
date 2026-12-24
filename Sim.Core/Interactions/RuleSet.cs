using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kean.Tools.RgvSimulatorGui.Interactions
{
    /// <summary>
    /// 交互层认的名字（设计文档第 7.1 节）：每类设备的标准状态、事件、操作，规则只认这些。
    /// 行为类按这里的名字实现 Get / Invoke / Raised；加载规则时按这里校验。
    /// </summary>
    internal static class Vocabulary
    {
        public static readonly string[] Kinds = { "car", "hoist", "conveyor", "passive" };

        /// <summary>任何设备都能读的：kind（'car' / 'hoist' / 'conveyor' / 'passive'）、id（设备号）</summary>
        public static readonly string[] Common = { "kind", "id" };

        public static readonly Dictionary<string, string[]> States = new()
        {
            ["car"] = new[] { "cell", "layer", "loaded", "busy", "fault", "cargo" },
            ["hoist"] = new[] { "layer", "busy", "ready", "hasCar", "hasCargo", "cargo", "fault" },
            // yzc reserved（被交接预约）是阶段 4 加的：经提升机换层要在提升机接货前先预约接货口（老代码的做法）
            ["conveyor"] = new[] { "layer", "hasCargo", "busy", "state", "allowPick", "allowDrop", "cargo", "reserved", "fault", "next" },
            ["passive"] = Array.Empty<string>()   // 被动设备：协议字段名，不校验
        };

        public static readonly Dictionary<string, string[]> Events = new()
        {
            ["car"] = new[] { "arrive", "leave", "lift", "lower" },
            ["hoist"] = new[] { "arrive", "depart" },
            ["conveyor"] = new[] { "atEnd", "cargoIn", "cargoOut" },
            ["passive"] = new[] { "changed" }
        };

        public static readonly Dictionary<string, string[]> Operations = new()
        {
            ["car"] = new[] { "setLoaded", "estop" },
            ["hoist"] = new[] { "call", "setHasCar" },
            ["conveyor"] = new[] { "run", "stop" },
            ["passive"] = new[] { "set" }
        };

        /// <summary>set 步骤能改的状态</summary>
        public static readonly Dictionary<string, string[]> Settable = new()
        {
            ["car"] = new[] { "loaded" },
            ["hoist"] = new[] { "hasCar", "hasCargo" },
            ["conveyor"] = new[] { "reserved", "hasCargo" },
            ["passive"] = Array.Empty<string>()
        };

        /// <summary>关系函数及参数个数（第 7.2 节；toward 是按线路表找下一台，后加的）</summary>
        public static readonly Dictionary<string, int> Functions = new()
        {
            ["deviceAt"] = 1,
            ["dock"] = 1,
            ["dockAt"] = 3,
            ["next"] = 1,
            ["layerOf"] = 1,
            ["toward"] = 2
        };

        /// <summary>函数返回的非设备值能读的成员：对接（dock）、货位（cell）、货物（cargo）</summary>
        public static readonly string[] ValueMembers =
        {
            "hoist", "tier", "layer", "side", "conveyor",                 // dock
            "name", "bay", "row", "code", "device",                      // cell
            "palletId", "destination", "instruction"                     // cargo
        };

        /// <summary>规则根上能直接用的名字：self、事件参数 cell / layer、cargo（= self.cargo）</summary>
        public static readonly string[] Roots = { "self", "cell", "layer", "cargo" };

        public static bool IsMember(string kind, string name) =>
            kind == "passive" || Common.Contains(name) || (States.TryGetValue(kind, out var states) && states.Contains(name));

        public static bool IsAnyMember(string name) =>
            Common.Contains(name) || ValueMembers.Contains(name) || States.Values.Any(s => s.Contains(name));
    }

    internal enum StepType { Set, Check, Wait, Call, Transfer, Carry, Uncarry, Alarm }

    internal sealed class Step
    {
        public StepType Type;
        public string Text;                 // 步骤原文（追踪、界面显示）
        public Expr Condition;              // check / wait
        public Expr While;                  // wait：不再成立就不等了，终止实例
        public MemberRef SetTarget;         // set 左边
        public Expr SetValue;               // set 右边
        public MethodCall Call;             // call
        public Expr From, To;               // transfer
        public bool Wait;                   // transfer：条件不满足时等
        public int? DurationMs;             // transfer
        public Expr Carrier, Rider;         // carry / uncarry
        public string Message;              // alarm
        public int TimeoutS = 60;           // wait / call / transfer 最多等几秒；0 = 一直等
        public List<Step> Else;             // check / transfer 不成立时

        public string Name => Type.ToString().ToLowerInvariant();
    }

    internal sealed class Rule
    {
        public string Name;
        public string OnKind;
        public string OnEvent;
        public Expr When;
        public List<(string Name, Expr Value)> With = new();
        public List<Step> Steps = new();
        public string File;

        public override string ToString() => $"规则「{Name}」（{Path.GetFileName(File)}）";
    }

    /// <summary>
    /// 规则集：按 project.json 的 rules 顺序加载，后加载的同名规则覆盖前面的。
    /// 加载时校验（第 7.3 节）：规则引用的设备类、状态、事件、操作、函数都必须存在；出错指出是哪条规则，调用方据此拒绝启动。
    /// </summary>
    internal sealed class RuleSet
    {
        private static readonly JsonDocumentOptions JsonOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

        public List<Rule> Rules { get; } = new();

        public List<string> Files { get; } = new();

        public static RuleSet Load(IEnumerable<string> files, List<string> errors)
        {
            var set = new RuleSet();
            foreach (var file in files)
            {
                if (!File.Exists(file))
                {
                    errors.Add($"规则文件不存在：{file}");
                    continue;
                }
                set.Files.Add(file);
                JsonArray array;
                try
                {
                    array = JsonNode.Parse(File.ReadAllText(file), documentOptions: JsonOptions) as JsonArray
                            ?? throw new InvalidDataException("应为 JSON 数组");
                }
                catch (Exception ex)
                {
                    errors.Add($"{Path.GetFileName(file)} 读不了：{ex.Message}");
                    continue;
                }
                int index = 0;
                foreach (var node in array)
                {
                    index++;
                    string where = $"{Path.GetFileName(file)} 第 {index} 条规则";
                    if (node is not JsonObject obj)
                    {
                        errors.Add($"{where} 不是 JSON 对象");
                        continue;
                    }
                    var rule = ParseRule(obj, file, where, errors);
                    if (rule == null)
                    {
                        continue;
                    }
                    // yzc 同名规则：后加载的覆盖前面的（位置留在原处）
                    int existing = set.Rules.FindIndex(r => r.Name == rule.Name);
                    if (existing >= 0)
                    {
                        set.Rules[existing] = rule;
                    }
                    else
                    {
                        set.Rules.Add(rule);
                    }
                }
            }
            return set;
        }

        /// <summary>解析 + 校验一条规则；有错返回 null（错误已记下）</summary>
        internal static Rule ParseRule(JsonObject obj, string file, string where, List<string> errors)
        {
            int before = errors.Count;
            var rule = new Rule { Name = (string)obj["name"], File = file };
            if (string.IsNullOrWhiteSpace(rule.Name))
            {
                errors.Add($"{where}：没有 name");
                return null;
            }
            where = $"{Path.GetFileName(file)} 规则「{rule.Name}」";
            void Error(string message) => errors.Add($"{where}：{message}");

            string on = (string)obj["on"] ?? "";
            int dot = on.IndexOf('.');
            rule.OnKind = dot > 0 ? on[..dot] : on;
            rule.OnEvent = dot > 0 ? on[(dot + 1)..] : "";
            if (!Vocabulary.Kinds.Contains(rule.OnKind))
            {
                Error($"on「{on}」的设备类「{rule.OnKind}」不存在（{string.Join(" / ", Vocabulary.Kinds)}）");
            }
            else if (!Vocabulary.Events[rule.OnKind].Contains(rule.OnEvent))
            {
                Error($"on「{on}」：{rule.OnKind} 没有事件「{rule.OnEvent}」（有 {string.Join(" / ", Vocabulary.Events[rule.OnKind])}）");
            }

            var names = new List<string>(Vocabulary.Roots);
            Expr Parse(string text, string what, bool allowMethod = false)
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    Error($"{what} 是空的");
                    return null;
                }
                Expr expr;
                try
                {
                    expr = Expr.Parse(text);
                }
                catch (ExprException ex)
                {
                    Error($"{what}：{ex.Message}");
                    return null;
                }
                CheckExpr(expr, rule.OnKind, names, allowMethod, m => Error($"{what}「{text}」：{m}"));
                return expr;
            }

            if (obj["with"] is JsonObject with)
            {
                foreach (var (name, value) in with)
                {
                    var expr = Parse((string)value, $"with.{name}");
                    names.Add(name);
                    if (expr != null)
                    {
                        rule.With.Add((name, expr));
                    }
                }
            }
            if (obj["when"] is JsonNode whenNode)
            {
                rule.When = Parse((string)whenNode, "when");
            }
            if (obj["steps"] is not JsonArray steps || steps.Count == 0)
            {
                Error("没有 steps");
            }
            else
            {
                rule.Steps = ParseSteps(steps, "steps", Parse, Error);
            }
            return errors.Count == before ? rule : null;
        }

        private static List<Step> ParseSteps(JsonArray array, string path, Func<string, string, bool, Expr> parse, Action<string> error)
        {
            var list = new List<Step>();
            int index = 0;
            foreach (var node in array)
            {
                index++;
                string where = $"{path}[{index}]";
                if (node is not JsonObject obj)
                {
                    error($"{where} 不是 JSON 对象");
                    continue;
                }
                var step = new Step { TimeoutS = (int?)obj["timeoutS"] ?? 60 };
                string kind = new[] { "set", "check", "wait", "call", "transfer", "carry", "uncarry", "alarm" }.FirstOrDefault(obj.ContainsKey);
                if (kind == null)
                {
                    error($"{where}：步骤类型不认识（只有 set / check / wait / call / transfer / carry / uncarry / alarm）");
                    continue;
                }
                var value = obj[kind];
                step.Text = $"{kind} {(value is JsonValue ? (string)value : value?.ToJsonString())}";
                switch (kind)
                {
                    case "set":
                        {
                            step.Type = StepType.Set;
                            string text = (string)value ?? "";
                            int eq = FindAssign(text);
                            if (eq < 0)
                            {
                                error($"{where}：set 要写成「设备.状态 = 值」");
                                break;
                            }
                            var left = parse(text[..eq].Trim(), $"{where} set 左边", false);
                            step.SetValue = parse(text[(eq + 1)..].Trim(), $"{where} set 右边", false);
                            if (left is MemberRef member)
                            {
                                step.SetTarget = member;
                                if (!Vocabulary.Settable.Values.Any(s => s.Contains(member.Name)) && !(member.Target is RootRef { Name: "self" }))
                                {
                                    error($"{where}：状态「{member.Name}」不能 set（能改的：{string.Join("、", Vocabulary.Settable.SelectMany(p => p.Value.Select(v => $"{p.Key}.{v}")))}）");
                                }
                            }
                            else if (left != null)
                            {
                                error($"{where}：set 左边要是「设备.状态」");
                            }
                            break;
                        }
                    case "check":
                    case "wait":
                        step.Type = kind == "check" ? StepType.Check : StepType.Wait;
                        step.Condition = parse((string)value, $"{where} {kind}", false);
                        if (kind == "wait" && obj["while"] is JsonNode whileNode)
                        {
                            step.While = parse((string)whileNode, $"{where} while", false);
                        }
                        break;
                    case "call":
                        step.Type = StepType.Call;
                        step.Call = parse((string)value, $"{where} call", true) as MethodCall;
                        if (step.Call == null)
                        {
                            error($"{where}：call 要写成「设备.操作(参数)」");
                        }
                        else if (!Vocabulary.Operations.Values.Any(o => o.Contains(step.Call.Name)))
                        {
                            error($"{where}：操作「{step.Call.Name}」不存在（有 {string.Join("、", Vocabulary.Operations.SelectMany(p => p.Value.Select(v => $"{p.Key}.{v}")))}）");
                        }
                        break;
                    case "transfer":
                        step.Type = StepType.Transfer;
                        if (value is not JsonObject transfer)
                        {
                            error($"{where}：transfer 要写成 {{ \"from\": …, \"to\": … }}");
                            break;
                        }
                        step.From = parse((string)transfer["from"], $"{where} transfer.from", false);
                        step.To = parse((string)transfer["to"], $"{where} transfer.to", false);
                        step.Wait = (bool?)transfer["wait"] ?? false;
                        step.DurationMs = (int?)transfer["durationMs"];
                        step.TimeoutS = (int?)transfer["timeoutS"] ?? step.TimeoutS;
                        break;
                    case "carry":
                    case "uncarry":
                        step.Type = kind == "carry" ? StepType.Carry : StepType.Uncarry;
                        if (value is not JsonObject carry)
                        {
                            error($"{where}：{kind} 要写成 {{ \"carrier\": …, \"rider\": … }}");
                            break;
                        }
                        step.Carrier = parse((string)carry["carrier"], $"{where} {kind}.carrier", false);
                        step.Rider = parse((string)carry["rider"], $"{where} {kind}.rider", false);
                        break;
                    case "alarm":
                        step.Type = StepType.Alarm;
                        step.Message = (string)value;
                        break;
                }
                if (obj["else"] is JsonArray elseSteps)
                {
                    if (step.Type is not (StepType.Check or StepType.Transfer))
                    {
                        error($"{where}：只有 check、transfer 能带 else");
                    }
                    step.Else = ParseSteps(elseSteps, $"{where}.else", parse, error);
                }
                list.Add(step);
            }
            return list;
        }

        /// <summary>set 里的赋值号：一个单独的 =（不是 == != &gt;= &lt;=）</summary>
        private static int FindAssign(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '=' && (i + 1 >= text.Length || text[i + 1] != '=') && (i == 0 || "=!<>".IndexOf(text[i - 1]) < 0))
                {
                    return i;
                }
            }
            return -1;
        }

        /// <summary>校验表达式里的名字：根名字、函数、成员、操作</summary>
        private static void CheckExpr(Expr expr, string selfKind, List<string> names, bool allowMethod, Action<string> error)
        {
            foreach (var node in expr.Walk())
            {
                switch (node)
                {
                    case RootRef root when !names.Contains(root.Name):
                        error($"名字「{root.Name}」没定义（能用 {string.Join("、", names)}）");
                        break;
                    case FunctionCall call:
                        if (!Vocabulary.Functions.TryGetValue(call.Name, out int arity))
                        {
                            error($"函数「{call.Name}」不存在（只有 {string.Join("、", Vocabulary.Functions.Keys)}）");
                        }
                        else if (call.Args.Count != arity)
                        {
                            error($"函数 {call.Name} 要 {arity} 个参数，写了 {call.Args.Count} 个");
                        }
                        break;
                    case MemberRef member:
                        bool ok = member.Target is RootRef { Name: "self" } && Vocabulary.Kinds.Contains(selfKind)
                            ? Vocabulary.IsMember(selfKind, member.Name)
                            : Vocabulary.IsAnyMember(member.Name);
                        if (!ok)
                        {
                            error($"状态「{member.Name}」不存在");
                        }
                        break;
                    case MethodCall method when !allowMethod:
                        error($"「{method.Name}(…)」是操作，只能写在 call 步骤里");
                        break;
                }
            }
        }
    }
}

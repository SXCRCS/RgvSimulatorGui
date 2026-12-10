using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>
    /// 输送线实物线路（project.json 的 conveyorRoutes）：一条线路按顺序列设备号，相邻两台首尾相接，提升机也可以写在中间。
    /// 写法："(12031,15001,12030,12004)"，一个字符串里可以有多对括号；也可以直接写数组 [12031, 15001, 12030, 12004]。
    /// 分叉点在多条线路里各出现一次即可。货到端头时按"当前设备 → 货的目标"在这张图上找最短路，第一跳就是下一节。
    /// </summary>
    internal sealed class ConveyorRoutes
    {
        private static readonly Regex Group = new(@"[\(（]([^\)）]*)[\)）]");

        private readonly Dictionary<int, List<int>> _out = new();
        private readonly Dictionary<(int From, int To), int> _cache = new();
        private readonly object _lock = new();

        public static ConveyorRoutes Empty { get; } = new();

        /// <summary>解析出来的线路（每条按顺序）</summary>
        public List<IReadOnlyList<int>> Lines { get; } = new();

        public bool IsEmpty => Lines.Count == 0;

        /// <summary>线路里出现过的全部设备号</summary>
        public IEnumerable<int> Devices => Lines.SelectMany(l => l).Distinct();

        /// <summary>解析 conveyorRoutes；格式问题记进 errors</summary>
        public static ConveyorRoutes Parse(JsonArray node, List<string> errors)
        {
            var routes = new ConveyorRoutes();
            int index = 0;
            foreach (var item in node ?? new JsonArray())
            {
                index++;
                string where = $"conveyorRoutes 第 {index} 项";
                if (item is JsonArray array)
                {
                    var ids = new List<int>();
                    foreach (var value in array)
                    {
                        if (value is JsonValue v && v.TryGetValue(out int id))
                        {
                            ids.Add(id);
                        }
                        else if (value is JsonValue s && s.TryGetValue(out string text) && int.TryParse(text.Trim(), out id))
                        {
                            ids.Add(id);
                        }
                        else
                        {
                            errors.Add($"{where}：{value?.ToJsonString()} 不是设备号");
                        }
                    }
                    routes.Add(ids, where, errors);
                    continue;
                }
                string line = item is JsonValue sv && sv.TryGetValue(out string str) ? str : null;
                if (string.IsNullOrWhiteSpace(line))
                {
                    errors.Add($"{where}：要写成 \"(设备号,设备号,…)\" 或数组");
                    continue;
                }
                var groups = Group.Matches(line).Select(m => m.Groups[1].Value).ToList();
                if (groups.Count == 0)
                {
                    groups.Add(line);   // 没写括号：整串当一条
                }
                foreach (var group in groups)
                {
                    var ids = new List<int>();
                    foreach (var part in group.Split(new[] { ',', '，', ';', '；', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (int.TryParse(part.Trim(), out int id))
                        {
                            ids.Add(id);
                        }
                        else
                        {
                            errors.Add($"{where}「{group}」：{part} 不是设备号");
                        }
                    }
                    routes.Add(ids, $"{where}「({group})」", errors);
                }
            }
            return routes;
        }

        private void Add(List<int> ids, string where, List<string> errors)
        {
            if (ids.Count < 2)
            {
                errors.Add($"{where}：一条线路至少两台设备");
                return;
            }
            for (int i = 1; i < ids.Count; i++)
            {
                if (ids[i] == ids[i - 1])
                {
                    errors.Add($"{where}：{ids[i]} 连写了两次");
                    return;
                }
            }
            Lines.Add(ids);
            for (int i = 0; i + 1 < ids.Count; i++)
            {
                if (!_out.TryGetValue(ids[i], out var list))
                {
                    _out[ids[i]] = list = new List<int>();
                }
                if (!list.Contains(ids[i + 1]))
                {
                    list.Add(ids[i + 1]);
                }
            }
        }

        public bool Contains(int device) => _out.ContainsKey(device) || _out.Values.Any(l => l.Contains(device));

        /// <summary>从 from 去 destination 的下一跳（最短路的第一步）；走不到、或 from 就是目标返回 null</summary>
        public int? NextToward(int from, int destination)
        {
            if (from == destination || destination <= 0 || !_out.ContainsKey(from))
            {
                return null;
            }
            lock (_lock)
            {
                if (_cache.TryGetValue((from, destination), out int cached))
                {
                    return cached > 0 ? cached : null;
                }
                int next = Search(from, destination);
                _cache[(from, destination)] = next;
                return next > 0 ? next : null;
            }
        }

        /// <summary>from 能不能沿线路走到 to</summary>
        public bool Connected(int from, int to) => from == to || NextToward(from, to) != null;

        /// <summary>BFS：返回第一跳，走不到返回 0</summary>
        private int Search(int from, int destination)
        {
            var first = new Dictionary<int, int>();
            var queue = new Queue<int>();
            foreach (var next in _out[from])
            {
                if (next == destination)
                {
                    return next;
                }
                if (next != from && first.TryAdd(next, next))
                {
                    queue.Enqueue(next);
                }
            }
            while (queue.Count > 0)
            {
                int current = queue.Dequeue();
                if (!_out.TryGetValue(current, out var nexts))
                {
                    continue;
                }
                foreach (var next in nexts)
                {
                    if (next == from || first.ContainsKey(next))
                    {
                        continue;
                    }
                    first[next] = first[current];
                    if (next == destination)
                    {
                        return first[next];
                    }
                    queue.Enqueue(next);
                }
            }
            return 0;
        }

        /// <summary>设备在线路里的前后邻居（提升机校验用）</summary>
        public IEnumerable<(int Before, int After)> Neighbors(int device)
        {
            foreach (var line in Lines)
            {
                for (int i = 0; i < line.Count; i++)
                {
                    if (line[i] == device)
                    {
                        yield return (i > 0 ? line[i - 1] : 0, i + 1 < line.Count ? line[i + 1] : 0);
                    }
                }
            }
        }
    }
}

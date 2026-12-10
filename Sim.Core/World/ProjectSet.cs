using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>
    /// 同一个进程里同时跑的几个项目（阶段 6）：每台设备归属一个项目，地图、规则、对接表、参数按项目隔离，规则不跨项目。
    /// 加载时查跨项目冲突（监听端口、OPC 端点 + 节点名）和项目内设备号重复，有冲突拒绝启动，指出是哪两个项目的哪台设备。
    /// </summary>
    internal sealed class ProjectSet
    {
        /// <summary>缺省同时加载的项目（相对程序目录）</summary>
        public static readonly string[] DefaultNames = { "chongqing", "hefei" };

        /// <summary>界面用的当前项目集合（App 启动时加载）</summary>
        public static ProjectSet Current { get; set; }

        public IReadOnlyList<SimProject> Projects { get; private set; } = Array.Empty<SimProject>();

        /// <summary>各项目自己的错误（带项目名）+ 跨项目冲突；有就拒绝启动</summary>
        public List<string> Errors { get; } = new();

        public bool Ok => Errors.Count == 0;

        public static string DefaultPath(string name) => Path.Combine(AppContext.BaseDirectory, "config", name, "project.json");

        /// <summary>一个项目都不加载（直接启动时先空着，进界面再选）</summary>
        public static ProjectSet Empty() => new();

        /// <summary>界面里能选的项目：config 下带 project.json 的子目录，按目录名排</summary>
        public static IReadOnlyList<(string Name, string Path)> Available()
        {
            string root = Path.Combine(AppContext.BaseDirectory, "config");
            if (!Directory.Exists(root))
            {
                return Array.Empty<(string, string)>();
            }
            return Directory.GetDirectories(root)
                .Select(dir => (Name: Path.GetFileName(dir), Path: Path.Combine(dir, "project.json")))
                .Where(x => File.Exists(x.Path))
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <param name="paths">project.json 路径；空 = 缺省的重庆 + 合肥</param>
        public static ProjectSet Load(IReadOnlyList<string> paths, bool offline)
        {
            var set = new ProjectSet();
            if (paths == null || paths.Count == 0)
            {
                paths = DefaultNames.Select(DefaultPath).ToList();
            }
            var projects = new List<SimProject>();
            foreach (var path in paths)
            {
                var project = SimProject.Load(path, offline);
                projects.Add(project);
                set.Errors.AddRange(project.Errors.Select(e => $"[{project.Name ?? Path.GetFileName(Path.GetDirectoryName(project.FilePath))}] {e}"));
            }
            set.Projects = projects;
            set.CheckConflicts();
            return set;
        }

        /// <summary>手工建设备（界面参数框 / --scenario）归到哪个项目：第一个有这种行为类设备的项目；都没有返回 null</summary>
        public SimProject ProjectFor(string behavior) =>
            Projects.FirstOrDefault(p => p.Devices.Any(d => string.Equals(d.Behavior, behavior, StringComparison.OrdinalIgnoreCase)));

        /// <summary>监听端点 → 端口（Modbus "127.0.0.1:504"、OPC "opc.tcp://127.0.0.1:55100"）；解析不了返回 0</summary>
        public static int PortOf(string endpoint)
        {
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                return 0;
            }
            string text = endpoint.Trim();
            if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme != "file" && uri.Port > 0)
            {
                return uri.Port;
            }
            int colon = text.LastIndexOf(':');
            return colon >= 0 && int.TryParse(text[(colon + 1)..].Trim('/'), out int port) ? port : 0;
        }

        /// <summary>一台设备在 OPC 服务器上要的节点（读、写）；Modbus 设备没有</summary>
        public static IEnumerable<string> NodesOf(ProjectDevice device)
        {
            string read = device.ReadNode, write = device.WriteNode;
            if (read != null)
            {
                yield return read;
            }
            if (write != null && write != read)
            {
                yield return write;
            }
        }

        public static bool IsOpc(ProjectDevice device) => device.Endpoint?.StartsWith("opc.tcp:", StringComparison.OrdinalIgnoreCase) == true;

        private void CheckConflicts()
        {
            foreach (var dup in Projects.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            {
                Errors.Add($"项目名 {dup.Key} 重复（{string.Join("、", dup.Select(p => p.FilePath))}）");
            }

            // yzc 设备号：项目内重复才算冲突（用户 2026-10-21 确认）；跨项目按“项目 + 设备号”区分（追踪、规则、界面都带项目）
            foreach (var project in Projects)
            {
                foreach (var dup in project.Devices.Where(d => d.Behavior != null).GroupBy(d => d.Id).Where(g => g.Count() > 1))
                {
                    Errors.Add($"[{project.Name}] 设备号 {dup.Key} 重复 {dup.Count()} 次（{string.Join("、", dup.Select(d => d.Behavior))}）");
                }
            }

            // 同一个 OPC 口上既有输送线又有世仓车：输送线服务器（界面工程的 ConveyorOpcServer）还挂不了世仓车，先拦下
            foreach (var project in Projects)
            {
                foreach (var port in project.Devices.Where(d => d.Behavior != null && IsOpc(d)).GroupBy(d => PortOf(d.Endpoint)))
                {
                    if (port.Any(d => d.Behavior == "PlcConveyor") && port.FirstOrDefault(d => d.Behavior == "ShicangRgv") is { } car)
                    {
                        Errors.Add($"[{project.Name}] OPC 端口 {port.Key} 上既有输送线又有世仓车（如车 {car.Id}），暂不支持，把车的连接指到别的端口");
                    }
                }
            }

            // yzc 跨项目：同一个监听端口只能归一个项目（Modbus 一台一个口；OPC 一个口一台服务器）；OPC 节点重名单独指出
            var listeners = Projects
                .SelectMany(p => p.Devices.Where(d => d.Behavior != null && d.Endpoint != null).Select(d => (Project: p, Device: d, Port: PortOf(d.Endpoint))))
                .Where(x => x.Port > 0)
                .ToList();
            foreach (var port in listeners.GroupBy(x => x.Port))
            {
                var byProject = port.GroupBy(x => x.Project).ToList();
                for (int i = 0; i < byProject.Count; i++)
                {
                    for (int j = i + 1; j < byProject.Count; j++)
                    {
                        var a = byProject[i].ToList();
                        var b = byProject[j].ToList();
                        var nodesA = a.SelectMany(x => NodesOf(x.Device).Select(n => (Node: n, x.Device))).ToList();
                        var same = nodesA.Where(n => b.Any(y => NodesOf(y.Device).Contains(n.Node))).ToList();
                        string first = $"项目 {a[0].Project.Name} 的设备 {a[0].Device.Id}（{a[0].Device.Behavior}，{a[0].Device.Endpoint}）";
                        string second = $"项目 {b[0].Project.Name} 的设备 {b[0].Device.Id}（{b[0].Device.Behavior}，{b[0].Device.Endpoint}）";
                        Errors.Add($"监听端口 {port.Key} 冲突：{first} 与 {second} 都要用这个端口"
                                   + $"（{a[0].Project.Name} {a.Count} 台、{b[0].Project.Name} {b.Count} 台）");
                        if (same.Count > 0)
                        {
                            var other = b.First(y => NodesOf(y.Device).Contains(same[0].Node)).Device;
                            Errors.Add($"  其中 OPC 节点重名 {same.Count} 个，如 {same[0].Node}（{a[0].Project.Name} 设备 {same[0].Device.Id} / {b[0].Project.Name} 设备 {other.Id}）");
                        }
                    }
                }
            }
            if (Errors.Any(e => e.StartsWith("监听端口", StringComparison.Ordinal)))
            {
                Errors.Add("同时跑这几个项目要先错开端口：改其中一个 RCS 的 appsettings.json（Connections 段），或用 --project 只加载一个项目");
            }
        }
    }
}

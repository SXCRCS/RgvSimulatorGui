using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 四向车 / 提升机 / 输送线模拟器的可视化外壳（WPF）。
    /// 协议、行为、传输、设备装配、追踪在 Sim.Core（子目录 Sim.Core），本工程只做界面：外壳 MainWindow，每种设备一个页面（Pages）。
    /// 命令行：--no-trace 关追踪；--scenario 文件 按用例 sim 段建设备；--control 端口 本机控制口（故障注入）；
    /// --project 文件 项目配置，可给多个同时跑（不给时先不加载、进界面再选；有 --scenario 时缺省只加载重庆，有 --control 时缺省重庆 + 合肥）；
    /// --offline 只用快照、不连 RCS 库（回放一律走离线）。
    /// </summary>
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            // yzc 字段表加载时校验：越界、重叠、缺行为类要用的字段，任一项不通过就拒绝启动
            try
            {
                Protocol.ProtocolCatalog.Current = Protocol.ProtocolCatalog.Load();
                // yzc 通用握手型设备的行为配置（config/behaviors）：按字段表校验字段名、表达式，有错拒绝启动
                var specErrors = new System.Collections.Generic.List<string>();
                Behaviors.HandshakeSpec.Current = Behaviors.HandshakeSpec.Load(Behaviors.HandshakeSpec.DefaultFolder, Protocol.ProtocolCatalog.Current, specErrors);
                if (specErrors.Count > 0)
                {
                    throw new Protocol.ProtocolException("行为配置（config/behaviors）：" + Environment.NewLine + string.Join(Environment.NewLine, specErrors));
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"字段表校验不通过，模拟器不启动：{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                    "RGV 模拟器", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
                return;
            }
            var args = e.Args ?? Array.Empty<string>();
            // yzc 项目配置（货位地图、设备清单）加载时校验：编码重复、非共用码重复、初始位置不在图上、提升机车位缺层，有错就拒绝启动
            // yzc 地图、设备清单按项目配置读库或快照（--offline 强制只用快照），库连不上用快照
            bool offline = args.Any(a => string.Equals(a, "--offline", StringComparison.OrdinalIgnoreCase));
            // yzc 多个 --project 同时跑；--project 可以给 project.json 路径，也可以只写项目名（config 下的目录名，如 hefei）
            // 都没给时：--scenario（回放）只加载重庆；--control（自动化）照旧缺省重庆 + 合肥；直接启动先不加载，进界面再选
            var paths = Options(args, "--project")
                .Select(p => p.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? p : World.ProjectSet.DefaultPath(p))
                .ToList();
            if (paths.Count == 0 && Option(args, "--scenario") != null)
            {
                paths.Add(World.ProjectSet.DefaultPath("chongqing"));
            }
            var projects = paths.Count > 0 || Option(args, "--control") != null
                ? World.ProjectSet.Load(paths, offline)
                : World.ProjectSet.Empty();
            if (!projects.Ok)
            {
                MessageBox.Show($"项目配置校验不通过（含跨项目冲突），模拟器不启动：{Environment.NewLine}"
                    + string.Join(Environment.NewLine, projects.Projects.Select(p => p.FilePath)) + Environment.NewLine + Environment.NewLine
                    + string.Join(Environment.NewLine, projects.Errors.Take(30)),
                    "RGV 模拟器", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
                return;
            }
            World.ProjectSet.Current = projects;
            Trace.MessageTrace.Enabled = args.Any(a => string.Equals(a, "--no-trace", StringComparison.OrdinalIgnoreCase)) != true;
            // yzc 不点界面也能用：--scenario 用例文件（取 sim 段）建设备，--control 端口开本机控制口做故障注入
            JsonObject scenario = null;
            string scenarioPath = Option(args, "--scenario");
            if (scenarioPath != null)
            {
                try
                {
                    var node = JsonNode.Parse(File.ReadAllText(scenarioPath), documentOptions: new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    })?.AsObject();
                    scenario = node?["sim"] as JsonObject ?? node;
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"--scenario 文件读不了：{scenarioPath}{Environment.NewLine}{ex.Message}", "RGV 模拟器", MessageBoxButton.OK, MessageBoxImage.Error);
                    Shutdown(1);
                    return;
                }
            }
            int.TryParse(Option(args, "--control"), out int controlPort);
            var log = new AppLog(Dispatcher);
            World.SimClock.Shared.Log = log.Write;
            var fleet = new DeviceFleet(World.SimClock.Shared, log.Write, _ => AppPaths.PkiRoot);
            var session = new ProjectSession(fleet, log.Write, offline, autoBuild: scenario == null);
            new MainWindow(log, fleet, session, scenario, controlPort).Show();
        }

        /// <summary>取全部 "--名字 值" 的值（可以给多次）</summary>
        private static System.Collections.Generic.List<string> Options(string[] args, string name)
        {
            var list = new System.Collections.Generic.List<string>();
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(args[++i]);
                }
            }
            return list;
        }

        /// <summary>取 "--名字 值" 的值；没有返回 null</summary>
        private static string Option(string[] args, string name)
        {
            int index = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 界面当前加载的项目：几个项目可以同时跑，每个项目一个交互层（规则不跨项目）。
    /// 换项目 = 读新配置 → 校验通过才停掉全部设备 → 换交互层 → 按新项目重建；校验不通过保留原来的
    /// </summary>
    internal sealed class ProjectSession
    {
        private readonly DeviceFleet _fleet;
        private readonly Action<string> _log;
        private readonly bool _offline;
        private readonly bool _autoBuild;

        /// <param name="offline">只用快照、不连库</param>
        /// <param name="autoBuild">false：只加载项目数据，设备由回放用例建</param>
        public ProjectSession(DeviceFleet fleet, Action<string> log, bool offline, bool autoBuild)
        {
            _fleet = fleet;
            _log = log;
            _offline = offline;
            _autoBuild = autoBuild;
        }

        /// <summary>项目换了（设备还没建）</summary>
        public event Action Changed;

        public IReadOnlyList<SimProject> Projects => ProjectSet.Current?.Projects ?? Array.Empty<SimProject>();

        /// <summary>第一个有这种设备的项目；没有为 null</summary>
        public SimProject ProjectFor(string behavior) => ProjectSet.Current?.ProjectFor(behavior);

        /// <summary>给当前项目建交互层，日志里写明数据来源和提示项</summary>
        public void Open()
        {
            foreach (var project in Projects)
            {
                project.OpenWorld(_fleet.Clock, _log);
                _log($"{project.Summary()}（{project.FilePath}）");
                _log($"[{project.Name}] 地图和设备清单来自：{project.DataSource}");
                _log(project.AppsettingsPath != null ? $"[{project.Name}] 监听端点取自 {project.AppsettingsPath}" : $"[{project.Name}] 监听端点：没找到 RCS 的 appsettings.json");
                foreach (var warning in project.Warnings)
                {
                    _log($"[{project.Name}] 项目配置提示：{warning}");
                }
            }
            Changed?.Invoke();
        }

        /// <summary>换成这几个项目（空 = 全部停掉）；返回校验错误，有错时什么都没动</summary>
        public async Task<IReadOnlyList<string>> SwitchAsync(IReadOnlyList<string> paths)
        {
            // 读库放到后台线程，界面不卡（连不上时最多等连接超时）
            var set = paths.Count == 0 ? ProjectSet.Empty() : await Task.Run(() => ProjectSet.Load(paths, _offline));
            if (!set.Ok)
            {
                _log("项目配置校验不通过，仍用原来的项目：");
                foreach (var error in set.Errors.Take(30))
                {
                    _log($"  {error}");
                }
                return set.Errors;
            }
            _fleet.StopAll();
            foreach (var project in Projects)
            {
                project.CloseWorld(_fleet.Clock);
            }
            ProjectSet.Current = set;
            _log(set.Projects.Count == 0 ? "已停掉全部项目" : $"加载项目：{string.Join("、", set.Projects.Select(p => p.Name))}");
            Open();
            return Array.Empty<string>();
        }

        /// <summary>按各项目的设备清单建好全部设备</summary>
        public async Task BuildAsync(IPAddress modbusIp)
        {
            if (_autoBuild)
            {
                await new ProjectBuilder(_fleet, modbusIp, _log).BuildAsync(Projects);
            }
        }

        // ===== 上次选的项目（data/projects.txt，一行一个目录名）=====

        public IReadOnlySet<string> Remembered()
        {
            try
            {
                return File.Exists(AppPaths.ProjectsFile)
                    ? File.ReadAllLines(AppPaths.ProjectsFile).Select(l => l.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log($"上次选的项目读不了：{ex.Message}");
                return new HashSet<string>();
            }
        }

        public void Remember(IEnumerable<string> names)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.DataRoot);
                File.WriteAllLines(AppPaths.ProjectsFile, names);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log($"没记住这次选的项目：{ex.Message}");
            }
        }
    }
}

using System;
using System.Linq;
using System.Windows;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 项目：地图、设备清单从 RCS 库读（启动时读一次，库连不上用快照）；「重新加载」再读一次库，停掉全部设备后重建。
    /// </summary>
    public partial class MainWindow
    {
        /// <summary>--offline：只用快照、不连库</summary>
        internal bool Offline { get; init; }

        /// <summary>左下角“项目”卡片：每个项目一行，写明数据来自库还是快照（快照带时间）</summary>
        private void RefreshProjectStatus()
        {
            var project = SimProject.Current;
            ProjectStatusText.Text = project == null
                ? "没有项目配置"
                : $"{project.Name}：{(project.FromDatabase ? "库" : "快照")}"
                  + (project.SnapshotTime is DateTime time ? $" {time:MM-dd HH:mm}" : "")
                  + $" · {project.Map?.Cells.Count ?? 0} 格 · {project.Devices.Count} 台";
            ProjectStatusText.ToolTip = project?.DataSource;
        }

        private async void OnReloadProjectClick(object sender, RoutedEventArgs e)
        {
            var current = SimProject.Current;
            if (current == null)
            {
                Log("没有项目配置可重新加载");
                return;
            }
            if (!await ConfirmAsync("重新加载项目", $"重新{(Offline ? "读快照" : "从 RCS 库读")}地图和设备清单。会先停掉全部设备，继续？", "重新加载"))
            {
                return;
            }
            ReloadProjectBtn.IsEnabled = false;
            try
            {
                // 读库放到后台线程，界面不卡（连不上时最多等连接超时）
                var project = await System.Threading.Tasks.Task.Run(() => SimProject.Load(current.FilePath, Offline));
                if (!project.Ok)
                {
                    Log($"项目 {current.Name} 重新加载不通过，仍用原来的配置：");
                    foreach (var error in project.Errors.Take(30))
                    {
                        Log($"  {error}");
                    }
                    return;
                }
                StopAll();
                SimProject.Current = project;
                ResetWorld(project);
                LogProject();
                RefreshProjectStatus();
            }
            finally
            {
                ReloadProjectBtn.IsEnabled = true;
            }
        }

        /// <summary>停掉全部设备（各页的停止）</summary>
        private void StopAll()
        {
            StopCars();
            StopHffl();
            StopHoists();
            StopConveyors();
        }

        /// <summary>换项目数据后重建交互层（设备都已停）</summary>
        private void ResetWorld(SimProject project)
        {
            if (_world != null)
            {
                SimClock.Shared.Remove(_world.Engine.Advance);
            }
            _world = new SimWorld(project.Map, project.Docks, project.RuleSet, Log);
            SimClock.Shared.Add(_world.Engine.Advance);
            _map = project.Map;
        }
    }
}

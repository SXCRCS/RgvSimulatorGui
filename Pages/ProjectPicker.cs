using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Kean.Tools.RgvSimulatorGui.Pages
{
    /// <summary>「选择项目」弹框：config 下每个带 project.json 的目录一行，可多选</summary>
    internal static class ProjectPicker
    {
        /// <returns>勾上的项目（空 = 全部停掉）；取消返回 null</returns>
        public static async Task<IReadOnlyList<(string Name, string Path)>> ShowAsync(Window owner, ProjectSession session)
        {
            // 已加载的项目默认勾上；一个都没加载时用上次的选择
            var loaded = session.Projects.Select(p => Path.GetFullPath(p.FilePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var remembered = session.Remembered();

            var panel = new StackPanel { MinWidth = 420 };
            panel.Children.Add(new TextBlock
            {
                Text = "勾选要加载的项目，可以同时选几个；都不勾就是全部停掉。切换会先停掉当前全部设备（含手工建的）再按新项目重建。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            });
            var boxes = new List<(CheckBox Box, string Name, string Path)>();
            foreach (var (name, path) in ProjectSet.Available())
            {
                var box = new CheckBox
                {
                    Content = Describe(name, path),
                    ToolTip = path,
                    Margin = new Thickness(0, 3, 0, 3),
                    IsChecked = loaded.Count > 0 ? loaded.Contains(Path.GetFullPath(path)) : remembered.Contains(name)
                };
                panel.Children.Add(box);
                boxes.Add((box, name, path));
            }
            if (boxes.Count == 0)
            {
                panel.Children.Add(new TextBlock { Text = $"没有项目：{Path.Combine(AppContext.BaseDirectory, "config")} 下没有带 project.json 的子目录" });
            }
            var dialog = new Wpf.Ui.Controls.MessageBox
            {
                Owner = owner,
                Title = "选择项目",
                Content = panel,
                PrimaryButtonText = "加载",
                CloseButtonText = "取消"
            };
            return await dialog.ShowDialogAsync() == Wpf.Ui.Controls.MessageBoxResult.Primary
                ? boxes.Where(b => b.Box.IsChecked == true).Select(b => (b.Name, b.Path)).ToList()
                : null;
        }

        /// <summary>目录名 + 说明（没有时写项目名）+ 连的 RCS（appsettings 上两级目录名）；读不了只写目录名</summary>
        private static string Describe(string folder, string path)
        {
            try
            {
                var root = SimProject.ReadConfig(path);
                string name = (string)root["project"], description = (string)root["description"];
                string rcs = ((string)root["rcsAppsettings"])?.Replace('\\', '/').Split('/').Reverse().Skip(2).FirstOrDefault();
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(description))
                {
                    parts.Add(description);
                }
                else if (!string.IsNullOrWhiteSpace(name) && !string.Equals(name, folder, StringComparison.OrdinalIgnoreCase))
                {
                    parts.Add($"项目名 {name}");
                }
                if (!string.IsNullOrWhiteSpace(rcs) && rcs != "..")
                {
                    parts.Add($"RCS {rcs}");
                }
                return parts.Count == 0 ? folder : $"{folder}（{string.Join("，", parts)}）";
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
            {
                return $"{folder}（project.json 读不了：{ex.Message}）";
            }
        }
    }
}

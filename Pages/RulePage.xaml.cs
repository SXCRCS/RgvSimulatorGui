using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Button = System.Windows.Controls.Button;

namespace Kean.Tools.RgvSimulatorGui.Pages
{
    /// <summary>联动规则页：只读规则引擎的状态。每个项目一个引擎（规则不跨项目），这里合起来显示</summary>
    public partial class RulePage : AppPage
    {
        private string _shown = "";

        internal RulePage(PageServices services) : base(services, new NavItemVm("联动规则", "无实例", "设备之间的联动规则：正在跑的实例、当前步骤、在等什么"))
        {
            InitializeComponent();
        }

        private List<(string Name, RuleEngine Engine)> Engines =>
            Session.Projects.Where(p => p.World != null).Select(p => (p.Name, p.World.Engine)).ToList();

        internal override void OnTick()
        {
            var engines = Engines;
            int instances = engines.Sum(e => e.Engine.Instances.Count);
            Nav.Status = engines.Count == 0 ? "未启用" : $"{engines.Sum(e => e.Engine.Rules.Rules.Count)} 条规则 · {instances} 个实例";
            Nav.Led = engines.Count == 0 ? "off" : instances > 0 ? "run" : "ok";
        }

        internal override void Render()
        {
            var engines = Engines;
            var instances = engines.SelectMany(e => e.Engine.Instances).OrderBy(i => i.Id).ToList();
            var alarms = engines.SelectMany(e => e.Engine.RecentAlarms).ToList();
            // 内容没变就不换数据源，免得 250 ms 一刷把选中行和滚动位置顶掉
            string key = string.Join("|", engines.Select(e => e.Name)) + "\n"
                         + string.Join("\n", instances.Select(i => $"{i.Id}|{i.Rule}|{i.Device}|{i.Step}|{i.Waiting}")) + "\n#" + string.Join("\n", alarms);
            if (key == _shown)
            {
                return;
            }
            _shown = key;
            RuleSummaryText.Text = engines.Count == 0 ? "没有加载项目，交互层未启用"
                : string.Join("；", engines.Select(e => $"{e.Name}：{e.Engine.Rules.Rules.Count} 条规则 · {e.Engine.Instances.Count} 个实例")) + $" · 最近告警 {alarms.Count} 条";
            RuleGrid.ItemsSource = instances;
            RuleEmptyHint.Visibility = instances.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            RuleAlarmBox.Text = string.Join(Environment.NewLine, alarms);
            RuleAlarmBox.Visibility = alarms.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            RuleNoAlarmText.Visibility = alarms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}

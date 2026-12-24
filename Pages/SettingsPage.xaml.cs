using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Kean.Tools.RgvSimulatorGui.Pages
{
    /// <summary>设置页：选项目 / 重新加载、5 套多彩主题预设、强调色微调、Modbus 从站绑定的本机地址</summary>
    public partial class SettingsPage : AppPage
    {
        private readonly AppearanceSettings _appearance;
        private bool _syncingTheme;

        internal SettingsPage(PageServices services, AppearanceSettings appearance)
            : base(services, new NavItemVm("设置", "项目 · 主题 · 绑定 IP", "项目（重新读库）、多彩主题预设、Modbus 绑定 IP", SymbolRegular.Settings24))
        {
            InitializeComponent();
            _appearance = appearance;
            IpBox.ItemsSource = BindableAddresses();
            BuildPresetCards();
            BuildSchemePicker();
            appearance.Changed += ShowScheme;
        }

        // ===== 项目 =====

        internal override void OnProjectsChanged()
        {
            var projects = Session.Projects;
            ProjectStatusText.Text = projects.Count == 0
                ? "还没加载项目：点「选择项目」勾选要跑的项目"
                : string.Join(Environment.NewLine, projects.Select(p =>
                    $"{p.Name}：{(p.FromDatabase ? "库" : "快照")}" + (p.SnapshotTime is DateTime time ? $" {time:MM-dd HH:mm}" : "")
                    + $" · {p.Map?.Cells.Count ?? 0} 格 · {p.Devices.Count(d => d.Behavior != null)} 台"));
            ProjectStatusText.ToolTip = string.Join(Environment.NewLine, projects.Select(p => $"{p.Name}：{p.DataSource}"));
        }

        private async void OnPickProjectClick(object sender, RoutedEventArgs e) => await ChooseProjectsAsync();

        private async void OnReloadProjectClick(object sender, RoutedEventArgs e) => await ReloadProjectsAsync();

        internal async Task ReloadProjectsAsync()
        {
            if (Session.Projects.Count == 0)
            {
                await ChooseProjectsAsync();
                return;
            }
            if (await Shell.ConfirmAsync("重新加载项目",
                    $"重新加载地图和设备清单（{string.Join("、", Session.Projects.Select(p => p.Name))}）。快照优先的项目不会连 RCS 库；会先停掉全部设备，继续？", "重新加载"))
            {
                await SwitchAsync(Session.Projects.Select(p => p.FilePath).ToList());
            }
        }

        internal async Task ChooseProjectsAsync()
        {
            if (await ProjectPicker.ShowAsync(Window.GetWindow(this), Session) is { } chosen && await SwitchAsync(chosen.Select(c => c.Path).ToList()))
            {
                Session.Remember(chosen.Select(c => c.Name));
            }
        }

        private async Task<bool> SwitchAsync(IReadOnlyList<string> paths)
        {
            PickProjectBtn.IsEnabled = ReloadProjectBtn.IsEnabled = false;
            try
            {
                var errors = await Session.SwitchAsync(paths);
                if (errors.Count > 0)
                {
                    await new Wpf.Ui.Controls.MessageBox
                    {
                        Owner = Window.GetWindow(this),
                        Title = "项目没有加载",
                        Content = "校验不通过（含跨项目冲突），仍用原来的项目：" + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, errors.Take(15)),
                        CloseButtonText = "知道了"
                    }.ShowDialogAsync();
                    return false;
                }
                await BuildProjectsAsync();
                return true;
            }
            finally
            {
                PickProjectBtn.IsEnabled = ReloadProjectBtn.IsEnabled = true;
            }
        }

        internal async Task BuildProjectsAsync()
        {
            if (TryGetBindAddress(out var address))
            {
                await Session.BuildAsync(address);
            }
        }

        // ===== 多彩主题预览卡 =====

        private void BuildPresetCards()
        {
            var cardStyle = (Style)FindResource("ThemePreviewCard");
            foreach (var preset in AppearanceSettings.Presets)
            {
                var preview = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Height = 58,
                    Background = new SolidColorBrush(preset.CanvasBg),
                    BorderBrush = new SolidColorBrush(preset.CardBorder),
                    BorderThickness = new Thickness(1),
                    ClipToBounds = true
                };
                var layout = new Grid();
                layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) });
                layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

                var miniBar = new Border
                {
                    Background = new SolidColorBrush(preset.ChromeBg),
                    BorderBrush = new SolidColorBrush(preset.CardBorder),
                    BorderThickness = new Thickness(0, 0, 0, 1)
                };
                var barDots = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                barDots.Children.Add(new System.Windows.Shapes.Ellipse { Width = 5, Height = 5, Fill = new SolidColorBrush(preset.Accent), Margin = new Thickness(0, 0, 5, 0) });
                barDots.Children.Add(new Border { Width = 22, Height = 7, CornerRadius = new CornerRadius(3.5), Background = new SolidColorBrush(preset.PillBg), Margin = new Thickness(0, 0, 4, 0) });
                barDots.Children.Add(new Border { Width = 14, Height = 4, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(preset.PlotBorder), Margin = new Thickness(0, 0, 3, 0) });
                barDots.Children.Add(new Border { Width = 14, Height = 4, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(preset.PlotBorder) });
                miniBar.Child = barDots;
                layout.Children.Add(miniBar);

                var tiles = new Grid { Margin = new Thickness(5) };
                Grid.SetRow(tiles, 1);
                tiles.ColumnDefinitions.Add(new ColumnDefinition());
                tiles.ColumnDefinitions.Add(new ColumnDefinition());
                tiles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });

                tiles.Children.Add(MiniCard(preset.CardBg, preset.CardBorder, preset.Accent, 0));
                tiles.Children.Add(MiniCard(preset.CardBg, preset.CardBorder, Color.FromRgb(0x1E, 0x8E, 0x3E), 1));
                var plot = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Background = new SolidColorBrush(preset.PlotBg),
                    BorderBrush = new SolidColorBrush(preset.PlotBorder),
                    BorderThickness = new Thickness(1)
                };
                Grid.SetColumn(plot, 2);
                tiles.Children.Add(plot);
                layout.Children.Add(tiles);
                preview.Child = layout;

                var stack = new StackPanel();
                stack.Children.Add(preview);
                var title = new TextBlock { Text = preset.Name, FontWeight = FontWeights.SemiBold, FontSize = 12.5, Margin = new Thickness(2, 6, 0, 1) };
                title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                var sub = new TextBlock { Text = preset.Subtitle, FontSize = 10.5, Margin = new Thickness(2, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
                sub.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                stack.Children.Add(title);
                stack.Children.Add(sub);

                var card = new RadioButton { Style = cardStyle, Tag = preset, Content = stack };
                card.Checked += (_, _) =>
                {
                    if (!_syncingTheme)
                    {
                        _appearance.SelectPreset(preset);
                    }
                };
                PresetPanel.Children.Add(card);
            }

            static Border MiniCard(Color bg, Color border, Color dot, int col)
            {
                var b = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Background = new SolidColorBrush(bg),
                    BorderBrush = new SolidColorBrush(border),
                    BorderThickness = new Thickness(1),
                    Margin = new Thickness(0, 0, 4, 0),
                    Padding = new Thickness(4)
                };
                b.Child = new System.Windows.Shapes.Ellipse
                {
                    Width = 5,
                    Height = 5,
                    Fill = new SolidColorBrush(dot),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top
                };
                Grid.SetColumn(b, col);
                return b;
            }
        }

        private void BuildSchemePicker()
        {
            foreach (var scheme in AppearanceSettings.Schemes)
            {
                var swatch = new RadioButton
                {
                    Style = (Style)FindResource("Swatch"),
                    Tag = scheme,
                    ToolTip = scheme.Name,
                    Background = new SolidColorBrush(scheme.Color ?? ApplicationAccentColorManager.GetColorizationColor())
                };
                AutomationProperties.SetName(swatch, scheme.Name);
                if (scheme.Color == null)
                {
                    swatch.Content = new TextBlock { Text = "A", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.White };
                }
                swatch.Checked += (_, _) =>
                {
                    if (!_syncingTheme)
                    {
                        _appearance.Select(scheme);
                    }
                };
                SchemePanel.Children.Add(swatch);
            }
        }

        private void ShowScheme()
        {
            _syncingTheme = true;
            foreach (RadioButton card in PresetPanel.Children)
            {
                card.IsChecked = ReferenceEquals(card.Tag, _appearance.Preset);
            }
            foreach (RadioButton swatch in SchemePanel.Children)
            {
                swatch.IsChecked = ReferenceEquals(swatch.Tag, _appearance.Scheme);
            }
            _syncingTheme = false;
            SchemeNameText.Text = $"{_appearance.Preset.Name} · {_appearance.Scheme.Name}";
        }

        // ===== Modbus 绑定 IP =====

        internal bool TryGetBindAddress(out IPAddress address)
        {
            string text = (IpBox.Text ?? "").Trim();
            if (IPAddress.TryParse(text.Length > 0 ? text : "0.0.0.0", out address))
            {
                return true;
            }
            Log($"绑定 IP「{IpBox.Text}」不合法（左侧「设置」页的 Modbus 绑定 IP）");
            return false;
        }

        private List<string> BindableAddresses()
        {
            var list = new List<string> { "0.0.0.0", "127.0.0.1" };
            try
            {
                var detected = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up)
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                    .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    .Select(a => a.Address.ToString())
                    .Where(ip => ip != "0.0.0.0" && ip != "127.0.0.1")
                    .Distinct()
                    .OrderBy(ip => ip, NaturalComparer.Instance);
                list.AddRange(detected);
            }
            catch (NetworkInformationException ex)
            {
                Log($"取不到本机网卡列表：{ex.Message}（绑定 IP 可以手工填）");
            }
            return list;
        }
    }
}

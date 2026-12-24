using Kean.Tools.RgvSimulatorGui.Pages;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Wpf.Ui.Controls;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 主窗口外壳：顶部一体化指挥栏、全仓总览驾驶舱、可折叠底部面板（选中设备操作 / 日志）、250 ms 界面定时器。
    /// </summary>
    public partial class MainWindow : FluentWindow, IShell
    {
        private readonly AppLog _log;
        private readonly DeviceFleet _fleet;
        private readonly ProjectSession _session;
        private readonly AppearanceSettings _appearance;
        private readonly Automation _automation;
        private readonly SettingsPage _settings;
        private readonly OverviewPage _overviewPage;
        private readonly ConveyorPage _conveyorPage;
        private readonly IReadOnlyList<DevicePage> _devicePages;
        private readonly IReadOnlyList<AppPage> _pages;
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
        private AppPage _current;

        private bool _preferOps = true;
        private bool _syncingTabs;
        private bool _bottomCollapsed;
        private double _lastBottomHeight = 216;

        internal MainWindow(AppLog log, DeviceFleet fleet, ProjectSession session, JsonObject scenario, int controlPort)
        {
            _log = log;
            _fleet = fleet;
            _session = session;
            InitializeComponent();
            log.Written += OnLogWritten;
            _appearance = new AppearanceSettings(log.Write);

            var services = new PageServices(fleet, session, this);
            var carPage = new CarPage(services);
            var hfflPage = new HfflPage(services);
            var galaxisPage = new GalaxisPage(services);
            var shuttlePage = new ShuttlePage(services);
            var hoistPage = new HoistPage(services);
            _conveyorPage = new ConveyorPage(services);
            var scannerPage = new ScannerPage(services);
            var fieldPage = new FieldPage(services);
            var rulePage = new RulePage(services);
            _overviewPage = new OverviewPage(services, _conveyorPage, galaxisPage, shuttlePage, hoistPage, carPage, hfflPage, scannerPage, rulePage);
            _settings = new SettingsPage(services, _appearance);

            _devicePages = new DevicePage[] { _conveyorPage, galaxisPage, shuttlePage, hoistPage, scannerPage, carPage, hfflPage };
            var tools = new AppPage[] { rulePage, fieldPage };
            _pages = new AppPage[] { _overviewPage }.Concat(_devicePages).Concat(tools).Append(_settings).ToList();
            _automation = new Automation(_devicePages, Dispatcher, log.Write);

            foreach (var page in _pages)
            {
                page.Visibility = Visibility.Collapsed;
                PageHost.Children.Add(page);
                page.Nav.PropertyChanged += (_, e) => OnNavChanged(page, e);
            }
            OverviewNav.Content = _overviewPage.Nav;
            DeviceNav.ItemsSource = _devicePages.Select(p => p.Nav);
            ToolNav.ItemsSource = tools.Select(p => p.Nav);
            _overviewPage.Nav.IsSelected = true;

            fleet.Changed += OnFleetChanged;
            session.Changed += OnProjectsChanged;
            _conveyorPage.AutoFeeder.Changed += RefreshAutoFeedPill;
            _appearance.Changed += UpdateThemeChrome;
            _timer.Tick += (_, _) => OnTick();
            Loaded += async (_, _) => await OnLoadedAsync(scenario, controlPort);
            Closing += (_, _) =>
            {
                _timer.Stop();
                _automation.Dispose();
                _conveyorPage.AutoFeeder.Dispose();
                _fleet.StopAll();
            };
        }

        private void UpdateThemeChrome()
        {
            var preset = _appearance.Preset;
            ThemeDot.Fill = new System.Windows.Media.SolidColorBrush(preset.Accent);
            ThemeNameLabel.Text = preset.Name;
        }

        private void OnThemeMenuClick(object sender, RoutedEventArgs e)
        {
            var menu = new ContextMenu();
            foreach (var preset in AppearanceSettings.Presets)
            {
                var dot = new System.Windows.Shapes.Ellipse
                {
                    Width = 10,
                    Height = 10,
                    Fill = new System.Windows.Media.SolidColorBrush(preset.Accent)
                };
                var item = new System.Windows.Controls.MenuItem
                {
                    Header = $"{preset.Name}  ·  {preset.Subtitle}",
                    Icon = dot,
                    IsCheckable = true,
                    IsChecked = preset == _appearance.Preset
                };
                item.Click += (_, _) => _appearance.SelectPreset(preset);
                menu.Items.Add(item);
            }
            menu.PlacementTarget = ThemeMenuBtn;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }

        private async Task OnLoadedAsync(JsonObject scenario, int controlPort)
        {
            _appearance.Apply();
            // FluentWindow 首帧后再次确保三层材质画刷生效
            _ = Dispatcher.BeginInvoke(new Action(_appearance.Apply), DispatcherPriority.ContextIdle);
            _log.Write($"日志文件：{_log.FilePath}（窗口里只留最近一段，完整的在这个文件里）");
            _log.Write(Trace.MessageTrace.Enabled
                ? $"报文追踪：{Trace.MessageTrace.Folder}\\日期\\设备号.jsonl（字段表 {Protocol.ProtocolCatalog.Current.Folder}）"
                : "报文追踪已关闭（--no-trace）");
            _session.Open();
            OnFleetChanged();
            _timer.Start();
            if (controlPort > 0)
            {
                _automation.Listen(controlPort);
            }
            await _settings.BuildProjectsAsync();
            await _automation.RunAsync(scenario);
            if (_session.Projects.Count == 0 && scenario == null && controlPort == 0)
            {
                await Dispatcher.InvokeAsync(_settings.ChooseProjectsAsync, DispatcherPriority.ContextIdle).Task.Unwrap();
            }
        }

        // ===== 刷新 =====

        private void OnFleetChanged()
        {
            foreach (var page in _pages)
            {
                page.OnFleetChanged();
            }
            ApplyNavVisibility();
            Refresh();
        }

        private void OnProjectsChanged()
        {
            foreach (var page in _pages)
            {
                page.OnProjectsChanged();
            }
            RefreshProjectChip();
        }

        private void RefreshProjectChip()
        {
            var projects = _session.Projects;
            if (projects.Count == 0)
            {
                ProjectChipText.Text = "未加载项目";
                ProjectChipBtn.ToolTip = "点击选择并加载项目";
                return;
            }
            ProjectChipText.Text = projects.Count == 1
                ? projects[0].Name
                : $"{projects[0].Name} +{projects.Count - 1}";
            ProjectChipBtn.ToolTip = string.Join(Environment.NewLine, projects.Select(p =>
                $"{p.Name}（{(p.FromDatabase ? "库" : "快照")} · {p.Devices.Count(d => d.Behavior != null)} 台）"))
                + Environment.NewLine + "点击切换项目";
        }

        private void OnTick()
        {
            foreach (var station in _fleet.Stations)
            {
                station.ReportSessions();
            }
            Refresh();
        }

        private void Refresh()
        {
            foreach (var page in _pages)
            {
                page.OnTick();
            }
            ApplyNavVisibility();
            RefreshAutoFeedPill();
            _current.Render();
        }

        private void RefreshAutoFeedPill()
        {
            var feeder = _conveyorPage.AutoFeeder;
            bool on = feeder.MasterEnabled;
            AutoFeedGlobalPill.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (on)
            {
                AutoFeedPillText.Text = feeder.SummaryText;
            }
        }

        /// <summary>顶部仅展示有设备在跑的或当前选中的设备页，未启用协议自动收进「+ 其他协议 ▾」下拉</summary>
        private void ApplyNavVisibility()
        {
            int hiddenCount = 0;
            foreach (var page in _devicePages)
            {
                bool active = page.HasDevices;
                page.Nav.IsActive = active;
                bool show = active || page == _current;
                page.Nav.IsVisible = show;
                if (!show)
                {
                    hiddenCount++;
                }
            }
            OtherProtocolsBtn.Visibility = hiddenCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            OtherProtocolsText.Text = $"+ 其他协议 ({hiddenCount}) ▾";
        }

        private void OnOtherProtocolsClick(object sender, RoutedEventArgs e)
        {
            var inactive = _devicePages.Where(p => !p.HasDevices).ToList();
            if (inactive.Count == 0)
            {
                return;
            }
            var menu = new ContextMenu();
            foreach (var page in inactive)
            {
                var item = new System.Windows.Controls.MenuItem
                {
                    Header = $"{page.Nav.Title}（未启动）",
                    ToolTip = page.Nav.Tip
                };
                item.Click += (_, _) => NavigateToPage(page);
                menu.Items.Add(item);
            }
            menu.PlacementTarget = OtherProtocolsBtn;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }

        // ===== 切页 =====

        private void NavigateToPage(AppPage page)
        {
            if (page == null)
            {
                return;
            }
            if (page == _settings)
            {
                _settings.Nav.IsSelected = true;
                return;
            }
            page.Nav.IsSelected = true;
        }

        private void OnNavChanged(AppPage page, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(NavItemVm.IsSelected) || !page.Nav.IsSelected || page == _current)
            {
                return;
            }
            if (_current != null)
            {
                _current.Visibility = Visibility.Collapsed;
            }
            _current = page;
            page.Visibility = Visibility.Visible;
            OpsContent.Content = (page as DevicePage)?.Ops;
            TabOpsLabel.Text = page.OpsTabTitle;
            SettingsBtn.Appearance = page == _settings ? ControlAppearance.Secondary : ControlAppearance.Transparent;
            ApplyNavVisibility();
            UpdateBottomPanel();
            page.Render();
        }

        // ===== 标题栏与指挥栏快捷操作 =====

        private async void OnProjectChipClick(object sender, RoutedEventArgs e) => await _settings.ChooseProjectsAsync();

        private async void OnQuickReloadClick(object sender, RoutedEventArgs e) => await _settings.ReloadProjectsAsync();

        private void OnAutoFeedPillClick(object sender, RoutedEventArgs e) => _conveyorPage.Nav.IsSelected = true;

        private void OnAutoFeedStopClick(object sender, RoutedEventArgs e) => _conveyorPage.AutoFeeder.MasterEnabled = false;

        private void OnSettingsClick(object sender, RoutedEventArgs e) => _settings.Nav.IsSelected = true;

        // ===== 底部面板：选中设备操作 / 日志 + 一键折叠 =====

        private void OnBottomTabChecked(object sender, RoutedEventArgs e)
        {
            if (_syncingTabs || _current == null)
            {
                return;
            }
            _preferOps = ReferenceEquals(sender, TabOps);
            UpdateBottomPanel();
        }

        private void OnBottomTabMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (_bottomCollapsed)
            {
                SetBottomCollapsed(false);
            }
        }

        private void OnBottomCollapseClick(object sender, RoutedEventArgs e) => SetBottomCollapsed(!_bottomCollapsed);

        private void OnCollapsedPreviewClick(object sender, MouseButtonEventArgs e)
        {
            _preferOps = false;
            SetBottomCollapsed(false);
            UpdateBottomPanel();
        }

        private void SetBottomCollapsed(bool collapsed)
        {
            if (_bottomCollapsed == collapsed)
            {
                return;
            }
            _bottomCollapsed = collapsed;
            if (collapsed)
            {
                if (BottomRow.ActualHeight >= 100)
                {
                    _lastBottomHeight = BottomRow.ActualHeight;
                }
                BottomRow.MinHeight = 0;
                BottomRow.Height = new GridLength(38);
                SplitterRow.Height = new GridLength(6);
                BottomSplitter.Visibility = BottomBody.Visibility = BottomDivider.Visibility = Visibility.Collapsed;
                LogTools.Visibility = Visibility.Collapsed;
                CollapsedLogPreview.Visibility = Visibility.Visible;
                BottomCollapseBtn.Icon = new SymbolIcon { Symbol = SymbolRegular.ChevronUp24 };
            }
            else
            {
                BottomRow.MinHeight = 110;
                BottomRow.Height = new GridLength(Math.Max(140, _lastBottomHeight));
                SplitterRow.Height = new GridLength(10);
                BottomSplitter.Visibility = BottomBody.Visibility = BottomDivider.Visibility = Visibility.Visible;
                CollapsedLogPreview.Visibility = Visibility.Collapsed;
                BottomCollapseBtn.Icon = new SymbolIcon { Symbol = SymbolRegular.ChevronDown24 };
                UpdateBottomPanel();
            }
        }

        private void UpdateBottomPanel()
        {
            bool hasOps = OpsContent.Content != null;
            bool showOps = hasOps && _preferOps;
            _syncingTabs = true;
            TabOps.Visibility = hasOps ? Visibility.Visible : Visibility.Collapsed;
            TabOps.IsChecked = showOps;
            TabLog.IsChecked = !showOps;
            _syncingTabs = false;
            OpsHost.Visibility = showOps ? Visibility.Visible : Visibility.Collapsed;
            LogBox.Visibility = showOps ? Visibility.Collapsed : Visibility.Visible;
            LogTools.Visibility = !_bottomCollapsed && !showOps ? Visibility.Visible : Visibility.Collapsed;
            if (!_bottomCollapsed && !showOps && AutoScrollToggle.IsChecked == true)
            {
                Dispatcher.BeginInvoke(new Action(LogBox.ScrollToEnd), DispatcherPriority.Loaded);
            }
        }

        // ===== 日志 =====

        private void OnLogWritten(string line)
        {
            CollapsedLogPreview.Text = line;
            LogBox.AppendText(line + Environment.NewLine);
            if (LogBox.Text.Length > 300_000)
            {
                LogBox.Text = LogBox.Text[^200_000..];
            }
            if (!_bottomCollapsed && AutoScrollToggle.IsChecked == true)
            {
                LogBox.ScrollToEnd();
            }
        }

        private void OnClearLogClick(object sender, RoutedEventArgs e)
        {
            LogBox.Clear();
            CollapsedLogPreview.Text = "";
        }

        private void OnCopyLogClick(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(LogBox.Text);
            }
            catch (System.Runtime.InteropServices.ExternalException ex)
            {
                _log.Write($"复制日志失败：{ex.Message}");
            }
        }

        // ===== IShell =====

        void IShell.Log(string message) => _log.Write(message);

        bool IShell.TryGetBindAddress(out IPAddress address) => _settings.TryGetBindAddress(out address);

        void IShell.NavigateTo(AppPage page) => NavigateToPage(page);

        async Task<bool> IShell.ConfirmAsync(string title, string message, string okText)
        {
            var box = new Wpf.Ui.Controls.MessageBox
            {
                Owner = this,
                Title = title,
                Content = message,
                PrimaryButtonText = okText,
                CloseButtonText = "取消"
            };
            return await box.ShowDialogAsync() == Wpf.Ui.Controls.MessageBoxResult.Primary;
        }
    }
}

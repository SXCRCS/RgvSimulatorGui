using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Opc.Ua.Configuration;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 一屏式模拟器控制台：左侧切换设备类型（四向车 / 提升机 / 输送线），右侧看并直接改每台设备的反馈，底部是共用日志。
    /// 三类设备共用一个 250ms 的界面定时器：只要还有任何一类在跑，定时器就不停（提升机的生命计数、输送线的完成回写都靠它）。
    /// </summary>
    public partial class MainWindow : FluentWindow
    {
        private readonly ObservableCollection<CarVm> _cars = new();
        private readonly ObservableCollection<HoistVm> _hoists = new();
        private readonly ObservableCollection<ElevatorVm> _elevators = new();   // 标准提升机（OPC），随 OPC 服务器起停
        private readonly ObservableCollection<ConveyorVm> _conveyors = new();
        private List<PlcConveyor> _importedConveyors;                     // 剪贴板导入的设备表；null = 按参数生成
        private readonly List<ConveyorGroup> _conveyorGroups = new();     // 在跑的输送线 OPC 服务器（每个项目 / 端口一台）
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
        private int _appliedStep = 1000, _appliedWorkDur = 1500;

        /// <summary>一台输送线 OPC 服务器（一个端口）和它上面的设备；阶段 6 起按项目 / 端口可以有多台</summary>
        private sealed class ConveyorGroup
        {
            public SimProject Project;              // 归属项目（交互层）；null = 没有项目配置
            public string Label;                    // 界面“项目”列
            public int Port;
            public string Endpoint;
            public int Namespace;                   // 命名空间索引（RCS 要 3）
            public int Sessions;                    // 上一轮的会话数，用来在日志里提示连上 / 断开
            public ConveyorOpcServer Server;
            public ConveyorLine Line;               // 输送线宿主（Core 时钟推进）
            public readonly List<PlcConveyor> Devices = new();
            public readonly List<PassiveHost> Passives = new();   // 同一台 PLC 上的扫码器、安全门（节点挂在这台服务器上）
            public readonly List<OpcDeviceHost<Handshake>> Handshakes = new();   // 同一台 PLC 上的握手型设备（合肥提升机）
            public readonly List<OpcDeviceHost<PlcRgv>> Rgvs = new();           // 同一台 PLC 上的 16 字节穿梭车
            public readonly List<OpcByteHost<PlcElevator>> Elevators = new();   // 同一台 PLC 上的标准提升机（DB2 整块读、DB1 单字节写）
            public readonly List<OpcDeviceHost<SingleShuttle>> SingleShuttles = new(); // 同一台 PLC 上的单工位穿梭车（11001 / 31001）
        }

        private ConveyorGroup GroupOf(PlcConveyor device) => _conveyorGroups.FirstOrDefault(g => g.Devices.Contains(device));

        /// <summary>界面参数框手工建的设备归到哪个项目（第一个有这种设备的项目），用它的地图和交互层</summary>
        private static SimProject ManualProject(string behavior) => ProjectSet.Current?.ProjectFor(behavior);

        private static ICodeMap CarMap => ManualProject("ZhishiRgv")?.Map;

        /// <summary>日志文件（按天一个）：界面上往下滚看不到的老日志都能在这里翻到</summary>
        private static readonly string LogFolder = AppPaths.LogFolder;
        private static readonly string LogFile = System.IO.Path.Combine(LogFolder, $"{DateTime.Now:yyyyMMdd}.log");

        /// <summary>配色方案：Color 为 null 表示跟随 Windows 系统强调色</summary>
        private sealed record AccentScheme(string Key, string Name, Color? Color);

        private static readonly AccentScheme[] Schemes =
        {
            new("cyan", "科技青", Color.FromRgb(0x08, 0x91, 0xB2)),
            new("green", "翠绿", Color.FromRgb(0x10, 0x89, 0x3E)),
            new("teal", "青碧", Color.FromRgb(0x00, 0x82, 0x72)),
            new("olive", "橄榄", Color.FromRgb(0x49, 0x82, 0x05)),
            new("blue", "海蓝", Color.FromRgb(0x00, 0x78, 0xD4)),
            new("purple", "靛紫", Color.FromRgb(0x87, 0x64, 0xB8)),
            new("amber", "琥珀", Color.FromRgb(0xCA, 0x50, 0x10)),
            new("system", "跟随系统", null)
        };

        private static readonly string AppearanceFile = AppPaths.AppearanceFile;

        private AccentScheme _scheme = Schemes[0];
        private ApplicationTheme _theme = ApplicationTheme.Light;

        public MainWindow()
        {
            InitializeComponent();
            // yzc 交互层按项目各建一个：设备启动时登记进自己项目的交互层，规则不跨项目
            InitWorlds();

            IpBox.ItemsSource = BindableAddresses();
            IpBox.Text = "0.0.0.0";
            CarGrid.ItemsSource = _cars;
            HoistGrid.ItemsSource = _hoists;
            ElevatorGrid.ItemsSource = _elevators;
            ConveyorGrid.ItemsSource = _conveyors;
            InitFieldPage();                    // 字段表两栏（MainWindow.Fields.cs）
            InitDashboard();                    // 指标条、小地图（MainWindow.Dashboard.cs）
            CarPicker.ItemsSource = _cars;
            HoistPicker.ItemsSource = _hoists;
            ConveyorPicker.ItemsSource = _conveyors;
            WirePicker(CarPicker, CarGrid);
            WirePicker(HoistPicker, HoistGrid);
            WirePicker(ConveyorPicker, ConveyorGrid);
            InitHffl();                         // OPC 四向车页（MainWindow.Hffl.cs）
            InitGalaxis();                      // 穿梭板 TCP 页（MainWindow.Galaxis.cs）
            InitSingleShuttle();                // 单工位穿梭车页（MainWindow.SingleShuttle.cs）
            InitScanner();                      // 扫码器页（MainWindow.Scanner.cs）
            CarGrid.SelectionChanged += OnSelectionChanged;
            _timer.Tick += (_, __) => OnTick();
            BuildSchemePicker();

            Loaded += (_, __) =>
            {
                LoadAppearance();
                ApplyAppearance();
                UpdateBottomPanel();
                // FluentWindow 加载背景材质时会把强调色刷回系统色，等首帧渲染完再套一次方案
                Dispatcher.BeginInvoke(new Action(ApplyAppearance), DispatcherPriority.ContextIdle);
                ApplyProjectDefaults();   // project.json 的 start 作"初始码值"默认值
                if (Scenario == null)
                {
                    // yzc 不是回放（--scenario）：按各项目的 project.json 自动建好全部设备
                    _ = BuildProjectsAsync();
                }
                if (Projects.Count == 0 && Scenario == null && ControlPort == 0)
                {
                    // yzc 直接启动先不加载项目：界面出来后弹框选（之后在「设置」页随时换、停、多选）
                    Dispatcher.BeginInvoke(new Action(async () => await ChooseProjectsAsync()), DispatcherPriority.ContextIdle);
                }
                Log($"日志文件：{LogFile}（窗口里只留最近一段，完整的在这个文件里）");
                LogProject();
                RefreshProjectStatus();
                Log(Trace.MessageTrace.Enabled
                    ? $"报文追踪：{Trace.MessageTrace.Folder}\\日期\\设备号.jsonl（字段表 {Protocol.ProtocolCatalog.Current?.Folder}）"
                    : "报文追踪已关闭（--no-trace）");
                RefreshStatus();
                _ = StartAutomationAsync();   // --control / --scenario（MainWindow.Control.cs）
            };
            Closing += (_, __) =>
            {
                StopAutomation();
                StopCars();
                StopHffl();
                StopGalaxis();
                StopSingleShuttles();
                StopHoists();
                StopConveyors();
            };
        }

        /// <summary>标题栏的“选车/选设备”下拉：和表格选中行双向同步，选中即滚动定位。</summary>
        private static void WirePicker(ComboBox picker, System.Windows.Controls.DataGrid grid)
        {
            picker.SelectionChanged += (_, __) =>
            {
                if (picker.SelectedItem != null)
                {
                    grid.SelectedItem = picker.SelectedItem;
                    grid.ScrollIntoView(picker.SelectedItem);
                }
            };
            grid.SelectionChanged += (_, __) =>
            {
                if (!ReferenceEquals(picker.SelectedItem, grid.SelectedItem))
                {
                    picker.SelectedItem = grid.SelectedItem;
                }
            };
        }

        private CarVm SelectedCar => CarGrid.SelectedItem as CarVm;

        private HoistVm SelectedHoist => HoistGrid.SelectedItem as HoistVm;

        private ConveyorVm SelectedConveyor => ConveyorGrid.SelectedItem as ConveyorVm;

        // ===== 公共：定时器 / 状态 / 页面切换 / 主题 =====

        /// <summary>输送线行（近百行）只在输送线页显示时刷新；导航状态、指标直接读设备，不靠这些行</summary>
        private void RefreshConveyorRows()
        {
            if (ConveyorPage.Visibility != Visibility.Visible)
            {
                return;
            }
            foreach (var conveyor in _conveyors)
            {
                conveyor.Refresh();
            }
        }

        private void OnTick()
        {
            foreach (var car in _cars)
            {
                car.Refresh();
            }
            // 提升机、输送线由 Core 的 50 ms 时钟推进，这里只刷新界面
            foreach (var hoist in _hoists)
            {
                hoist.Refresh();
            }
            foreach (var elevator in _elevators)
            {
                elevator.Refresh();
            }
            RefreshConveyorRows();
            TickHffl();
            TickGalaxis();
            TickSingleShuttle();
            RefreshScannerRows();
            SampleRates();
            RefreshNavStatus();
            RefreshDashboard();
            RefreshOpsTitle();
            RefreshFieldDevices();
            RefreshFieldValues();
            RefreshRulePanel();
        }

        /// <summary>一节输送线的运行耗时（毫秒），按界面上的参数</summary>
        private int ConveyorRunMs() => Math.Clamp(ParseInt(ConveyorRunBox.Text, 1500), 250, 60000);

        /// <summary>任何一类设备还在跑就保持定时器；全停了才停</summary>
        private void UpdateTimer()
        {
            bool any = _cars.Count > 0 || _hoists.Count > 0 || _conveyorGroups.Count > 0 || _opcGroups.Count > 0 || _galaxisHosts.Count > 0 || _shuttleGroups.Count > 0 || _singleShuttles.Count > 0 || _scanners.Count > 0;
            if (any && !_timer.IsEnabled)
            {
                _timer.Start();
            }
            else if (!any && _timer.IsEnabled)
            {
                _timer.Stop();
            }
        }

        /// <summary>同步按钮可用状态、空表提示、左侧导航上的运行摘要</summary>
        private void RefreshStatus()
        {
            StopBtn.IsEnabled = _cars.Count > 0;
            RemoveCarBtn.IsEnabled = SelectedCar != null;
            OpsPanel.IsEnabled = SelectedCar != null;
            RefreshElevatorRows();
            HoistStartBtn.IsEnabled = _hoists.Count == 0;
            HoistStopBtn.IsEnabled = _hoists.Count > 0;
            ConveyorStartBtn.IsEnabled = _conveyorGroups.Count == 0;
            ConveyorStopBtn.IsEnabled = _conveyorGroups.Count > 0;
            CarEmptyHint.Visibility = _cars.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            HoistEmptyHint.Visibility = _hoists.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ConveyorEmptyHint.Visibility = _conveyors.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ConveyorClearImportBtn.Visibility = _importedConveyors != null ? Visibility.Visible : Visibility.Collapsed;
            ConveyorSourceText.Text = _importedConveyors != null
                ? $"设备表：剪贴板导入的 {_importedConveyors.Count} 台（启动时使用；上面的设备号/台数参数不生效）"
                : "设备表：按上面的参数生成（标签 = DB{写DB}.{偏移}，每台 10 字节）";
            RefreshHfflStatus();
            RefreshGalaxisStatus();
            RefreshSingleShuttleStatus();
            RefreshScannerStatus();
            UpdateTimer();
            RefreshNavStatus();
            RefreshDashboard();
            RefreshOpsTitle();
        }

        private void RefreshNavStatus()
        {
            CarNavStatus.Text = Summary(_cars.Count, _cars.Count(c => c.IsConnected), _cars.Select(c => c.Port));
            HoistNavStatus.Text = _elevators.Count > 0
                ? $"{_elevators.Count} 台 · {_elevators.Count(h => h.IsConnected)} 已连 · {_elevators.Min(h => h.Device)}-{_elevators.Max(h => h.Device)}"
                : Summary(_hoists.Count, _hoists.Count(h => h.IsConnected), _hoists.Select(h => h.Port));
            RefreshHfflNavStatus();
            RefreshGalaxisNavStatus();
            RefreshSingleShuttleNavStatus();
            RefreshScannerNavStatus();
            RefreshNavLeds();
            var worlds = Worlds().ToList();
            RuleNavStatus.Text = worlds.Count == 0 ? "未启用" : $"{worlds.Sum(w => w.Engine.Rules.Rules.Count)} 条规则 · {worlds.Sum(w => w.Engine.Instances.Count)} 个实例";
            int totalSessions = _conveyorGroups.Sum(g => g.Server.SessionCount);
            ConveyorNavStatus.Text = _conveyorGroups.Count == 0
                ? (_importedConveyors != null ? $"未启动 · 已导入 {_importedConveyors.Count} 台" : "未启动")
                : $"{_conveyors.Count} 节 · {_conveyors.Count(c => c.State == 1)} 运行 · {_conveyors.Count(c => c.HasCargo)} 有货 · 会话 {totalSessions}";
            if (_conveyorGroups.Count > 0)
            {
                ConveyorEndpointText.Text = "运行中 · " + string.Join("；", _conveyorGroups.Select(g => $"{g.Label} {g.Endpoint} · ns={g.Namespace} · 会话 {g.Server.SessionCount}"));
            }
            foreach (var group in _conveyorGroups)
            {
                // 会话数变化就在日志里说一声：对面连上/断开能一眼看到，省得猜"到底有没有订阅"
                int sessions = group.Server.SessionCount;
                if (sessions != group.Sessions)
                {
                    int before = group.Sessions;
                    group.Sessions = sessions;
                    Log(sessions switch
                    {
                        0 => $"输送线 OPC {group.Endpoint}：会话已全部断开（原有 {before} 个）",
                        var s when s > before => $"输送线 OPC {group.Endpoint}：有客户端连上（会话 {s}）",
                        _ => $"输送线 OPC {group.Endpoint}：有客户端断开，还剩 {sessions} 个会话"
                    });
                }
            }

            static string Summary(int count, int connected, IEnumerable<int> ports)
            {
                if (count == 0)
                {
                    return "未启动";
                }
                var list = ports.ToList();
                int min = list.Min(), max = list.Max();
                return $"{count} 台 · {connected} 已连 · {(min == max ? $"{min}" : $"{min}-{max}")}";
            }
        }

        private void OnNavChecked(object sender, RoutedEventArgs e)
        {
            if (CarPage == null || sender is not FrameworkElement nav)
            {
                return; // InitializeComponent 期间页面还没建好
            }
            var page = nav.Tag as string;
            _page = page;
            CarPage.Visibility = page == "car" ? Visibility.Visible : Visibility.Collapsed;
            HfflPage.Visibility = page == "hffl" ? Visibility.Visible : Visibility.Collapsed;
            GalaxisPage.Visibility = page == "galaxis" ? Visibility.Visible : Visibility.Collapsed;
            ShuttlePage.Visibility = page == "shuttle" ? Visibility.Visible : Visibility.Collapsed;
            ScannerPage.Visibility = page == "scanner" ? Visibility.Visible : Visibility.Collapsed;
            HoistPage.Visibility = page == "hoist" ? Visibility.Visible : Visibility.Collapsed;
            ConveyorPage.Visibility = page == "conveyor" ? Visibility.Visible : Visibility.Collapsed;
            FieldPage.Visibility = page == "fields" ? Visibility.Visible : Visibility.Collapsed;
            RulePage.Visibility = page == "rules" ? Visibility.Visible : Visibility.Collapsed;
            SettingsPage.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;
            UpdateBottomPanel();
            // 切过去马上刷一次，不等下一拍定时器
            RefreshConveyorRows();
            RefreshScannerRows();
            RefreshDashboard();
            RefreshFieldDevices();
            RefreshFieldValues();
            RefreshRulePanel();
        }

        // ===== 底部面板：选中车操作 / 日志 两个页签 =====

        /// <summary>当前页（导航项的 Tag）</summary>
        private string _page = "car";

        /// <summary>用户上次点的是不是「选中车操作」页签；只有四向车两页有操作区，其他页一律显示日志</summary>
        private bool _preferOps = true;

        private bool _syncingTabs;

        private void OnBottomTabChecked(object sender, RoutedEventArgs e)
        {
            if (_syncingTabs || OpsHost == null)
            {
                return; // InitializeComponent 期间或代码里同步页签时
            }
            _preferOps = ReferenceEquals(sender, TabOps);
            UpdateBottomPanel();
        }

        private void UpdateBottomPanel()
        {
            if (OpsHost == null)
            {
                return;
            }
            bool hasOps = _page is "car" or "hffl" or "galaxis" or "shuttle";
            bool showOps = hasOps && _preferOps;
            _syncingTabs = true;
            TabOps.Visibility = hasOps ? Visibility.Visible : Visibility.Collapsed;
            TabOps.IsChecked = showOps;
            TabLog.IsChecked = !showOps;
            _syncingTabs = false;
            OpsHost.Visibility = showOps ? Visibility.Visible : Visibility.Collapsed;
            OpsPanel.Visibility = _page == "car" ? Visibility.Visible : Visibility.Collapsed;
            HfflOpsPanel.Visibility = _page == "hffl" ? Visibility.Visible : Visibility.Collapsed;
            GalaxisOpsPanel.Visibility = _page == "galaxis" ? Visibility.Visible : Visibility.Collapsed;
            ShuttleOpsPanel.Visibility = _page == "shuttle" ? Visibility.Visible : Visibility.Collapsed;
            LogBox.Visibility = showOps ? Visibility.Collapsed : Visibility.Visible;
            LogTools.Visibility = showOps ? Visibility.Collapsed : Visibility.Visible;
            if (!showOps && AutoScrollToggle.IsChecked == true)
            {
                // 刚显示出来时还没排版，等排完再滚到最新一行
                Dispatcher.BeginInvoke(new Action(LogBox.ScrollToEnd), DispatcherPriority.Loaded);
            }
        }

        // ===== 外观：亮/暗 + 配色方案（记在 %LocalAppData%\RgvSimulatorGui\appearance.txt，下次打开沿用）=====

        private void OnThemeClick(object sender, RoutedEventArgs e)
        {
            _theme = _theme == ApplicationTheme.Dark ? ApplicationTheme.Light : ApplicationTheme.Dark;
            ApplyAppearance();
            SaveAppearance();
        }

        /// <summary>左下角的色板：每个方案一个圆点</summary>
        private void BuildSchemePicker()
        {
            foreach (var scheme in Schemes)
            {
                var swatch = new RadioButton
                {
                    Style = (Style)FindResource("Swatch"),
                    Tag = scheme,
                    ToolTip = scheme.Name,
                    Background = new SolidColorBrush(scheme.Color ?? ApplicationAccentColorManager.GetColorizationColor())
                };
                if (scheme.Color == null)
                {
                    // 跟随系统：圆点里画个小 A，和固定配色区分开
                    swatch.Content = new System.Windows.Controls.TextBlock { Text = "A", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.White };
                }
                swatch.Checked += (sender, _) =>
                {
                    var picked = (AccentScheme)((FrameworkElement)sender).Tag;
                    if (picked == _scheme)
                    {
                        return;
                    }
                    _scheme = picked;
                    ApplyAppearance();
                    SaveAppearance();
                };
                SchemePanel.Children.Add(swatch);
            }
        }

        private void ApplyAppearance()
        {
            // 先换亮/暗（自定义配色时不让它把强调色改回系统色），再按亮/暗套一遍方案主色——暗色下 WPF-UI 会自动取更亮的色阶
            ApplicationThemeManager.Apply(_theme, WindowBackdropType.Mica, _scheme.Color == null);
            if (_scheme.Color is Color accent)
            {
                ApplicationAccentColorManager.Apply(accent, _theme, false, false);
            }
            // 表格选中行：方案主色的淡色底（不再给整窗叠主色，背景交给 Mica）
            var tint = _scheme.Color ?? ApplicationAccentColorManager.SystemAccent;
            Application.Current.Resources["RowSelectedBrush"] = new SolidColorBrush(
                Color.FromArgb(_theme == ApplicationTheme.Dark ? (byte)0x38 : (byte)0x1F, tint.R, tint.G, tint.B));
            // 深色导航的选中态：主色往白色调亮一些（深底上才看得清），亮条用它、选中底色用它的半透明渐变
            var bright = Color.FromRgb((byte)(tint.R + (255 - tint.R) * 0.35), (byte)(tint.G + (255 - tint.G) * 0.35), (byte)(tint.B + (255 - tint.B) * 0.35));
            Application.Current.Resources["NavAccentBrush"] = new SolidColorBrush(bright);
            Application.Current.Resources["NavSelectedBrush"] = new LinearGradientBrush(
                Color.FromArgb(0x33, bright.R, bright.G, bright.B), Color.FromArgb(0x00, bright.R, bright.G, bright.B), new Point(0, 0), new Point(1, 0));
            // 指标条第一格：主色由深到浅的渐变
            Application.Current.Resources["KpiAccentBrush"] = new LinearGradientBrush(
                Color.FromRgb((byte)(tint.R * 0.78), (byte)(tint.G * 0.78), (byte)(tint.B * 0.78)), tint, new Point(0, 0), new Point(1, 1));
            ThemeBtn.Icon = new SymbolIcon { Symbol = _theme == ApplicationTheme.Dark ? SymbolRegular.WeatherSunny24 : SymbolRegular.WeatherMoon24 };
            SchemeNameText.Text = $"{_scheme.Name} · {(_theme == ApplicationTheme.Dark ? "暗" : "亮")}";
            foreach (RadioButton swatch in SchemePanel.Children)
            {
                swatch.IsChecked = ReferenceEquals(swatch.Tag, _scheme);
            }
        }

        /// <summary>读上次的外观；没有记录时：科技青 + 跟随系统的亮/暗</summary>
        private void LoadAppearance()
        {
            _theme = ApplicationThemeManager.GetSystemTheme() == SystemTheme.Dark ? ApplicationTheme.Dark : ApplicationTheme.Light;
            try
            {
                if (!System.IO.File.Exists(AppearanceFile))
                {
                    return;
                }
                foreach (var line in System.IO.File.ReadAllLines(AppearanceFile))
                {
                    var pair = line.Split('=', 2);
                    if (pair.Length != 2)
                    {
                        continue;
                    }
                    if (pair[0] == "accent")   // 旧版的 scheme= 不再读：默认改成科技青
                    {
                        _scheme = Schemes.FirstOrDefault(x => x.Key == pair[1].Trim()) ?? _scheme;
                    }
                    else if (pair[0] == "theme" && Enum.TryParse(pair[1].Trim(), out ApplicationTheme theme) && theme is ApplicationTheme.Light or ApplicationTheme.Dark)
                    {
                        _theme = theme;
                    }
                }
            }
            catch
            {
                // 读不到就用默认外观
            }
        }

        private void SaveAppearance()
        {
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(AppearanceFile));
                System.IO.File.WriteAllLines(AppearanceFile, new[] { $"accent={_scheme.Key}", $"theme={_theme}" });
            }
            catch
            {
                // 外观记不住不影响使用
            }
        }

        /// <summary>WPF-UI 风格的确认框（替代系统 MessageBox）</summary>
        private async Task<bool> ConfirmAsync(string title, string message, string okText)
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

        private bool TryGetBindAddress(out IPAddress address)
        {
            var text = (IpBox.Text ?? "").Trim();
            if (IPAddress.TryParse(text.Length > 0 ? text : "0.0.0.0", out address))
            {
                return true;
            }
            Log($"绑定 IP「{IpBox.Text}」不合法（左侧「设置」页的 Modbus 绑定 IP）");
            return false;
        }

        // ===== 四向车：启停 =====

        private async void OnStartClick(object sender, RoutedEventArgs e)
        {
            if (_cars.Count > 0 &&
                !await ConfirmAsync("按参数重建", $"当前有 {_cars.Count} 台车在跑。启动会先全部停掉，再按参数重建，继续？", "重建"))
            {
                return;
            }
            StartCars();
        }

        private void OnStopClick(object sender, RoutedEventArgs e) => StopCars();

        private void StartCars()
        {
            if (!TryGetBindAddress(out var address))
            {
                return;
            }
            StopCars();

            int count = Math.Clamp(ParseInt(CountBox.Text, 3), 1, 13);
            int firstPort = Math.Clamp(ParseInt(PortBox.Text, 504), 1, 65535);
            byte unit = (byte)Math.Clamp(ParseInt(UnitBox.Text, 1), 1, 247);
            var locations = EnsureLocations(ParseLocationList(LocationsBox.Text), count);

            for (int i = 0; i < count && i < locations.Count; i++)
            {
                AddCar(1001 + i, address, firstPort + i, unit, locations[i], ManualProject("ZhishiRgv"), manual: true);
            }

            if (_cars.Count > 0)
            {
                CarGrid.SelectedIndex = 0;
            }
            RefreshStatus();
        }

        private void StopCars()
        {
            foreach (var car in _cars)
            {
                car.Host.World?.Unregister(car.Device);
                car.Host.Dispose();
                car.Slave.Dispose();
            }
            if (_cars.Count > 0)
            {
                Log($"已停止 {_cars.Count} 台车，端口已释放");
            }
            _cars.Clear();
            RefreshStatus();
        }

        /// <summary>
        /// 起一台车并加进表格；失败返回 null，已启动的车不受影响。
        /// project：用它的地图和交互层；manual = 界面参数框 / --scenario 建的（时长取参数框），否则按 project.json 的 params
        /// </summary>
        private CarVm AddCar(int device, IPAddress address, int port, byte unit, ushort location, SimProject project, bool manual, Protocol.ProtocolTable table = null)
        {
            var map = project?.Map;
            // yzc 车的初始位置不在货位地图上：这台车拒绝启动
            if (map == null || !map.TryLocate(location, 0, out _))
            {
                Log($"车{device} 初始码值 {location} 不在货位地图上，拒绝启动");
                return null;
            }
            table ??= Protocol.ProtocolCatalog.Current.ZhishiRgv;
            var slave = new ModbusTcpSlave(port, unit, address);
            slave.AttachTrace(Trace.DeviceTracer.Create(device, table, project?.Name));
            var parameters = manual ? null : project.ParamsOf("ZhishiRgv");
            var rgv = new ZhishiRgv(device, map, Log)
            {
                StepMs = Math.Clamp(ParamInt(parameters, "stepMs", ParseInt(StepBox.Text, 1000)), 10, 60000),
                WorkMs = Math.Clamp(ParamInt(parameters, "workMs", ParseInt(WorkDurBox.Text, 1500)), 0, 60000),
                BusyHoldMs = ParamInt(parameters, "busyHoldMs", _carBusyHoldMs)
            };
            rgv.SetLocation(location);
            // yzc 智世车：写入覆盖 update 才交给行为类受理
            var host = new ModbusDeviceHost<ZhishiRgv>(device, table, rgv, slave, "update", SimClock.Shared, Log, project?.Name) { World = project?.World };
            try
            {
                host.Start();
            }
            catch (Exception ex)
            {
                Log($"车{device} 绑定 {address}:{port} 失败：{ex.Message}（端口被占用？）");
                host.Dispose();
                slave.Dispose();
                return null;
            }

            var car = new CarVm(device, address.ToString(), port, unit, host, Log) { Project = ProjectLabel(project, manual) };
            project?.World?.Register(host);
            _cars.Add(car);
            Log($"车{device} 已启动（{car.Project}）：{address}:{port} 站号 {unit} 码值 {location}（{car.CellCode}）");
            RefreshStatus();
            return car;
        }

        /// <summary>单独加一台：车号取最大值 +1，端口按车号顺延，不动已在跑的车</summary>
        private void OnAddCarClick(object sender, RoutedEventArgs e)
        {
            if (!TryGetBindAddress(out var address))
            {
                return;
            }
            int device = _cars.Count == 0 ? 1001 : _cars.Max(c => c.Device) + 1;
            int firstPort = Math.Clamp(ParseInt(PortBox.Text, 504), 1, 65535);
            // 端口跟车号走：以已在跑的最小车号为基准，保持"车号差 = 端口差"；没有车时才用起始端口
            int anchorDevice = _cars.Count == 0 ? 1001 : _cars.Min(c => c.Device);
            int anchorPort = _cars.Count == 0 ? firstPort : _cars.First(c => c.Device == anchorDevice).Port;
            int port = anchorPort + (device - anchorDevice);
            if (_cars.Any(c => c.Port == port))
            {
                port = _cars.Max(c => c.Port) + 1;
                Log($"端口 {anchorPort + (device - anchorDevice)} 已被占用，车{device} 改用 {port}");
            }
            byte unit = (byte)Math.Clamp(ParseInt(UnitBox.Text, 1), 1, 247);
            var locations = EnsureLocations(ParseLocationList(LocationsBox.Text), _cars.Count + 1);
            ushort location = locations[Math.Min(_cars.Count, locations.Count - 1)];

            var car = AddCar(device, address, port, unit, location, ManualProject("ZhishiRgv"), manual: true);
            if (car != null)
            {
                CarGrid.SelectedItem = car;
                CarGrid.ScrollIntoView(car);
                Log($"车号↔端口：车{device} ↔ 端口 {port}（以车{anchorDevice}/{anchorPort} 为基准顺延）");
            }
        }

        /// <summary>停掉并移除选中那台，端口立即释放，其余车照旧</summary>
        private void OnRemoveCarClick(object sender, RoutedEventArgs e)
        {
            var car = SelectedCar;
            if (car == null)
            {
                Log("先在车辆状态里选中一行");
                return;
            }
            int index = _cars.IndexOf(car);
            _cars.Remove(car);
            car.Host.World?.Unregister(car.Device);
            car.Host.Dispose();
            car.Slave.Dispose();
            Log($"车{car.Device} 已移除，端口 {car.Port} 已释放");
            if (_cars.Count > 0)
            {
                CarGrid.SelectedIndex = Math.Min(index, _cars.Count - 1);
            }
            RefreshStatus();
        }

        // ===== 四向车：选中车操作 =====

        private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SelectedCar is CarVm car)
            {
                PositionBox.Text = car.Location.ToString();
            }
            RefreshStatus();
        }

        private void RefreshOpsTitle()
        {
            OpsTitle.Text = SelectedCar is CarVm car
                ? $"车 {car.Device} · 货位 {car.CellCode} · 码值 {car.Location} · {car.Ip}:{car.Port}"
                : "选中车操作（先在上表选中一行）";
            RefreshHfflOpsTitle();
            RefreshSingleShuttleOpsTitle();
        }

        private void OnSetPositionClick(object sender, RoutedEventArgs e)
        {
            var car = SelectedCar;
            if (car == null)
            {
                Log("先在车辆状态里选中一行");
                return;
            }
            if (!int.TryParse(PositionBox.Text.Trim(), out var value))
            {
                Log("位置码值要填数字");
                return;
            }
            if (((ICodeMap)car.Host.World?.Map ?? CarMap)?.TryLocate(value, 0, out _) != true)
            {
                Log($"码值 {value} 不在货位地图上（货位会显示为 ?），仍按要求写入");
            }
            car.Location = value;
        }

        private void OnPositionKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                OnSetPositionClick(sender, e);
            }
        }

        private void OnCarActionClick(object sender, RoutedEventArgs e)
        {
            var car = SelectedCar;
            if (car == null)
            {
                Log("先在车辆状态里选中一行");
                return;
            }
            CarAction(car, (sender as Button)?.Tag as string);
        }

        /// <summary>选中车面板上的按钮（界面点、控制口注入都走这里）</summary>
        private void CarAction(CarVm car, string tag)
        {
            switch (tag)
            {
                case "work1":
                    car.Work = true;
                    break;
                case "work0":
                    car.Work = false;
                    break;
                case "fault":
                    car.WarnType = 1;
                    car.WarnCode = 101;
                    break;
                case "clear":
                    car.WarnType = 0;
                    car.WarnCode = 0;
                    break;
                case "drop":
                    car.Slave.DropClients();
                    Log($"车{car.Device} 已断开全部连接（模拟 PLC 主动断开）");
                    break;
                case "mute":
                    car.Slave.Mute = true;
                    Log($"车{car.Device} 静默：收到请求不应答");
                    break;
                case "resume":
                    car.Slave.Mute = false;
                    Log($"车{car.Device} 恢复正常应答");
                    break;
                case "dropresp":
                    car.Slave.DropResponses = 1;
                    Log($"车{car.Device} 下一个请求不应答（模拟丢包）");
                    break;
                case "delayresp":
                    car.Slave.DelayNextResponse = 1000;
                    Log($"车{car.Device} 下一个响应延迟 1000ms");
                    break;
            }
        }

        /// <summary>每格 / work 时长：回车或离开输入框时才应用，避免边打字边生效、刷一串日志</summary>
        private void OnDurationCommit(object sender, RoutedEventArgs e) => ApplyDurations();

        private void OnDurationKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                ApplyDurations();
            }
        }

        private void ApplyDurations()
        {
            int step = Math.Clamp(ParseInt(StepBox.Text, 1000), 10, 60000);
            int workDuration = Math.Clamp(ParseInt(WorkDurBox.Text, 1500), 0, 60000);
            StepBox.Text = step.ToString();
            WorkDurBox.Text = workDuration.ToString();
            if (_cars.Count == 0 || (step == _appliedStep && workDuration == _appliedWorkDur))
            {
                return;
            }
            foreach (var car in _cars)
            {
                car.Host.Update(c =>
                {
                    c.StepMs = step;
                    c.WorkMs = workDuration;
                });
            }
            _appliedStep = step;
            _appliedWorkDur = workDuration;
            Log($"时长已应用到 {_cars.Count} 台车：{step}ms/格，{workDuration}ms/work");
        }

        // ===== 输送线（OPC UA 服务器，节点 ns=3;s={连接名}.{标签}）=====

        private async void OnConveyorStartClick(object sender, RoutedEventArgs e) => await StartConveyorsAsync();

        private void OnConveyorStopClick(object sender, RoutedEventArgs e) => StopConveyors();

        /// <summary>界面「启动」：停掉全部输送线服务器，按参数（或导入的设备表）起一台</summary>
        private async Task StartConveyorsAsync()
        {
            StopConveyors();
            List<PlcConveyor> template;
            if (_importedConveyors != null)
            {
                template = _importedConveyors;
            }
            else
            {
                int startId = Math.Clamp(ParseInt(ConveyorStartIdBox.Text, 12001), 1, 999999);
                int count = Math.Clamp(ParseInt(ConveyorCountBox.Text, 23), 1, 500);
                int offset = Math.Max(0, ParseInt(ConveyorOffsetBox.Text, 0));
                int db = Math.Clamp(ParseInt(ConveyorDbBox.Text, 1), 1, 999);
                string server = (ConveyorServerBox.Text ?? "").Trim();
                if (server.Length == 0)
                {
                    Log("连接名不能为空（对应 appsettings 的 Connections:OpcUa:{名字}）");
                    return;
                }
                template = BuildConveyors(server, startId, count, offset, db);
            }
            int port = Math.Clamp(ParseInt(ConveyorPortBox.Text, 55100), 1, 65535);
            var project = ManualProject("PlcConveyor");
            await StartConveyorGroupAsync(project, ProjectLabel(project, true), null, port, template, ConveyorRunMs());
        }

        /// <summary>
        /// 起一台输送线 OPC 服务器（一个端口），挂上这些设备，登记进项目的交互层。
        /// traceProject：追踪文件名里的项目名（手工建的为 null）。失败返回 null（原因写日志）
        /// </summary>
        private async Task<ConveyorGroup> StartConveyorGroupAsync(SimProject project, string label, string traceProject, int port,
            IEnumerable<PlcConveyor> template, int runMs, IReadOnlyList<OpcFrameEndpoint> extra = null)
        {
            // 每次启动都用新对象：运行态（状态/指令号/写次数）从零开始，导入的设备表本身不被改动
            var group = new ConveyorGroup { Project = project, Label = label, Port = port, Endpoint = $"opc.tcp://127.0.0.1:{port}" };
            group.Devices.AddRange(template.Select(t => new PlcConveyor
            {
                DeviceId = t.DeviceId,
                Project = traceProject,
                Server = t.Server,
                ReadTag = t.ReadTag,
                WriteTag = t.WriteTag,
                NodeTemplate = t.NodeTemplate,
                Next = t.Next,
                RunMs = runMs,
                TakeAwayMs = t.TakeAwayMs,
                Table = t.Table ?? Protocol.ProtocolCatalog.Current.PlcConveyor
            }));

            string pkiRoot = AppPaths.PkiRoot;
            var config = ConveyorOpcServer.BuildConfiguration(port, pkiRoot);
            ConveyorStartBtn.IsEnabled = false;
            group.Server = await TryStartConveyorServerAsync(config, pkiRoot, group.Devices, extra, port);
            // RCS 侧把命名空间索引硬编码成 3，节点不落在 ns=3 就是 BadNodeIdUnknown；没落到就重启一次再试
            if (group.Server != null && group.Server.NodeManager.ConveyorNamespaceIndex != 3)
            {
                int bad = group.Server.NodeManager.ConveyorNamespaceIndex;
                Log($"命名空间索引落在 ns={bad}（RCS 要 3），重启一次 OPC 服务器再试……");
                try { group.Server.Stop(); } catch { }
                group.Server = await TryStartConveyorServerAsync(config, pkiRoot, group.Devices, extra, port);
            }
            if (group.Server == null)
            {
                RefreshStatus();
                return null;
            }

            // yzc 输送线的运行、交下一节、经提升机换层都由 Core 时钟 + 交互规则推进；OPC 服务器只搬帧
            var opcServer = group.Server;
            group.Line = new ConveyorLine(group.Devices, d => opcServer.NodeManager?.PushReadValue(d), SimClock.Shared, project?.World, Log);
            var line = group.Line;
            if (_conveyorGroups.Count == 0)
            {
                _conveyors.Clear();   // 去掉导入预览
            }
            _conveyorGroups.Add(group);
            foreach (var device in group.Devices)
            {
                _conveyors.Add(new ConveyorVm(device, Log,
                    change => line.Update(device, change),
                    (d, bytes) => HandleConveyorCommand(d, bytes)) { Project = label });
                opcServer.NodeManager.PushReadValue(device);
            }
            group.Line.Start();
            int ns = group.Namespace = opcServer.NodeManager.ConveyorNamespaceIndex;
            string endpoint = group.Endpoint;
            Log($"输送线已启动（{label}）：{endpoint}，{group.Devices.Count} 台" + (extra?.Count > 0 ? $"，另挂节点 {extra.Count} 组（被动设备、握手型设备、PlcRgv、PlcElevator）" : "") + $"，命名空间索引 ns={ns}");
            // RCS 侧是按设备表里的 server 名去取地址、再按节点模板拼 ns=3;s=… 订阅的，这里把该填的东西直白打出来
            if (group.Devices.Count > 0)
            {
                var first = group.Devices[0];
                var writer = group.Devices.FirstOrDefault(d => d.WriteNodeId != null);
                Log($"RCS 的 appsettings.json 要有：Connections:OpcUa:{first.Server} = {endpoint}（设备表里这些设备的 server 参数也必须是 {first.Server}）");
                Log($"RCS 订阅的节点：ns={ns};s={first.ReadNodeId}" + (writer != null ? $"（写如 ns={ns};s={writer.WriteNodeId}）" : "（都没有下行标签）")
                    + $"；有下行的 {group.Devices.Count(d => d.WriteNodeId != null)} / {group.Devices.Count} 台");
            }
            Log($"命名空间表：{opcServer.NodeManager.DescribeNamespaces()}");
            if (ns != 3)
            {
                Log($"注意：命名空间索引不是 3，RCS 侧 OPC_NAMESPACE_INDEX 对不上，取节点会报 BadNodeIdUnknown。点「停止」再「启动」一次通常能落到 3");
            }
            RefreshStatus();
            return group;
        }

        /// <summary>起一次 OPC 服务器；失败记日志，返回 null</summary>
        private async Task<ConveyorOpcServer> TryStartConveyorServerAsync(Opc.Ua.ApplicationConfiguration config, string pkiRoot,
            List<PlcConveyor> devices, IReadOnlyList<OpcFrameEndpoint> extra, int port)
        {
            ConveyorOpcServer server = null;
            try
            {
                var app = new ApplicationInstance
                {
                    ApplicationName = config.ApplicationName,
                    ApplicationType = Opc.Ua.ApplicationType.Server,
                    ApplicationConfiguration = config
                };
                if (!await app.CheckApplicationInstanceCertificate(false, 2048))
                {
                    Log("OPC 应用证书创建失败，输送线未启动");
                    return null;
                }
                if (config.ApplicationUri != ConveyorOpcServer.ApplicationUriValue)
                {
                    // 本机 pki 里可能还躺着更早版本生成的证书（那时的应用 URI 就是输送线命名空间），
                    // ApplicationInstance 会把配置里的 ApplicationUri 同步成证书里的值；一旦和节点命名空间同名，
                    // 命名空间表 1 位就被顶掉，节点落到 ns=1，RCS 那边就取不到了。这里把旧证书删掉重生成。
                    Log($"提示：证书里的应用 URI 是 {config.ApplicationUri}，与配置的 {ConveyorOpcServer.ApplicationUriValue} 不一致（旧版本留下的），删掉旧证书重新生成");
                    config.ApplicationUri = ConveyorOpcServer.ApplicationUriValue;
                    DeleteOwnCertificateFiles(pkiRoot);
                    await app.CheckApplicationInstanceCertificate(false, 2048);
                    config.ApplicationUri = ConveyorOpcServer.ApplicationUriValue;
                }
                config.CertificateValidator.CertificateValidation += (_, args) => args.Accept = true;
                server = new ConveyorOpcServer(devices, extra);
                server.Start(config);
                server.NodeManager.CommandReceived += OnConveyorCommand;
                return server;
            }
            catch (Exception ex)
            {
                // 栈经常只给一句 "Unexpected error starting application"，真正的原因在 InnerException 里
                string hint = ex.InnerException?.Message ?? "";
                if (ex.InnerException?.InnerException != null)
                {
                    hint += " → " + ex.InnerException.InnerException.Message;
                }
                Log($"OPC 服务器启动失败：{ex.Message}（端口 {port} 被占用？）" + (hint.Length > 0 ? $"，原因：{hint}" : ""));
                try { server?.Stop(); } catch { }
                return null;
            }
        }

        /// <summary>删掉输送线自己那套自签名证书（只动 <c>pki\own</c> 下本模拟器的两个文件），下次会按当前配置重建</summary>
        private static void DeleteOwnCertificateFiles(string pkiRoot)
        {
            foreach (var dir in new[] { System.IO.Path.Combine(pkiRoot, "own", "certs"), System.IO.Path.Combine(pkiRoot, "own", "private") })
            {
                if (!System.IO.Directory.Exists(dir))
                {
                    continue;
                }
                foreach (var file in System.IO.Directory.GetFiles(dir, "RgvSimulatorGuiConveyor*"))
                {
                    try { System.IO.File.Delete(file); } catch { }
                }
            }
        }

        /// <summary>停全部输送线 OPC 服务器、清运行态；导入的设备表保留（下次启动还用它）</summary>
        private void StopConveyors()
        {
            bool wasRunning = _conveyorGroups.Count > 0;
            foreach (var group in _conveyorGroups)
            {
                try { group.Server.NodeManager.CommandReceived -= OnConveyorCommand; } catch { }
                try { group.Server.Stop(); } catch { }
                group.Line?.Dispose();           // 从交互层注销：进行中的交接作废，规则引擎会释放提升机
                DetachPassives(group.Passives);
                DetachHandshakes(group.Handshakes);
                foreach (var host in group.Rgvs)
                {
                    host.World?.Unregister(host.Device);
                    host.Dispose();
                }
                foreach (var host in group.Elevators)
                {
                    host.World?.Unregister(host.Device);
                    host.Dispose();
                }
                DetachSingleShuttles(group.SingleShuttles);
            }
            _conveyorGroups.Clear();
            _conveyors.Clear();
            ConveyorEndpointText.Text = "输送线设备";
            if (wasRunning)
            {
                Log("输送线 OPC 服务器已停止");
            }
            ShowImportedPreview();
            RefreshStatus();
        }

        /// <summary>没在跑时，把导入的设备表先列出来给人核对</summary>
        private void ShowImportedPreview()
        {
            if (_conveyorGroups.Count > 0 || _importedConveyors == null)
            {
                return;
            }
            _conveyors.Clear();
            foreach (var device in _importedConveyors)
            {
                _conveyors.Add(new ConveyorVm(device, Log));
            }
        }

        /// <summary>WCS 往写节点写命令（OPC 服务器线程）：转回界面线程再处理，避免和定时器同时改设备状态</summary>
        private void OnConveyorCommand(PlcConveyor device, byte[] frame)
        {
            var copy = (byte[])frame.Clone();
            Dispatcher.BeginInvoke(new Action(() => HandleConveyorCommand(device, copy)));
        }

        /// <summary>解析 10 字节报文并开始"运行"（状态在输送线锁里改，改完推帧）</summary>
        private void HandleConveyorCommand(PlcConveyor device, byte[] frame)
        {
            var group = GroupOf(device);
            var line = group?.Line;
            if (line == null)
            {
                return; // 服务器已停 / 已重启，旧设备的命令丢掉
            }
            device.Writes++;
            device.LastWrite = string.Join(",", frame);
            device.LastWrittenBytes = (byte[])frame.Clone();
            group.Server?.NodeManager?.PushWriteValue(device);   // 手工改的写区也要反映到节点上
            // yzc 按字段表解命令（缺省 plc-conveyor-10b，口径见 ConveyorAbstractDriver.EncodeOutput）：标志位 2 = 应答
            var layout = (device.Table ?? Protocol.ProtocolCatalog.Current.PlcConveyor).Command;
            var command = layout.Decode(Pad(frame, layout.FrameBytes));
            if (frame.Length == 0 || command.Int("header") == 2)
            {
                HandleConveyorAck(group, device);
                return;
            }
            if (frame.Length < layout.FrameBytes - 2)
            {
                Log($"[输送线{device.DeviceId}] 报文只有 {frame.Length} 字节（应为 {layout.FrameBytes}），忽略：{device.LastWrite}");
                return;
            }
            int type = (int)command.Int("type");
            int instruction = (int)command.Int("number");
            int destination = (int)command.Int("destination");
            string rejected = null;
            line.Update(device, () => rejected = device.Start(type, instruction, destination));
            if (rejected != null)
            {
                Log($"[输送线{device.DeviceId}] 收到 WCS 命令：{ConveyorTypeText(type)}、指令号 {instruction}、目标 {destination}，不接收：{rejected}");
                return;
            }
            Log($"[输送线{device.DeviceId}] 收到 WCS 命令：{ConveyorTypeText(type)}、指令号 {instruction}、目标 " +
                $"{(destination > 0 ? destination.ToString() : "未指定")}，本机{(device.HasCargo ? "有货 → 运行中" : "没货 → 等货送来")}");
        }

        /// <summary>
        /// WCS 应答（标志位 2）：报完成后 RCS 写应答，PLC 收到后清掉这次任务在 DB 区的内容——
        /// 反馈区（DB2）的状态、指令号、方向、目标清零，写区（DB1）的命令清零；有货位按光电保持（货还在这节上）。
        /// 不在完成状态时收到的应答（重复应答等）只记日志，不动数据。
        /// </summary>
        private void HandleConveyorAck(ConveyorGroup group, PlcConveyor device)
        {
            var instruction = device.Instruction;
            bool done = false;
            group.Line.Update(device, () => done = device.Ack());
            if (!done)
            {
                Log($"[输送线{device.DeviceId}] 收到 WCS 应答帧（当前不是完成状态，不处理）");
                return;
            }
            device.LastWrittenBytes = null;
            device.LastWrite = "-";
            group.Server?.NodeManager?.ClearWriteArea(device);
            Log($"[输送线{device.DeviceId}] 收到 WCS 应答 → 清除 DB 区（指令号 {instruction} 的状态、指令号与写区命令），回空闲；有货位保持{(device.HasCargo ? "（有货）" : "")}");
        }

        private static string ConveyorTypeText(int type) => type switch
        {
            1 => "正转 1201",
            2 => "反转 1202",
            6 => "送出 1206",
            _ => $"类型 {type}"
        };

        private void OnConveyorActionClick(object sender, RoutedEventArgs e) =>
            ConveyorAction(SelectedConveyor, (sender as Button)?.Tag as string);

        /// <summary>选中输送线面板上的按钮（界面点、控制口注入都走这里）</summary>
        private void ConveyorAction(ConveyorVm vm, string tag)
        {
            if (vm == null || GroupOf(vm.Device) is not { } group)
            {
                Log("先启动输送线，并在表里选中一行");
                return;
            }
            var device = vm.Device;
            switch (tag)
            {
                case "fault":
                    group.Line.Update(device, device.Fault);
                    Log($"输送线{device.DeviceId} 置故障（状态 30）");
                    break;
                case "clear":
                    group.Line.Update(device, device.ClearFault);
                    Log($"输送线{device.DeviceId} 清故障，回到空闲");
                    break;
                case "load":
                    group.Line.Update(device, () => device.HasCargo = !device.HasCargo);
                    Log($"输送线{device.DeviceId} 有货 → {(device.HasCargo ? "有" : "无")}");
                    break;
            }
            vm.Refresh();
        }

        /// <summary>
        /// 清一台设备的 DB 区，两块可以分开清：
        /// DB2（反馈区 PLC→WCS）= 状态/指令号/有货/方向/目标；DB1（写区 WCS→PLC）= WCS 写进来的命令原文与写次数。
        /// </summary>
        private void ClearConveyorDb(PlcConveyor device, bool writeArea, bool feedbackArea)
        {
            var group = GroupOf(device);
            if (feedbackArea)
            {
                if (group?.Line != null)
                {
                    group.Line.Update(device, device.ClearFeedback);
                }
                else
                {
                    device.ClearFeedback();
                }
            }
            if (writeArea)
            {
                device.Writes = 0;
                device.LastWrite = "-";
                device.LastWrittenBytes = null;
                group?.Server?.NodeManager?.ClearWriteArea(device);
            }
        }

        /// <summary>「清除」按钮：按下拉框选的块清掉表里选中那一节的 DB1（写区）或 DB2（反馈区）</summary>
        private void OnConveyorClearClick(object sender, RoutedEventArgs e)
        {
            if (_conveyorGroups.Count == 0)
            {
                Log("先启动输送线");
                return;
            }
            var vm = SelectedConveyor;
            if (vm == null || GroupOf(vm.Device) == null)
            {
                Log("先启动输送线，并在表里选中一行");
                return;
            }
            string mode = (ClearTargetBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "db1";
            ClearConveyorDb(vm.Device, writeArea: mode == "db1", feedbackArea: mode == "db2");
            vm.Refresh();
            Log($"输送线{vm.Device.DeviceId}：已清除{(mode == "db1" ? "DB1（写区 WCS→PLC）" : "DB2（反馈区 PLC→WCS）")}");
        }

        private static List<PlcConveyor> BuildConveyors(string server, int startId, int count, int offset, int db)
        {
            var list = new List<PlcConveyor>();
            for (int i = 0; i < count; i++)
            {
                int bytes = offset + i * 10;
                list.Add(new PlcConveyor
                {
                    DeviceId = startId + i,
                    Server = server,
                    ReadTag = $"DB{db + 1}.{bytes},b,10",
                    WriteTag = $"DB{db}.{bytes},b,10",
                    Next = i + 1 < count ? startId + i + 1 : 0   // 默认按设备号顺序串起来，表里可以改
                });
            }
            return list;
        }

        /// <summary>从剪贴板导入（Excel 里复制几列直接粘）：设备号[,连接名,读标签,写标签]</summary>
        private async void OnConveyorPasteClick(object sender, RoutedEventArgs e)
        {
            string text;
            try { text = Clipboard.GetText(); }
            catch { text = null; }
            if (string.IsNullOrWhiteSpace(text))
            {
                Log("剪贴板里没有文本。先在 Excel 里复制这几列：设备号 / 连接名 / 读标签 / 写标签（后三列可省）");
                return;
            }

            string defaultServer = (ConveyorServerBox.Text ?? "").Trim();
            int offset = Math.Max(0, ParseInt(ConveyorOffsetBox.Text, 0));
            int db = Math.Clamp(ParseInt(ConveyorDbBox.Text, 1), 1, 999);
            var imported = new List<PlcConveyor>();
            var nodeIds = new HashSet<string>();
            var deviceIds = new HashSet<int>();
            int index = 0, skipped = 0;
            int sharedNodes = 0;
            foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                // Excel 复制出来是 Tab 分隔；标签本身带逗号（DB2.0,b,10），所以有 Tab 时只按 Tab 拆
                var separators = line.Contains('\t') ? new[] { '\t' } : new[] { ',', ';' };
                var parts = line.Split(separators);
                for (int i = 0; i < parts.Length; i++)
                {
                    parts[i] = parts[i].Trim().Trim('"');   // 从 Excel/CSV 里带出来的引号（标签里有逗号时会被加引号）
                }
                if (parts.Length == 0 || !int.TryParse(parts[0].Trim(), out var id))
                {
                    continue;   // 跳过表头/空行
                }
                if (!deviceIds.Add(id))
                {
                    Log($"导入跳过设备 {id}：设备号和前面的行重复");
                    skipped++;
                    continue;
                }
                int bytes = offset + index * 10;
                int next = 0;
                if (parts.Length > 4 && int.TryParse(parts[4], out var parsedNext))
                {
                    next = parsedNext;   // 第 5 列可选：下一节设备号
                }
                var device = new PlcConveyor
                {
                    DeviceId = id,
                    Server = parts.Length > 1 && parts[1].Trim().Length > 0 ? parts[1].Trim() : defaultServer,
                    ReadTag = parts.Length > 2 && parts[2].Trim().Length > 0 ? parts[2].Trim() : $"DB{db + 1}.{bytes},b,10",
                    WriteTag = parts.Length > 3 && parts[3].Trim().Length > 0 ? parts[3].Trim() : $"DB{db}.{bytes},b,10",
                    Next = next
                };
                // 共用节点是允许的（几台设备读同一个标签、或读写用同一个标签，比如扫描器），
                // 节点管理器会按唯一节点 id 建节点，这里只统计一下
                int nodesBefore = nodeIds.Count;
                nodeIds.Add(device.ReadNodeId);
                if (device.WriteNodeId != device.ReadNodeId)
                {
                    nodeIds.Add(device.WriteNodeId);
                }
                if (nodeIds.Count - nodesBefore < (device.WriteNodeId == device.ReadNodeId ? 1 : 2))
                {
                    sharedNodes++;
                }
                imported.Add(device);
                index++;
            }
            if (imported.Count == 0)
            {
                Log("没解析出设备行（第一列要是设备号）");
                return;
            }
            // 没给「下一节」的，按导入顺序串起来（第一行 → 第二行 → …），表里可以随时改
            for (int i = 0; i < imported.Count; i++)
            {
                if (imported[i].Next == 0 && i + 1 < imported.Count)
                {
                    imported[i].Next = imported[i + 1].DeviceId;
                }
            }

            bool wasRunning = _conveyorGroups.Count > 0;
            _importedConveyors = imported;
            Log($"已导入 {imported.Count} 台输送线" + (skipped > 0 ? $"（跳过 {skipped} 行重复）" : "") +
                (sharedNodes > 0 ? $"（{sharedNodes} 台和前面共用节点，正常）" : "") +
                (wasRunning ? "，正在用新表重启 OPC 服务器……" : "，点「启动」开 OPC 服务器"));
            if (wasRunning)
            {
                await StartConveyorsAsync();
            }
            else
            {
                ShowImportedPreview();
                RefreshStatus();
            }
        }

        private void OnConveyorClearImportClick(object sender, RoutedEventArgs e)
        {
            _importedConveyors = null;
            if (_conveyorGroups.Count == 0)
            {
                _conveyors.Clear();
            }
            Log("已丢掉导入的设备表，下次启动按参数生成" + (_conveyorGroups.Count > 0 ? "（当前运行中的服务器不受影响）" : ""));
            RefreshStatus();
        }

        private void OnConveyorExportClick(object sender, RoutedEventArgs e)
        {
            var rows = _conveyors.Count > 0
                ? _conveyors.Select(vm => vm.Device).ToList()
                : BuildConveyors((ConveyorServerBox.Text ?? "").Trim(),
                    Math.Clamp(ParseInt(ConveyorStartIdBox.Text, 12001), 1, 999999),
                    Math.Clamp(ParseInt(ConveyorCountBox.Text, 23), 1, 500),
                    Math.Max(0, ParseInt(ConveyorOffsetBox.Text, 0)),
                    Math.Clamp(ParseInt(ConveyorDbBox.Text, 1), 1, 999));
            var dialog = new Microsoft.Win32.SaveFileDialog { FileName = "输送线设备表.csv", Filter = "CSV 文件|*.csv" };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }
            var text = new System.Text.StringBuilder("设备号,连接名,读标签,写标签" + Environment.NewLine);
            foreach (var device in rows)
            {
                // 标签里本身有逗号（DB2.0,b,10），按 CSV 规则加引号，Excel 打开才不会拆成多列
                text.AppendLine($"{device.DeviceId},{Csv(device.Server)},{Csv(device.ReadTag)},{Csv(device.WriteTag)}");
            }
            try
            {
                System.IO.File.WriteAllText(dialog.FileName, text.ToString(), new System.Text.UTF8Encoding(true));
                Log($"已导出 {rows.Count} 台到 {dialog.FileName}");
            }
            catch (Exception ex)
            {
                Log($"导出失败：{ex.Message}（文件被 Excel 占用？）");
            }

            static string Csv(string value) =>
                value.IndexOfAny(new[] { ',', '"', '\n' }) >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
        }

        // ===== 标准提升机（OPC，按项目设备清单自动建）=====

        /// <summary>表格行跟着在跑的 OPC 宿主走；项目里有标准提升机时，收起 Modbus 提升机的手工启动和参数</summary>
        private void RefreshElevatorRows()
        {
            var running = AllElevators().ToList();
            if (!running.Select(e => e.Host).SequenceEqual(_elevators.Select(e => e.Host)))
            {
                _elevators.Clear();
                foreach (var (label, host, sessions) in running)
                {
                    _elevators.Add(new ElevatorVm(label, host, sessions));
                }
                ElevatorGrid.SelectedIndex = _elevators.Count > 0 ? 0 : -1;
            }
            bool standard = _elevators.Count > 0;
            var modbus = standard && _hoists.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            ElevatorCard.Visibility = standard ? Visibility.Visible : Visibility.Collapsed;
            HoistButtons.Visibility = HoistParams.Visibility = HoistCard.Visibility = modbus;
            HoistSubtitle.Text = standard
                ? "标准提升机 · OPC UA · 整块读 DB2、单字节写 DB1 · 设备和连接取自项目设备清单，随输送线 OPC 服务器起停"
                : "Modbus TCP 从站 · 协议 V2.3 · WCS 写区 46088 起，PLC 反馈区 46138 起 · 设备号从 13001 起";
        }

        private void OnElevatorResetClick(object sender, RoutedEventArgs e)
        {
            if (ElevatorGrid.SelectedItem is ElevatorVm elevator)
            {
                elevator.Host.Update(b => b.OnByteWrite(0, 4));
            }
        }

        // ===== 提升机（Modbus，协议 V2.3）=====

        private void OnHoistStartClick(object sender, RoutedEventArgs e) => StartHoists();

        private void OnHoistStopClick(object sender, RoutedEventArgs e) => StopHoists();

        private void StartHoists()
        {
            if (!TryGetBindAddress(out var address))
            {
                return;
            }
            StopHoists();

            int count = Math.Clamp(ParseInt(HoistCountBox.Text, 2), 1, 8);
            int firstPort = Math.Clamp(ParseInt(HoistPortBox.Text, 502), 1, 65535);
            int layers = Math.Clamp(ParseInt(HoistLayerBox.Text, 3), 1, 20);
            int startLayer = Math.Clamp(ParseInt(HoistStartLayerBox.Text, 1), 1, layers);
            byte unit = (byte)Math.Clamp(ParseInt(HoistUnitBox.Text, 1), 1, 247);

            var project = ManualProject("ZhishiHoist");
            for (int i = 0; i < count; i++)
            {
                AddHoist(13001 + i, address, firstPort + i, unit, layers, startLayer, project, manual: true);
            }

            if (_hoists.Count > 0)
            {
                HoistGrid.SelectedIndex = 0;
                LogDocks(project);
            }
            RefreshStatus();
        }

        /// <summary>起一台提升机并加进表格；失败返回 false（原因写日志）</summary>
        private bool AddHoist(int device, IPAddress address, int port, byte unit, int layers, int startLayer, SimProject project, bool manual, Protocol.ProtocolTable table = null)
        {
            // 提升机行为在 Core（ZhishiHoist，250 ms PLC 扫描），挂在 50 ms 时钟上；从站只搬寄存器
            table ??= Protocol.ProtocolCatalog.Current.ZhishiHoist;
            var slave = new ModbusTcpSlave(port, unit, address);
            slave.AttachTrace(Trace.DeviceTracer.Create(device, table, project?.Name));
            var behavior = new ZhishiHoist(device, layers, startLayer, Log) { LifeCountEnabled = HoistLifeToggle.IsChecked == true };
            // yzc 提升机是扫描型：不按写入触发（triggerField = null），每个扫描周期自己读写区
            var host = new ModbusDeviceHost<ZhishiHoist>(device, table, behavior, slave, null, SimClock.Shared, Log, project?.Name) { World = project?.World };
            try
            {
                host.Start();
            }
            catch (Exception ex)
            {
                Log($"提升机{device} 绑定 {address}:{port} 失败：{ex.Message}（端口被占用？）");
                host.Dispose();
                slave.Dispose();
                return false;
            }
            project?.World?.Register(host);
            _hoists.Add(new HoistVm(device, port, host, Log) { Project = ProjectLabel(project, manual) });
            Log($"提升机{device} 已启动（{ProjectLabel(project, manual)}）：{address}:{port} 站号 {unit}，{layers} 层、当前 {startLayer} 层（写区 {table.Command.Address}、反馈区 {table.Feedback.Address}）");
            return true;
        }

        /// <summary>输送线 PLC 呼叫提升机的对接关系：WCS 给输送线下"起点 → 终点"，两端是同一台提升机的两个对接口时自动交接</summary>
        private void LogDocks(SimProject project)
        {
            if (project?.Docks.Count > 0)
            {
                Log($"提升机对接口（{project.Name} 的 docks）：" + string.Join("；", project.Docks.GroupBy(d => d.Hoist)
                    .Select(g => $"{g.Key}：" + string.Join("、", g.Select(d => $"{d.Tier}层{d.Side} {d.Conveyor}")))));
            }
        }

        private void StopHoists()
        {
            foreach (var hoist in _hoists)
            {
                hoist.Host.World?.Unregister(hoist.Device);   // 进行中的交接作废
                hoist.Host.Dispose();
                hoist.Slave.Dispose();
            }
            if (_hoists.Count > 0)
            {
                Log($"已停止 {_hoists.Count} 台提升机，端口已释放");
            }
            _hoists.Clear();
            RefreshStatus();
        }

        private void OnHoistActionClick(object sender, RoutedEventArgs e)
        {
            var hoist = SelectedHoist;
            if (hoist == null)
            {
                Log("先在提升机表里选中一行");
                return;
            }
            switch ((sender as Button)?.Tag as string)
            {
                case "reset":
                    hoist.Host.SetCommand("sysRest", 1);
                    Log($"提升机{hoist.Device} 复位（模拟 WCS 写 sysRest=1：清报警并解除暂停）");
                    break;
                case "pause":
                    hoist.Host.SetCommand("sysStop", 1);
                    Log($"提升机{hoist.Device} 暂停");
                    break;
                case "resume":
                    hoist.Host.SetCommand("sysStop", 2);
                    Log($"提升机{hoist.Device} 启动信号");
                    break;
            }
        }

        private void OnHoistLifeChanged(object sender, RoutedEventArgs e)
        {
            if (LogBox == null)
            {
                return;
            }
            bool on = HoistLifeToggle.IsChecked == true;
            foreach (var hoist in _hoists)
            {
                hoist.Host.Update(b => b.LifeCountEnabled = on);
            }
            Log($"提升机生命计数：{(on ? "开" : "关（RCS 会在 lifeTimeout 之后判为离线）")}");
        }

        // ===== 工具 =====

        /// <summary>绑定 IP 的候选：0.0.0.0（监听所有网卡）、127.0.0.1（只允许本机）、以及本机各网卡地址</summary>
        private static List<string> BindableAddresses()
        {
            var list = new List<string> { "0.0.0.0", "127.0.0.1" };
            try
            {
                foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                    {
                        continue;
                    }
                    foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                    {
                        var ip = unicast.Address;
                        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !list.Contains(ip.ToString()))
                        {
                            list.Add(ip.ToString());
                        }
                    }
                }
            }
            catch
            {
                // 取不到网卡列表就只用前两个候选
            }
            return list;
        }

        /// <summary>启动时记一下项目配置：每个项目的摘要、数据来源（库 / 快照）、监听端点来源、提示项</summary>
        private void LogProject()
        {
            foreach (var project in ProjectSet.Current?.Projects ?? Array.Empty<SimProject>())
            {
                Log($"{project.Summary()}（{project.FilePath}）");
                Log($"[{project.Name}] 地图和设备清单来自：{project.DataSource}");
                Log(project.AppsettingsPath != null ? $"[{project.Name}] 监听端点取自 {project.AppsettingsPath}" : $"[{project.Name}] 监听端点：没找到 RCS 的 appsettings.json");
                foreach (var warning in project.Warnings)
                {
                    Log($"[{project.Name}] 项目配置提示：{warning}");
                }
            }
        }

        /// <summary>界面“项目”列：项目名；手工建的标“手工”</summary>
        private static string ProjectLabel(SimProject project, bool manual) =>
            manual ? (project == null ? "手工" : $"{project.Name}（手工）") : project?.Name ?? "—";

        /// <summary>project.json params 里的整数参数；没有用缺省值</summary>
        private static int ParamInt(System.Text.Json.Nodes.JsonObject parameters, string name, int fallback) =>
            parameters?[name] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue(out int number) ? number : fallback;

        private static int ParseInt(string text, int fallback) =>
            int.TryParse((text ?? "").Trim(), out var value) ? value : fallback;

        /// <summary>解析"初始码值"输入框：逗号/空格/分号/Tab 分隔，空则默认 8267</summary>
        private static List<ushort> ParseLocationList(string text)
        {
            var values = new List<ushort>();
            foreach (var part in (text ?? "").Split(new[] { ',', '，', ' ', ';', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (ushort.TryParse(part.Trim(), out var value))
                {
                    values.Add(value);
                }
            }
            if (values.Count == 0)
            {
                values.Add(8267);
            }
            return values;
        }

        /// <summary>
        /// 码值列表不足 count 个时自动补齐：从最后一个码值往后 +1，跳过轨道上不存在的码；
        /// 补过就把新列表回写到输入框并记日志（车数改大、点"增加一台" 都走这里）。
        /// </summary>
        private List<ushort> EnsureLocations(List<ushort> values, int count)
        {
            var added = new List<ushort>();
            while (values.Count < count)
            {
                int next = values[^1] + 1;
                while (next <= ushort.MaxValue && CarMap?.TryLocate(next, 0, out _) == false)
                {
                    next++;
                }
                if (next > ushort.MaxValue)
                {
                    break;
                }
                values.Add((ushort)next);
                added.Add((ushort)next);
            }
            if (added.Count > 0)
            {
                LocationsBox.Text = string.Join(",", values);
                Log($"码值不够 {count} 个，已自动补：{string.Join("、", added)}");
            }
            return values;
        }

        /// <summary>车数改大时立刻把码值补齐（运行中不动，避免打乱在跑的车）</summary>
        private void OnCountChanged(object sender, TextChangedEventArgs e)
        {
            if (LocationsBox == null || LogBox == null || _cars.Count > 0)
            {
                return;
            }
            int count = Math.Clamp(ParseInt(CountBox.Text, 3), 1, 13);
            EnsureLocations(ParseLocationList(LocationsBox.Text), count);
        }

        private void OnClearLogClick(object sender, RoutedEventArgs e) => LogBox.Clear();

        private void OnCopyLogClick(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(LogBox.Text);
            }
            catch (Exception ex)
            {
                Log($"复制日志失败：{ex.Message}");
            }
        }

        private void Log(string message)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => Log(message)));
                return;
            }
            string line = $"{DateTime.Now:HH:mm:ss.fff} {message}";
            LogBox.AppendText(line + Environment.NewLine);
            AppendLogFile(line);   // 同一行也写进日志文件，完整日志去文件里翻
            if (LogBox.Text.Length > 300_000)
            {
                LogBox.Text = LogBox.Text[^200_000..];
            }
            if (AutoScrollToggle.IsChecked == true)
            {
                LogBox.ScrollToEnd();
            }
        }

        /// <summary>同一行也写进日志文件，失败不影响界面</summary>
        private static void AppendLogFile(string line)
        {
            try
            {
                System.IO.Directory.CreateDirectory(LogFolder);
                System.IO.File.AppendAllText(LogFile, line + Environment.NewLine);
            }
            catch
            {
                // 写文件失败（权限/占用）不影响模拟器使用
            }
        }

    }
}

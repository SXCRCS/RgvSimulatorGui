using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Kean.Tools.RgvSimulatorGui
{
    internal enum AutoFeedPhase
    {
        Paused,
        Offline,
        HasCargo,
        Busy,
        Fault,
        CountingDown
    }

    /// <summary>单条自动放货规则（一个输送线点位）的视图模型与运行时计数状态</summary>
    internal sealed class AutoFeedRuleVm : INotifyPropertyChanged
    {
        private readonly AutoCargoFeeder _owner;
        private readonly Dictionary<string, object> _shown = new();
        private bool _enabled = true;
        private double _delaySeconds = 2.0;

        // 以下字段由时钟线程写入（或 UI 读），通过锁保护一致快照
        internal readonly object StateLock = new();
        internal AutoFeedPhase Phase = AutoFeedPhase.Paused;
        internal double EmptyElapsedSec;
        internal int TriggerCountInternal;
        internal DateTime? LastTriggeredInternal;

        private string _stateText = "已暂停";
        private string _stateKind = "idle";
        private string _shortStatus = "暂停";
        private string _chipText = "";
        private double _countdownPercent;
        private double _sortOrder = 400_000;
        private int _triggerCount;
        private string _lastTriggeredText = "—";
        private string _delayText = "2";

        public AutoFeedRuleVm(AutoCargoFeeder owner, int deviceId, double delaySeconds, bool enabled = true)
        {
            _owner = owner;
            DeviceId = deviceId;
            _delaySeconds = AutoCargoFeeder.ClampDelay(delaySeconds);
            _delayText = FormatDelay(_delaySeconds);
            _enabled = enabled;
            _chipText = $"{deviceId} · {_delayText}s";
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public int DeviceId { get; }

        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (_enabled == value)
                {
                    return;
                }
                _enabled = value;
                lock (StateLock)
                {
                    EmptyElapsedSec = 0;
                    if (!value)
                    {
                        Phase = AutoFeedPhase.Paused;
                    }
                }
                Raise(nameof(Enabled));
                _owner.OnRuleEdited(this, $"点位 {DeviceId} 自动放货 → {(value ? "启用" : "停用")}");
            }
        }

        public double DelaySeconds
        {
            get => _delaySeconds;
            set
            {
                double clamped = AutoCargoFeeder.ClampDelay(value);
                if (Math.Abs(_delaySeconds - clamped) < 0.001)
                {
                    _delayText = FormatDelay(_delaySeconds);
                    Raise(nameof(DelayText));
                    return;
                }
                _delaySeconds = clamped;
                _delayText = FormatDelay(clamped);
                Raise(nameof(DelaySeconds));
                Raise(nameof(DelayText));
                _owner.OnRuleEdited(this, $"点位 {DeviceId} 走空等待 → {_delayText}s");
            }
        }

        public string DelayText
        {
            get => _delayText;
            set
            {
                if (!double.TryParse((value ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                {
                    Raise(nameof(DelayText));
                    return;
                }
                DelaySeconds = parsed;
            }
        }

        public string StateText => _stateText;
        public string StateKind => _stateKind;
        public string ShortStatus => _shortStatus;
        public string ChipText => _chipText;
        public double CountdownPercent => _countdownPercent;
        public double SortOrder => _sortOrder;
        public int TriggerCount => _triggerCount;
        public string LastTriggeredText => _lastTriggeredText;

        internal void ResetTimer(AutoFeedPhase phase)
        {
            lock (StateLock)
            {
                EmptyElapsedSec = 0;
                Phase = phase;
            }
        }

        internal (AutoFeedPhase Phase, double Elapsed, int Count, DateTime? LastAt) Snapshot()
        {
            lock (StateLock)
            {
                return (Phase, EmptyElapsedSec, TriggerCountInternal, LastTriggeredInternal);
            }
        }

        internal void RefreshUi(bool masterEnabled)
        {
            var (phase, elapsed, count, lastAt) = Snapshot();
            double delay = _delaySeconds;
            if (!masterEnabled || !_enabled)
            {
                phase = AutoFeedPhase.Paused;
            }
            string stateText, stateKind, shortStatus;
            double percent = 0;
            double sortOrder = 400_000;
            switch (phase)
            {
                case AutoFeedPhase.CountingDown:
                    double left = Math.Max(0, delay - elapsed);
                    percent = delay > 0 ? Math.Clamp(elapsed / delay * 100.0, 0, 100) : 100;
                    sortOrder = left;
                    stateText = $"倒计时 {left:0.0}s";
                    shortStatus = $"{left:0.0}s";
                    stateKind = "run";
                    break;
                case AutoFeedPhase.HasCargo:
                    sortOrder = 100_000;
                    stateText = "有货待取";
                    shortStatus = "待取";
                    stateKind = "done";
                    break;
                case AutoFeedPhase.Busy:
                    sortOrder = 200_000;
                    stateText = "运行 / 预约";
                    shortStatus = "忙";
                    stateKind = "wait";
                    break;
                case AutoFeedPhase.Fault:
                    sortOrder = 300_000;
                    stateText = "故障暂停";
                    shortStatus = "故障";
                    stateKind = "fault";
                    break;
                case AutoFeedPhase.Offline:
                    sortOrder = 300_000;
                    stateText = "未启动 / 不存在";
                    shortStatus = "离线";
                    stateKind = "fault";
                    break;
                default:
                    sortOrder = 400_000;
                    stateText = _enabled ? "已暂停" : "已停用";
                    shortStatus = _enabled ? "暂停" : "停用";
                    stateKind = "idle";
                    break;
            }

            _stateText = stateText;
            _stateKind = stateKind;
            _shortStatus = shortStatus;
            _countdownPercent = Math.Round(percent);
            _sortOrder = sortOrder;
            _triggerCount = count;
            _lastTriggeredText = lastAt is DateTime dt ? dt.ToString("HH:mm:ss") : "—";
            _chipText = phase == AutoFeedPhase.CountingDown
                ? $"{DeviceId} · {shortStatus}"
                : $"{DeviceId} · {_delayText}s · {shortStatus}";

            Notify(nameof(StateText), _stateText);
            Notify(nameof(StateKind), _stateKind);
            Notify(nameof(ShortStatus), _shortStatus);
            Notify(nameof(ChipText), _chipText);
            Notify(nameof(CountdownPercent), _countdownPercent);
            Notify(nameof(SortOrder), _sortOrder);
            Notify(nameof(TriggerCount), _triggerCount);
            Notify(nameof(LastTriggeredText), _lastTriggeredText);
        }

        internal static string FormatDelay(double seconds) =>
            Math.Abs(seconds - Math.Round(seconds)) < 0.01 ? $"{seconds:0}" : $"{seconds:0.#}";

        private void Notify(string name, object value)
        {
            if (_shown.TryGetValue(name, out var prev) && Equals(prev, value))
            {
                return;
            }
            _shown[name] = value;
            Raise(name);
        }

        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>
    /// 多点位「货走空后延迟 N 秒自动置有货」引擎：
    /// 挂在 SimClock 50ms 时钟上，只在 !HasCargo &amp;&amp; State==0 &amp;&amp; !Reserved &amp;&amp; !InTransfer 时累计空置时间，
    /// 绝不覆盖已有货或正在运行的点位。锁顺序严格先放自身 _gate 再进 ConveyorLine.Gate，避免死锁。
    /// </summary>
    internal sealed class AutoCargoFeeder : INotifyPropertyChanged, IDisposable
    {
        public const double MinDelaySeconds = 0.2;
        public const double MaxDelaySeconds = 3600.0;
        public const double DefaultInitialDelay = 2.0;

        private readonly SimClock _clock;
        private readonly Action<string> _log;
        private readonly Action<TimeSpan> _tickHandler;
        private readonly object _gate = new();
        private readonly Dictionary<int, (PlcConveyor Device, ConveyorLine Line)> _targets = new();
        private readonly string _configPath = Path.Combine(AppPaths.DataRoot, "autofeed.json");

        private bool _masterEnabled;
        private double _defaultDelaySeconds = DefaultInitialDelay;
        private string _summaryText = "已关闭";
        private int _enabledCount;
        private int _totalTriggers;

        public AutoCargoFeeder(SimClock clock, Action<string> log)
        {
            _clock = clock;
            _log = log ?? (_ => { });
            _tickHandler = OnClockTick;
            Load();
            _clock?.Add(_tickHandler);
        }

        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>状态或配置变化时通知外壳与页面</summary>
        public event Action Changed;

        public ObservableCollection<AutoFeedRuleVm> Rules { get; } = new();

        public bool MasterEnabled
        {
            get => _masterEnabled;
            set
            {
                if (_masterEnabled == value)
                {
                    return;
                }
                if (value)
                {
                    lock (_gate)
                    {
                        if (_targets.Count == 0)
                        {
                            _log("[自动放货] 输送线尚未启动，无法开启自动放货");
                            Raise(nameof(MasterEnabled));
                            return;
                        }
                    }
                    if (Rules.Count == 0)
                    {
                        _log("[自动放货] 请先添加至少一个输送线点位");
                        Raise(nameof(MasterEnabled));
                        return;
                    }
                    if (!Rules.Any(r => r.Enabled))
                    {
                        _log("[自动放货] 当前没有已启用的点位，请至少勾选一个点位");
                        Raise(nameof(MasterEnabled));
                        return;
                    }
                }
                _masterEnabled = value;
                if (!value)
                {
                    ResetAllTimers(AutoFeedPhase.Paused);
                }
                _log(value
                    ? $"[自动放货] 已开启（{Rules.Count(r => r.Enabled)} 个启用点位，默认走空 {AutoFeedRuleVm.FormatDelay(_defaultDelaySeconds)}s 后放货）"
                    : "[自动放货] 已停止");
                Raise(nameof(MasterEnabled));
                RefreshUi();
                Changed?.Invoke();
            }
        }

        public double DefaultDelaySeconds
        {
            get => _defaultDelaySeconds;
            set
            {
                double clamped = ClampDelay(value);
                if (Math.Abs(_defaultDelaySeconds - clamped) < 0.001)
                {
                    return;
                }
                _defaultDelaySeconds = clamped;
                Raise(nameof(DefaultDelaySeconds));
                Save();
            }
        }

        public string SummaryText => _summaryText;
        public int EnabledCount => _enabledCount;
        public int TotalTriggers => _totalTriggers;
        public bool HasRunningConveyors { get { lock (_gate) { return _targets.Count > 0; } } }

        public static double ClampDelay(double seconds) =>
            double.IsNaN(seconds) || double.IsInfinity(seconds)
                ? DefaultInitialDelay
                : Math.Clamp(Math.Round(seconds, 1), MinDelaySeconds, MaxDelaySeconds);

        /// <summary>同步运行中的输送线实例映射；全部停止时自动关掉总开关（保留已配点位）</summary>
        public void BindConveyors(IReadOnlyList<ConveyorVm> conveyors)
        {
            bool stoppedMaster = false;
            lock (_gate)
            {
                _targets.Clear();
                foreach (var vm in conveyors)
                {
                    if (vm.Line != null)
                    {
                        _targets[vm.DeviceId] = (vm.Device, vm.Line);
                    }
                }
                if (_targets.Count == 0 && _masterEnabled)
                {
                    _masterEnabled = false;
                    stoppedMaster = true;
                }
            }
            if (stoppedMaster)
            {
                ResetAllTimers(AutoFeedPhase.Paused);
                _log("[自动放货] 输送线已停止，自动关闭总开关（已保留点位配置）");
                Raise(nameof(MasterEnabled));
            }
            RefreshUi();
            Changed?.Invoke();
        }

        public bool TryGetRule(int deviceId, out AutoFeedRuleVm rule)
        {
            lock (_gate)
            {
                rule = Rules.FirstOrDefault(r => r.DeviceId == deviceId);
                return rule != null;
            }
        }

        private void InsertRuleSorted(AutoFeedRuleVm rule)
        {
            int idx = 0;
            while (idx < Rules.Count && Rules[idx].DeviceId < rule.DeviceId)
            {
                idx++;
            }
            Rules.Insert(idx, rule);
        }

        public int AddPoints(IEnumerable<int> deviceIds, double? delaySeconds = null)
        {
            double delay = ClampDelay(delaySeconds ?? _defaultDelaySeconds);
            var added = new List<int>();
            lock (_gate)
            {
                foreach (int id in deviceIds.Where(id => id > 0).Distinct().OrderBy(id => id))
                {
                    if (Rules.Any(r => r.DeviceId == id))
                    {
                        continue;
                    }
                    InsertRuleSorted(new AutoFeedRuleVm(this, id, delay, enabled: true));
                    added.Add(id);
                }
            }
            if (added.Count > 0)
            {
                Save();
                _log($"[自动放货] 已添加点位：{string.Join("、", added)}（走空 {AutoFeedRuleVm.FormatDelay(delay)}s 后放货）");
                RefreshUi();
                Changed?.Invoke();
            }
            return added.Count;
        }

        public bool RemovePoint(int deviceId)
        {
            AutoFeedRuleVm found;
            lock (_gate)
            {
                found = Rules.FirstOrDefault(r => r.DeviceId == deviceId);
                if (found != null)
                {
                    Rules.Remove(found);
                }
            }
            if (found == null)
            {
                return false;
            }
            if (_masterEnabled && !Rules.Any(r => r.Enabled))
            {
                _masterEnabled = false;
                Raise(nameof(MasterEnabled));
                _log("[自动放货] 已无启用点位，自动关闭总开关");
            }
            Save();
            _log($"[自动放货] 已移除点位 {deviceId}");
            RefreshUi();
            Changed?.Invoke();
            return true;
        }

        public void ClearAll()
        {
            lock (_gate)
            {
                if (Rules.Count == 0)
                {
                    return;
                }
                Rules.Clear();
            }
            if (_masterEnabled)
            {
                _masterEnabled = false;
                Raise(nameof(MasterEnabled));
            }
            Save();
            _log("[自动放货] 已清空全部点位规则");
            RefreshUi();
            Changed?.Invoke();
        }

        public void ApplyDelayToAll(double delaySeconds)
        {
            double clamped = ClampDelay(delaySeconds);
            DefaultDelaySeconds = clamped;
            List<AutoFeedRuleVm> snapshot;
            lock (_gate)
            {
                snapshot = Rules.ToList();
            }
            foreach (var rule in snapshot)
            {
                rule.DelaySeconds = clamped;
            }
            Save();
            _log($"[自动放货] 已将全部 {snapshot.Count} 个点位的走空等待统一设为 {AutoFeedRuleVm.FormatDelay(clamped)}s");
            RefreshUi();
        }

        /// <summary>立即对指定点位（或全部已启用点位）置有货；已有货/忙/故障的跳过不覆盖</summary>
        public int TriggerNow(int? singleDeviceId = null)
        {
            List<(AutoFeedRuleVm Rule, PlcConveyor Device, ConveyorLine Line)> work = new();
            var skipped = new List<string>();
            lock (_gate)
            {
                var rules = singleDeviceId is int id
                    ? Rules.Where(r => r.DeviceId == id).ToList()
                    : Rules.Where(r => r.Enabled).ToList();
                foreach (var rule in rules)
                {
                    if (_targets.TryGetValue(rule.DeviceId, out var target))
                    {
                        work.Add((rule, target.Device, target.Line));
                    }
                    else
                    {
                        skipped.Add($"{rule.DeviceId}(未运行)");
                    }
                }
            }
            int placed = 0;
            foreach (var (rule, device, line) in work)
            {
                string reason = null;
                bool ok = false;
                line.Update(device, () =>
                {
                    if (device.HasCargo)
                    {
                        reason = "已有货";
                    }
                    else if (device.State >= 30)
                    {
                        reason = $"故障{device.State}";
                    }
                    else if (device.State != 0 || device.Reserved || device.InTransfer)
                    {
                        reason = "忙/预约";
                    }
                    else
                    {
                        device.HasCargo = true;
                        ok = true;
                    }
                });
                if (ok)
                {
                    placed++;
                    lock (rule.StateLock)
                    {
                        rule.EmptyElapsedSec = 0;
                        rule.Phase = AutoFeedPhase.HasCargo;
                        rule.TriggerCountInternal++;
                        rule.LastTriggeredInternal = DateTime.Now;
                    }
                }
                else
                {
                    skipped.Add($"{rule.DeviceId}({reason})");
                }
            }
            if (work.Count > 0 || skipped.Count > 0)
            {
                string msg = $"[自动放货] 立即放货：成功 {placed} 个";
                if (skipped.Count > 0)
                {
                    msg += $"，跳过 {string.Join("、", skipped)}";
                }
                _log(msg);
            }
            RefreshUi();
            return placed;
        }

        internal void OnRuleEdited(AutoFeedRuleVm rule, string message)
        {
            Save();
            _log($"[自动放货] {message}");
            if (_masterEnabled && !Rules.Any(r => r.Enabled))
            {
                _masterEnabled = false;
                Raise(nameof(MasterEnabled));
                _log("[自动放货] 已无启用点位，自动关闭总开关");
            }
            RefreshUi();
            Changed?.Invoke();
        }

        /// <summary>由 50ms 全局时钟线程调用：先在自身锁内拍快照，再在锁外逐台进 ConveyorLine.Gate 原子检查与置货</summary>
        private void OnClockTick(TimeSpan elapsed)
        {
            if (!_masterEnabled)
            {
                return;
            }
            List<(AutoFeedRuleVm Rule, int DeviceId, double Delay, (PlcConveyor Device, ConveyorLine Line)? Target)> snapshot;
            lock (_gate)
            {
                if (!_masterEnabled || _targets.Count == 0)
                {
                    return;
                }
                snapshot = Rules
                    .Where(r => r.Enabled)
                    .Select(r => (r, r.DeviceId, r.DelaySeconds, _targets.TryGetValue(r.DeviceId, out var t) ? ((PlcConveyor, ConveyorLine)?)t : null))
                    .ToList();
            }

            double dt = elapsed.TotalSeconds;
            foreach (var (rule, deviceId, delay, target) in snapshot)
            {
                if (target is not { } pair)
                {
                    rule.ResetTimer(AutoFeedPhase.Offline);
                    continue;
                }
                bool triggered = false;
                int countAfter = 0;
                pair.Line.Update(pair.Device, () =>
                {
                    if (pair.Device.HasCargo)
                    {
                        rule.ResetTimer(AutoFeedPhase.HasCargo);
                        return;
                    }
                    if (pair.Device.State >= 30)
                    {
                        rule.ResetTimer(AutoFeedPhase.Fault);
                        return;
                    }
                    if (pair.Device.State != 0 || pair.Device.Reserved || pair.Device.InTransfer)
                    {
                        rule.ResetTimer(AutoFeedPhase.Busy);
                        return;
                    }
                    lock (rule.StateLock)
                    {
                        rule.EmptyElapsedSec += dt;
                        if (rule.EmptyElapsedSec >= delay)
                        {
                            pair.Device.HasCargo = true;
                            rule.EmptyElapsedSec = 0;
                            rule.Phase = AutoFeedPhase.HasCargo;
                            rule.TriggerCountInternal++;
                            rule.LastTriggeredInternal = DateTime.Now;
                            triggered = true;
                            countAfter = rule.TriggerCountInternal;
                        }
                        else
                        {
                            rule.Phase = AutoFeedPhase.CountingDown;
                        }
                    }
                });
                if (triggered)
                {
                    _log($"[自动放货] 输送线 {deviceId} 走空 {AutoFeedRuleVm.FormatDelay(delay)}s → 自动置有货（第 {countAfter} 次）");
                }
            }
        }

        private void ResetAllTimers(AutoFeedPhase phase)
        {
            List<AutoFeedRuleVm> snapshot;
            lock (_gate)
            {
                snapshot = Rules.ToList();
            }
            foreach (var rule in snapshot)
            {
                rule.ResetTimer(phase);
            }
        }

        /// <summary>UI 定时器（250ms）调用：无闪烁同步状态与标题栏汇总文字</summary>
        public void RefreshUi()
        {
            List<AutoFeedRuleVm> snapshot;
            bool master = _masterEnabled;
            lock (_gate)
            {
                snapshot = Rules.ToList();
            }
            int enabled = 0, triggers = 0;
            double? minLeft = null;
            int hasCargo = 0;
            foreach (var rule in snapshot)
            {
                rule.RefreshUi(master);
                if (rule.Enabled)
                {
                    enabled++;
                }
                triggers += rule.TriggerCount;
                if (master && rule.Enabled)
                {
                    var (phase, elapsed, _, _) = rule.Snapshot();
                    if (phase == AutoFeedPhase.CountingDown)
                    {
                        double left = Math.Max(0, rule.DelaySeconds - elapsed);
                        minLeft = minLeft is double cur ? Math.Min(cur, left) : left;
                    }
                    else if (phase == AutoFeedPhase.HasCargo)
                    {
                        hasCargo++;
                    }
                }
            }
            string summary = !master
                ? (snapshot.Count == 0 ? "未配置" : $"已关闭 · {snapshot.Count} 点")
                : minLeft is double next
                    ? $"自动放货 {enabled} 点 · {next:0.0}s"
                    : hasCargo > 0
                        ? $"自动放货 {enabled} 点 · 待取"
                        : $"自动放货 {enabled} 点 · 监测中";

            if (_enabledCount != enabled)
            {
                _enabledCount = enabled;
                Raise(nameof(EnabledCount));
            }
            if (_totalTriggers != triggers)
            {
                _totalTriggers = triggers;
                Raise(nameof(TotalTriggers));
            }
            if (_summaryText != summary)
            {
                _summaryText = summary;
                Raise(nameof(SummaryText));
            }
        }

        private sealed class ConfigDto
        {
            public double DefaultDelaySeconds { get; set; } = DefaultInitialDelay;
            public List<RuleDto> Rules { get; set; } = new();
        }

        private sealed class RuleDto
        {
            public int DeviceId { get; set; }
            public double DelaySeconds { get; set; } = DefaultInitialDelay;
            public bool Enabled { get; set; } = true;
        }

        private void Load()
        {
            try
            {
                if (!File.Exists(_configPath))
                {
                    return;
                }
                var dto = JsonSerializer.Deserialize<ConfigDto>(File.ReadAllText(_configPath), new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
                if (dto == null)
                {
                    return;
                }
                _defaultDelaySeconds = ClampDelay(dto.DefaultDelaySeconds);
                if (dto.Rules != null)
                {
                    foreach (var item in dto.Rules.Where(r => r.DeviceId > 0).DistinctBy(r => r.DeviceId).OrderBy(r => r.DeviceId))
                    {
                        InsertRuleSorted(new AutoFeedRuleVm(this, item.DeviceId, item.DelaySeconds, item.Enabled));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _log($"[自动放货] 配置读取失败，使用默认设置：{ex.Message}");
            }
        }

        private void Save()
        {
            try
            {
                ConfigDto dto;
                lock (_gate)
                {
                    dto = new ConfigDto
                    {
                        DefaultDelaySeconds = _defaultDelaySeconds,
                        Rules = Rules.Select(r => new RuleDto
                        {
                            DeviceId = r.DeviceId,
                            DelaySeconds = r.DelaySeconds,
                            Enabled = r.Enabled
                        }).ToList()
                    };
                }
                Directory.CreateDirectory(AppPaths.DataRoot);
                File.WriteAllText(_configPath, JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log($"[自动放货] 配置保存失败：{ex.Message}");
            }
        }

        public void Dispose()
        {
            _clock?.Remove(_tickHandler);
        }

        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

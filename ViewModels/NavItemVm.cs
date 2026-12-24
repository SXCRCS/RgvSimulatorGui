using System.ComponentModel;
using Wpf.Ui.Controls;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>左侧导航的一项：标题固定，运行摘要和状态灯由页面更新</summary>
    public sealed class NavItemVm : INotifyPropertyChanged
    {
        private string _status, _led = "off", _badge = "";
        private bool _isSelected, _isActive = true, _isVisible = true, _isAutoFeedActive;

        public NavItemVm(string title, string status, string tip = null, SymbolRegular? symbol = null)
        {
            Title = title;
            _status = status;
            Tip = tip;
            Symbol = symbol ?? SymbolRegular.Empty;
            HasLed = symbol == null;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public string Title { get; }

        public string Tip { get; }

        /// <summary>有图标的项不显示状态灯（设置）</summary>
        public SymbolRegular Symbol { get; }

        public bool HasLed { get; }

        public bool HasSymbol => !HasLed;

        /// <summary>标题下面的运行摘要</summary>
        public string Status { get => _status; set => Set(ref _status, value, nameof(Status)); }

        /// <summary>状态灯：off 没启动 / ok 有客户端连着 / warn 在跑但没人连 / run 有设备在动 / bad 有故障</summary>
        public string Led { get => _led; set => Set(ref _led, value, nameof(Led)); }

        public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value, nameof(IsSelected)); }

        /// <summary>右侧数量徽章（空串隐藏）</summary>
        public string Badge { get => _badge; set { if (Set(ref _badge, value ?? "", nameof(Badge))) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasBadge))); } }

        public bool HasBadge => !string.IsNullOrEmpty(_badge);

        /// <summary>是否有在跑设备（未启动的设备页在导航栏里柔和弱化）</summary>
        public bool IsActive { get => _isActive; set => Set(ref _isActive, value, nameof(IsActive)); }

        /// <summary>导航项是否显示（「仅看活跃」过滤）</summary>
        public bool IsVisible { get => _isVisible; set => Set(ref _isVisible, value, nameof(IsVisible)); }

        /// <summary>是否正在自动放货（输送线导航项高亮小标）</summary>
        public bool IsAutoFeedActive { get => _isAutoFeedActive; set => Set(ref _isAutoFeedActive, value, nameof(IsAutoFeedActive)); }

        private bool Set<T>(ref T field, T value, string name)
        {
            if (Equals(field, value))
            {
                return false;
            }
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            return true;
        }
    }
}

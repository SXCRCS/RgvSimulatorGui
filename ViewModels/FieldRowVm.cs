using System;
using System.ComponentModel;
using Kean.Tools.RgvSimulatorGui.Protocol;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>字段表页的一行：字段表里的一个字段（反馈区或命令区）。值只从 Core 读回来；改值经行为类的 <see cref="IFieldEditable"/></summary>
    internal sealed class FieldRowVm : INotifyPropertyChanged
    {
        private readonly Func<string, long, string> _set;   // 返回错误文字，null = 成功
        private string _value = "";

        public FieldRowVm(string section, ProtocolField field, string offset, bool editable, Func<string, long, string> set)
        {
            Section = section;
            Field = field;
            OffsetText = offset;
            Editable = editable && set != null && field.Type is not ("ascii" or "bytes" or "f32" or "f64");
            _set = set;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public string Section { get; }
        public ProtocolField Field { get; }
        public string Name => Field.Name;
        public string TypeText => Field.IsBit ? $"bit{Field.Bit}" : Field.Count > 1 ? $"{Field.Type}[{Field.Count}]" : Field.Type;
        public string Note => Field.Note ?? "";
        public bool Editable { get; }
        public bool ReadOnly => !Editable;

        /// <summary>在报文里的位置：Modbus 是寄存器地址，字节报文是字节偏移；位字段带 .位号</summary>
        public string OffsetText { get; }

        public string ValueTip => Editable ? "改完回车或点别处生效"
            : _value == "—" ? "这台设备的行为没有给这个字段赋值" : null;

        /// <summary>值是否非零且非空/非占位</summary>
        public bool IsNonZero => !string.IsNullOrWhiteSpace(_value) && _value != "0" && _value != "—";

        /// <summary>搜索框与芯片过滤</summary>
        public bool Matches(string keyword, bool onlyEditable = false, bool onlyNonZero = false)
        {
            if (onlyEditable && !Editable)
            {
                return false;
            }
            if (onlyNonZero && !IsNonZero)
            {
                return false;
            }
            return string.IsNullOrEmpty(keyword)
                   || Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                   || Note.Contains(keyword, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>显示的值；可改的行输入十进制整数（bit 字段 0 / 1）</summary>
        public string Value
        {
            get => _value;
            set
            {
                if (!Editable || value == _value)
                {
                    return;
                }
                if (!long.TryParse((value ?? "").Trim(), out var number))
                {
                    Error = $"{Name}：要填整数";
                    Raise(nameof(Value));
                    return;
                }
                Error = _set(Field.Key, number);
                Raise(nameof(Value));
            }
        }

        /// <summary>最近一次手改的错误（空 = 没有），页面底部显示</summary>
        public string Error { get; set; }

        /// <summary>从 Core 读回来的值（只读回显）</summary>
        public void Show(object value)
        {
            string text = value switch
            {
                null => Editable ? "" : "—",
                bool b => b ? "1" : "0",
                byte[] bytes => string.Join(",", bytes),
                _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)
            };
            if (text != _value)
            {
                _value = text;
                Raise(nameof(Value));
                Raise(nameof(ValueTip));
                Raise(nameof(IsNonZero));
            }
        }

        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

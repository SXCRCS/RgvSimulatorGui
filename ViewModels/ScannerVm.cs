using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 扫码器表格行（被动设备，OPC UA 30 字节；读写同一个节点）。
    /// 页面上的“模拟扫码”把条码写到 DB2 第 7 字节起（b6...），并把标志 b0 置 1；RCS 处理后会把 b0 写成 2。
    /// </summary>
    internal sealed class ScannerVm : INotifyPropertyChanged
    {
        private readonly Action<string> _log;
        private readonly Func<int> _sessions;
        private readonly Dictionary<string, object> _shown = new();

        public ScannerVm(PassiveHost host, int device, Action<string> log, Func<int> sessions)
        {
            Host = host;
            Device = device;
            _log = log;
            _sessions = sessions;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public PassiveHost Host { get; }

        public int Device { get; }

        public string Project => Host.Project ?? "";

        public string PickText => $"{Project} · {Device}";

        public string TagSummary => $"{Host.Server} · {Host.ReadTag}";
        public string TagSummarySortKey => NaturalSort.Key(TagSummary);

        public int Sessions => _sessions?.Invoke() ?? 0;

        public bool IsConnected => Sessions > 0;

        public string ConnectionText => IsConnected ? $"已连 {Sessions}" : "未连";

        public byte Flag => Host.Read(b => b.Data.Length > 0 ? b.Data[0] : (byte)0);

        public bool HasFault => false;

        public string StateKind => Flag switch
        {
            1 => "run",
            2 => "done",
            0 => "idle",
            _ => "wait"
        };

        public int StateSort => NaturalSort.StateOrder(StateKind) * 1000 + Flag;

        public string RowTone => StateKind switch
        {
            "run" => "run",
            "done" => "cargo",
            "wait" => "wait",
            _ => ""
        };

        public string StateText => Flag switch
        {
            0 => "空闲",
            1 => "报码中",
            2 => "已应答",
            _ => $"标志 {Flag}"
        };

        public int Size => Host.Read(b => b.Data.Length > 1 ? b.Data[1] : (byte)0);

        public int Weight => Host.Read(b => b.Data.Length < 6 ? 0 :
            (b.Data[2] << 24) | (b.Data[3] << 16) | (b.Data[4] << 8) | b.Data[5]);

        public string BarcodeSortKey => NaturalSort.Key(BarcodeText);

        public string BarcodeText
        {
            get
            {
                string text = Host.Read(b =>
                {
                    if (b.Data.Length <= 6)
                    {
                        return "";
                    }
                    int length = Math.Min(21, b.Data.Length - 6);
                    return Encoding.ASCII.GetString(b.Data, 6, length).Trim('\0', ' ');
                });
                return string.IsNullOrEmpty(text) ? "—" : text;
            }
        }

        public string LastWrite => Host.LastWrite;

        public string LastScan { get; private set; } = "—";

        /// <summary>模拟一次 PLC 报码；返回 null 表示成功，否则是给页面看的原因</summary>
        public string SimulateScan(string barcode)
        {
            barcode = (barcode ?? "").Trim();
            if (barcode.Length == 0)
            {
                return "条码不能为空";
            }
            var ascii = Encoding.ASCII.GetBytes(barcode);
            if (ascii.Length > 19)
            {
                return "条码最多 19 个 ASCII 字符";
            }

            // 上一个条码还在报码中（b0=1）时先落回 0，确保 RCS 能看到下一次上升沿
            if (Host.Read(b => b.Data.Length > 0 && b.Data[0] == 1))
            {
                Host.Update(b =>
                {
                    var frame = (byte[])b.Data.Clone();
                    frame[0] = 0;
                    b.Write(0, frame, Device);
                });
            }

            Host.Update(b =>
            {
                var frame = (byte[])b.Data.Clone();
                if (frame.Length < 7)
                {
                    return;
                }
                frame[0] = 1;
                Array.Clear(frame, 6, frame.Length - 6);
                Array.Copy(ascii, 0, frame, 6, Math.Min(ascii.Length, frame.Length - 6));
                b.Write(0, frame, Device);
            });

            LastScan = $"{DateTime.Now:HH:mm:ss} {barcode}";
            _log?.Invoke($"扫码器 {Device} 模拟扫码 → {barcode}");
            Refresh();
            return null;
        }

        /// <summary>条码字节清零、标志落回空闲</summary>
        public void Clear()
        {
            Host.Update(b =>
            {
                var frame = (byte[])b.Data.Clone();
                if (frame.Length == 0)
                {
                    return;
                }
                frame[0] = 0;
                if (frame.Length > 6)
                {
                    Array.Clear(frame, 6, frame.Length - 6);
                }
                b.Write(0, frame, Device);
            });
            LastScan = "—";
            _log?.Invoke($"扫码器 {Device} 条码已清空");
            Refresh();
        }

        public void Refresh()
        {
            Notify(nameof(Sessions), Sessions);
            Notify(nameof(IsConnected), IsConnected);
            Notify(nameof(ConnectionText), ConnectionText);
            Notify(nameof(Flag), Flag);
            Notify(nameof(StateText), StateText);
            Notify(nameof(StateKind), StateKind);
            Notify(nameof(StateSort), StateSort);
            Notify(nameof(RowTone), RowTone);
            Notify(nameof(Size), Size);
            Notify(nameof(Weight), Weight);
            Notify(nameof(BarcodeText), BarcodeText);
            Notify(nameof(BarcodeSortKey), BarcodeSortKey);
            Notify(nameof(LastWrite), LastWrite);
            Notify(nameof(LastScan), LastScan);
            Notify(nameof(TagSummary), TagSummary);
            Notify(nameof(TagSummarySortKey), TagSummarySortKey);
            Notify(nameof(PickText), PickText);
        }

        private void Notify(string name, object value)
        {
            if (_shown.TryGetValue(name, out var previous) && Equals(previous, value))
            {
                return;
            }
            _shown[name] = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}

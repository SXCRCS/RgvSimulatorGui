using System;
using System.ComponentModel;
using Kean.Tools.RgvSimulatorGui.Rfid;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// RFID 读写器一行（appsettings 的 Connections:Rfid 一项）：连现场真机，点读卡看结果。
    /// </summary>
    internal sealed class RfidVm : INotifyPropertyChanged
    {
        public RfidVm(RfidReaderTester tester, string fieldAddress, string entries)
        {
            Tester = tester;
            FieldAddress = fieldAddress;
            Entries = entries;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public RfidReaderTester Tester { get; }

        public string Project { get; init; } = "";

        /// <summary>读写器名称（如 RFID_1），表格的设备列</summary>
        public string Device => Tester.Name;

        /// <summary>现场地址（IP:端口）</summary>
        public string FieldAddress { get; }

        /// <summary>入口输送线（设备参数 rfid 引用它的）</summary>
        public string Entries { get; }

        public bool IsConnected => Tester.Connected;

        public string LinkText => Tester.Connected ? "已连" : "未连";

        public string LinkKind => Tester.Connected ? "ok" : "fault";

        public bool Reading => Tester.Busy;

        public bool HasFault => false;

        public string StateText => Tester.Busy ? "读卡中" : "空闲";

        public string StateKind => Tester.Busy ? "run" : "idle";

        /// <summary>最近一次读到的标签（ASCII，如 T00028）；没读到为“—”</summary>
        public string LastTag { get; private set; } = "";

        /// <summary>最近一次结果说明：天线、RSSI、耗时，或失败原因</summary>
        public string LastResult { get; private set; } = "";

        /// <summary>最近一次天线前读到的全部标签</summary>
        public string AllTags { get; private set; } = "";

        public string LastTime { get; private set; } = "";

        /// <summary>成功 / 总次数</summary>
        public string Counts => $"{Ok} / {Total}";

        private int Ok, Total;

        public void Record(RfidReadOutcome outcome)
        {
            Total++;
            LastTime = DateTime.Now.ToString("HH:mm:ss");
            if (outcome.Success)
            {
                Ok++;
                LastTag = outcome.Text;
                LastResult = $"天线 {outcome.Antenna} · RSSI {outcome.Rssi} · {outcome.Elapsed} ms · 16 进制 {outcome.Epc}";
            }
            else
            {
                LastTag = "—";
                LastResult = outcome.Message;
            }
            AllTags = outcome.All.Count == 0 ? "" : string.Join(", ", outcome.All);
            Refresh();
        }

        public void Refresh()
        {
            foreach (var name in new[]
            {
                nameof(IsConnected), nameof(LinkText), nameof(LinkKind), nameof(Reading), nameof(StateText), nameof(StateKind),
                nameof(LastTag), nameof(LastResult), nameof(AllTags), nameof(LastTime), nameof(Counts)
            })
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            }
        }
    }
}

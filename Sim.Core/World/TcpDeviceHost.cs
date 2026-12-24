using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.Trace;
using Kean.Tools.RgvSimulatorGui.Transport;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;

namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>
    /// 自定义 TCP 设备宿主（GALAXIS 穿梭板这一类“车主动推心跳”的协议）：
    /// 车是客户端，连 RCS 的服务端；每 HeartbeatMs 按行为类的 Fill 编一帧心跳推给 RCS（报文号 1–255 循环）；
    /// RCS 发来的帧：报文号 ≠ 0 是心跳回复，报文号 = 0 是新任务（解码后交给行为类）。
    /// 连着但超过 LostTimeoutMs 没收到心跳回复 → 报“失联”（日志 + 追踪 warn + 界面红灯），回复恢复后自动解除。
    /// </summary>
    /// <remarks>
    /// 收到的帧在 socket 线程排队，由时钟线程在下一次推进里（锁内）处理，和 OPC 宿主一样不在 socket 线程里拿设备锁。
    /// 心跳只按周期发：手改状态不立即推送（真车也是 500 ms 一帧）。
    /// </remarks>
    internal sealed class TcpDeviceHost<TBehavior> : DeviceHost<TBehavior> where TBehavior : IDeviceBehavior
    {
        private readonly ConcurrentQueue<byte[]> _pending = new();
        private readonly DeviceTracer _tracer;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly HashSet<int> _lengthWarned = new();
        private long _nextBeatMs, _lastAckMs, _connectedMs;
        private int _seq;
        private volatile bool _justConnected;

        /// <param name="protocolDevice">帧里的车上设备号（u8，1–255）；0 = 用 RCS 设备号的低字节</param>
        public TcpDeviceHost(int device, ProtocolTable table, TBehavior behavior, string rcsHost, int rcsPort, SimClock clock, Action<string> log, string project = null, int protocolDevice = 0)
            : base(device, table, behavior, clock, log, project)
        {
            if (!table.IsTcp || table.Framing == null)
            {
                throw new ProtocolException($"{table.Name} 不是 tcp 字段表，不能给 TCP 设备用");
            }
            WireDevice = protocolDevice is >= 1 and <= 255 ? protocolDevice : device & 0xFF;
            if (WireDevice == 0)
            {
                WireDevice = 1;
            }
            _tracer = DeviceTracer.Create(device, table, project);
            Client = new TcpFrameClient(rcsHost, rcsPort, table.Framing, $"设备{device}", log);
            // RCS 的 TCP 服务端按远端 IP 踢旧连接；同一台模拟机跑多台车时不能都用 127.0.0.1，
            // 给每台车分配 127.0.0.2–127.0.0.255 的独立回环源地址。
            if (IPAddress.TryParse(rcsHost, out var target) && IPAddress.IsLoopback(target) && WireDevice is >= 1 and <= 254)
            {
                Client.LocalAddress = IPAddress.Parse($"127.0.0.{WireDevice + 1}");
            }
            Client.FrameReceived += frame => _pending.Enqueue(frame);
            Client.Connected += () => _justConnected = true;
            Client.BadData += message => Log($"设备{device} 收到坏数据：{message}");
        }

        public TcpFrameClient Client { get; }

        /// <summary>车上协议设备号（报文 deviceNo，1–255）；RCS 车号可以大于 255</summary>
        public int WireDevice { get; }

        /// <summary>心跳周期（协议：500 ms）</summary>
        public int HeartbeatMs { get; set; } = 500;

        /// <summary>连着但这么久没收到心跳回复就报失联</summary>
        public int LostTimeoutMs { get; set; } = 3000;

        /// <summary>停发心跳（故障注入：RCS 那边应该判车掉线）</summary>
        public bool HeartbeatPaused { get; set; }

        /// <summary>RCS 不回心跳：失联报警中</summary>
        public bool RcsLost { get; private set; }

        public int HeartbeatsSent { get; private set; }
        public int AcksReceived { get; private set; }
        public int TasksReceived { get; private set; }

        /// <summary>最近一次收到的任务帧 / 发出的心跳帧</summary>
        public byte[] LastCommandFrame { get; private set; }
        public byte[] LastFeedbackFrame { get; private set; }

        /// <summary>连接状态：未启动 / 连接中 / 已连接 / 失联 / 离线</summary>
        public string LinkText => Client.IsConnected ? (RcsLost ? "失联" : "已连接") : Client.State;

        /// <summary>界面配色：ok 已连 / wait 连接中 / fault 失联或离线</summary>
        public string LinkKind => Client.IsConnected ? (RcsLost ? "fault" : "ok") : Client.Offline ? "fault" : "wait";

        public override bool EchoesCommand => true;

        /// <summary>反馈取最近一帧实际发出的心跳（报文号、设备号这些宿主填的也看得到）；还没发过就按行为类现填</summary>
        public override (Fields Feedback, Fields Command) ReadFields() => Read(b => (
            LastFeedbackFrame is { } sent ? Table.Feedback.Decode(sent) : FeedbackOf(b),
            LastCommandFrame is { } frame ? Table.Command.Decode(frame) : null));

        /// <summary>开始连 RCS 并挂上时钟</summary>
        public void Start()
        {
            Client.Start();
            StartClock();
        }

        protected override void AfterTick()
        {
            long now = _clock.ElapsedMilliseconds;
            if (_justConnected)
            {
                _justConnected = false;
                _connectedMs = _lastAckMs = now;
                _nextBeatMs = now;
            }
            while (_pending.TryDequeue(out var frame))
            {
                Handle(frame, now);
            }
            if (!Client.IsConnected)
            {
                return;
            }
            if (!HeartbeatPaused && now >= _nextBeatMs)
            {
                SendHeartbeat();
                _nextBeatMs = now + HeartbeatMs;
            }
            // yzc 不回心跳报警失联：从连上或上次回复算起
            if (!RcsLost && now - Math.Max(_lastAckMs, _connectedMs) > LostTimeoutMs && !HeartbeatPaused)
            {
                RcsLost = true;
                Warn($"RCS 超过 {LostTimeoutMs / 1000.0:0.#} 秒没回心跳，报失联");
            }
        }

        private void Handle(byte[] frame, long now)
        {
            var layout = Table.Command;
            if (frame.Length != layout.FrameBytes)
            {
                // yzc 帧长和字段表对不上：多半是 RCS 用了另一版布局（示例版下发 23 字节，表格版 25 字节），每种长度只提示一次
                if (_lengthWarned.Add(frame.Length))
                {
                    Warn($"收到 {frame.Length} 字节的帧，字段表 {Table.Name} 的下发帧是 {layout.FrameBytes} 字节，忽略（RCS 用的可能是另一版布局，换字段表试试）：{FrameSpec.Hex(frame)}");
                }
                return;
            }
            var fields = layout.Decode(frame);
            long target = fields.Int("deviceNo");
            if (layout.Find("deviceNo") != null && target != 0 && target != WireDevice)
            {
                Log($"设备{Device} 收到发给设备 {target} 的帧，忽略");
                return;
            }
            if (fields.Int("seqNo") != 0)
            {
                // 心跳回复
                AcksReceived++;
                _lastAckMs = now;
                if (RcsLost)
                {
                    RcsLost = false;
                    Log($"设备{Device} RCS 恢复回心跳，解除失联");
                }
                return;
            }
            TasksReceived++;
            LastCommandFrame = frame;
            _tracer?.Command(frame);
            Behavior.OnWrite(fields);
        }

        /// <summary>按当前状态编一帧心跳（在锁里调）；报文号、设备类型、设备号由宿主填</summary>
        public byte[] BuildFrame(int seq = 0)
        {
            var layout = Table.Feedback;
            var filled = new Fields();
            Behavior.Fill(filled);
            // 行为类按全量字段填，字段表（如示例版 32 字节）没有的字段跳过
            var fields = new Fields();
            foreach (var pair in filled)
            {
                if (layout.Find(pair.Key) != null)
                {
                    fields[pair.Key] = pair.Value;
                }
            }
            fields["seqNo"] = (long)seq;
            if (layout.Find("deviceType") != null)
            {
                fields["deviceType"] = 1L;
            }
            if (layout.Find("deviceNo") != null)
            {
                fields["deviceNo"] = (long)WireDevice;
            }
            var frame = new byte[layout.FrameBytes];
            layout.EncodeInto(frame, fields);
            Table.Framing.Seal(frame);
            return frame;
        }

        private void SendHeartbeat()
        {
            // yzc 报文号 1–255 循环（0 留给任务帧）
            _seq = _seq % 255 + 1;
            var frame = BuildFrame(_seq);
            if (Client.Send(frame))
            {
                HeartbeatsSent++;
                LastFeedbackFrame = frame;
                _tracer?.Feedback(frame);
            }
        }

        /// <summary>界面手工下任务（没开内置测试 RCS 时）：编成一帧任务，当作 RCS 发来的处理</summary>
        public void InjectTask(Fields values)
        {
            var layout = Table.Command;
            var fields = new Fields();
            foreach (var pair in values)
            {
                if (layout.Find(pair.Key) != null)
                {
                    fields[pair.Key] = pair.Value;
                }
            }
            fields["seqNo"] = 0L;
            if (layout.Find("deviceNo") != null)
            {
                fields["deviceNo"] = (long)WireDevice;
            }
            var frame = new byte[layout.FrameBytes];
            layout.EncodeInto(frame, fields);
            Table.Framing.Seal(frame);
            _pending.Enqueue(frame);
        }

        /// <summary>TCP 设备不按变化推送（心跳按周期发），这里不用做什么</summary>
        protected override void Flush()
        {
        }

        private void Warn(string message)
        {
            Log($"设备{Device} {message}");
            MessageTrace.Write(TraceFile, Device, "warn", w => w.WriteString("msg", message));
        }

        public override void Dispose()
        {
            base.Dispose();
            Client.Dispose();
        }
    }
}

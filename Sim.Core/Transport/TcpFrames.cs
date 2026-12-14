using Kean.Tools.RgvSimulatorGui.Protocol;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Kean.Tools.RgvSimulatorGui.Transport
{
    /// <summary>
    /// 把 TCP 字节流切成一帧一帧（帧头 + 长度字段 + … + 校验 + 帧尾）：粘包拆开，半包等够，坏数据跳过后重新找帧头。
    /// </summary>
    internal sealed class FrameSplitter
    {
        private const int MaxFrame = 4096;
        private readonly FrameSpec _spec;
        private readonly List<byte> _buffer = new();

        public FrameSplitter(FrameSpec spec) => _spec = spec;

        /// <summary>收到一段字节：切出的整帧走 frame，坏数据走 bad（说明文字）</summary>
        public void Push(ReadOnlySpan<byte> data, Action<byte[]> frame, Action<string> bad)
        {
            _buffer.AddRange(data.ToArray());
            while (true)
            {
                int head = IndexOfHead();
                if (head < 0)
                {
                    // 没找到帧头：留下末尾可能是半个帧头的几个字节
                    int keep = Math.Min(_buffer.Count, _spec.Head.Length - 1);
                    if (_buffer.Count > keep)
                    {
                        bad($"丢弃 {_buffer.Count - keep} 字节（找不到帧头 {FrameSpec.Hex(_spec.Head)}）");
                        _buffer.RemoveRange(0, _buffer.Count - keep);
                    }
                    return;
                }
                if (head > 0)
                {
                    bad($"帧头前有 {head} 字节杂数据，已丢弃");
                    _buffer.RemoveRange(0, head);
                }
                if (_buffer.Count < _spec.HeaderBytes)
                {
                    return; // 等长度字段
                }
                int length = _spec.ReadLength(_buffer.Take(_spec.HeaderBytes).ToArray());
                if (length < _spec.HeaderBytes + _spec.TrailerBytes || length > MaxFrame)
                {
                    bad($"长度字段 {length} 不合理，跳过这个帧头");
                    _buffer.RemoveAt(0);
                    continue;
                }
                if (_buffer.Count < length)
                {
                    return; // 半包：等后面的字节
                }
                var candidate = _buffer.Take(length).ToArray();
                string problem = _spec.Check(candidate);
                if (problem != null)
                {
                    bad($"坏帧（{problem}）：{FrameSpec.Hex(candidate)}");
                    _buffer.RemoveAt(0);
                    continue;
                }
                _buffer.RemoveRange(0, length);
                frame(candidate);
            }
        }

        private int IndexOfHead()
        {
            var head = _spec.Head;
            for (int i = 0; i + head.Length <= _buffer.Count; i++)
            {
                bool match = true;
                for (int j = 0; j < head.Length && match; j++)
                {
                    match = _buffer[i + j] == head[j];
                }
                if (match)
                {
                    return i;
                }
            }
            return -1;
        }
    }

    /// <summary>
    /// 车端 TCP 客户端：车主动连 RCS（RCS 是服务端），断了每隔 ReconnectMs 重连。
    /// 发送走队列（不在设备锁里碰 socket）；收到的数据按 <see cref="FrameSpec"/> 切帧后交出去。
    /// 带几种通讯故障注入：断开、离线（不重连）、下一帧 CRC 写坏、分两段发送。
    /// </summary>
    internal sealed class TcpFrameClient : IDisposable
    {
        private readonly FrameSpec _spec;
        private readonly Action<string> _log;
        private readonly Channel<byte[]> _outbox = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        private readonly CancellationTokenSource _stop = new();
        private TcpClient _client;
        private CancellationTokenSource _session;
        private volatile bool _connected;
        private volatile string _state = "未启动";
        private int _corruptNext;

        public TcpFrameClient(string host, int port, FrameSpec spec, string name, Action<string> log)
        {
            Host = host;
            Port = port;
            Name = name;
            _spec = spec;
            _log = log ?? (_ => { });
        }

        public string Host { get; }
        public int Port { get; }
        public string Name { get; }

        /// <summary>本机源地址；同一台模拟机跑多台 TCP 客户端时用于区分远端 IP（空 = 系统默认）</summary>
        public IPAddress LocalAddress { get; set; }

        /// <summary>断开后多久重连</summary>
        public int ReconnectMs { get; set; } = 2000;

        public bool IsConnected => _connected;

        /// <summary>连接状态文字：未启动 / 连接中 / 已连接 / 离线</summary>
        public string State => _state;

        /// <summary>离线：断开且不重连（模拟车掉网），关掉后自动重连</summary>
        public bool Offline
        {
            get => _offline;
            set
            {
                _offline = value;
                if (value)
                {
                    Drop();
                }
            }
        }
        private volatile bool _offline;

        /// <summary>分包发送：每帧拆成两段、中间隔 30 ms（模拟 TCP 拆包）</summary>
        public bool SplitSend { get; set; }

        public int Reconnects { get; private set; }

        /// <summary>连上（socket 线程）</summary>
        public event Action Connected;

        /// <summary>断开（socket 线程），参数是原因</summary>
        public event Action<string> Disconnected;

        /// <summary>切出的一整帧（socket 线程）</summary>
        public event Action<byte[]> FrameReceived;

        /// <summary>坏数据（socket 线程）</summary>
        public event Action<string> BadData;

        public void Start() => _ = Task.Run(RunAsync);

        /// <summary>发一帧（任何线程）；没连上时丢掉</summary>
        public bool Send(byte[] frame)
        {
            if (!_connected)
            {
                return false;
            }
            if (Interlocked.Exchange(ref _corruptNext, 0) == 1)
            {
                frame = (byte[])frame.Clone();
                frame[_spec.CrcAt(frame.Length)] ^= 0xFF;
                _log($"{Name}：按要求把这一帧的 CRC 写坏了");
            }
            return _outbox.Writer.TryWrite(frame);
        }

        /// <summary>下一帧的 CRC 故意写错（一次性）</summary>
        public void CorruptNext() => Interlocked.Exchange(ref _corruptNext, 1);

        /// <summary>主动断开当前连接（之后按 ReconnectMs 重连）</summary>
        public void Drop() => _session?.Cancel();

        private async Task RunAsync()
        {
            var token = _stop.Token;
            bool firstFailureLogged = false;
            while (!token.IsCancellationRequested)
            {
                if (Offline)
                {
                    _state = "离线";
                    await Delay(300, token);
                    continue;
                }
                _state = "连接中";
                var client = LocalAddress == null
                    ? new TcpClient { NoDelay = true }
                    : new TcpClient(LocalAddress.AddressFamily) { NoDelay = true };
                try
                {
                    if (LocalAddress != null)
                    {
                        client.Client.Bind(new IPEndPoint(LocalAddress, 0));
                    }
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(3000);
                    await client.ConnectAsync(Host, Port, timeout.Token);
                }
                catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException)
                {
                    client.Dispose();
                    if (token.IsCancellationRequested)
                    {
                        break;
                    }
                    if (!firstFailureLogged)
                    {
                        _log($"{Name}：连不上 RCS {Host}:{Port}（{Short(ex)}），每 {ReconnectMs / 1000.0:0.#} 秒重试");
                        firstFailureLogged = true;
                    }
                    await Delay(ReconnectMs, token);
                    continue;
                }
                firstFailureLogged = false;
                _client = client;
                _session = CancellationTokenSource.CreateLinkedTokenSource(token);
                _connected = true;
                _state = "已连接";
                while (_outbox.Reader.TryRead(out _))
                {
                    // 断线期间攒下的帧不补发（真车也不会补发旧心跳）
                }
                _log($"{Name}：已连上 RCS {Host}:{Port}（本地端口 {(client.Client.LocalEndPoint as IPEndPoint)?.Port}）");
                Connected?.Invoke();
                string reason = await PumpAsync(client, _session.Token);
                _connected = false;
                client.Dispose();
                if (token.IsCancellationRequested)
                {
                    break;
                }
                Reconnects++;
                _state = "连接中";
                _log($"{Name}：和 RCS 断开（{reason}），{ReconnectMs / 1000.0:0.#} 秒后重连");
                Disconnected?.Invoke(reason);
                await Delay(ReconnectMs, token);
            }
            _connected = false;
            _state = "已停止";
        }

        /// <summary>一条连接的收发，返回断开原因</summary>
        private async Task<string> PumpAsync(TcpClient client, CancellationToken token)
        {
            var stream = client.GetStream();
            var splitter = new FrameSplitter(_spec);
            var read = Task.Run(async () =>
            {
                var buffer = new byte[4096];
                while (!token.IsCancellationRequested)
                {
                    int n = await stream.ReadAsync(buffer, token);
                    if (n == 0)
                    {
                        return "RCS 关闭了连接";
                    }
                    splitter.Push(buffer.AsSpan(0, n), f => FrameReceived?.Invoke(f), m => BadData?.Invoke(m));
                }
                return "已停止";
            }, token);
            var write = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    var frame = await _outbox.Reader.ReadAsync(token);
                    if (SplitSend && frame.Length > 1)
                    {
                        int half = frame.Length / 2;
                        await stream.WriteAsync(frame.AsMemory(0, half), token);
                        await stream.FlushAsync(token);
                        await Task.Delay(30, token);
                        await stream.WriteAsync(frame.AsMemory(half), token);
                    }
                    else
                    {
                        await stream.WriteAsync(frame, token);
                    }
                }
                return "已停止";
            }, token);
            string reason;
            try
            {
                var done = await Task.WhenAny(read, write);
                reason = Offline ? "切到离线" : done.IsFaulted ? Short(done.Exception?.InnerException) : done.IsCanceled ? "手工断开" : done.Result;
            }
            catch (Exception ex)
            {
                reason = Short(ex);
            }
            _session?.Cancel();
            try
            {
                await Task.WhenAll(read, write);
            }
            catch
            {
                // 另一半被取消，忽略
            }
            return token.IsCancellationRequested && !_stop.IsCancellationRequested && !Offline ? "手工断开" : reason;
        }

        private static async Task Delay(int ms, CancellationToken token)
        {
            try
            {
                await Task.Delay(ms, token);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private static string Short(Exception ex) => ex switch
        {
            null => "未知原因",
            SocketException s => s.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => "对方没在监听",
                SocketError.ConnectionReset => "连接被重置",
                SocketError.TimedOut => "超时",
                _ => s.SocketErrorCode.ToString()
            },
            OperationCanceledException => "超时",
            IOException io when io.InnerException is SocketException inner => Short(inner),
            _ => ex.Message
        };

        public void Dispose()
        {
            _stop.Cancel();
            _session?.Cancel();
            try
            {
                _client?.Dispose();
            }
            catch
            {
                // 已经关了
            }
        }
    }

    /// <summary>
    /// 内置测试 RCS（服务端）：没有 RCS 驱动时自测用。监听端口，车连上来后按设备号认车，
    /// 自动回心跳（报文号原样回带），也能手工发任务帧（报文号 0）。只用字段表编解码，和真 RCS 走同一条 TCP 链路。
    /// </summary>
    internal sealed class TestRcsServer : IDisposable
    {
        private readonly ProtocolTable _table;
        private readonly Action<string> _log;
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<int, Peer> _peers = new();
        private TcpListener _listener;

        private sealed class Peer
        {
            public TcpClient Client;
            public readonly SemaphoreSlim WriteLock = new(1, 1);
            public string Remote;
        }

        public TestRcsServer(int port, ProtocolTable table, Action<string> log)
        {
            Port = port;
            _table = table;
            _log = log ?? (_ => { });
        }

        public int Port { get; }

        /// <summary>自动回心跳（关掉就能看车端的“失联”报警）</summary>
        public bool AutoAck { get; set; } = true;

        public int HeartbeatsReceived => _heartbeats;
        private int _heartbeats;

        /// <summary>已认出的车（收到过心跳的设备号）</summary>
        public IReadOnlyCollection<int> Devices => _peers.Keys.OrderBy(k => k).ToList();

        public void Start()
        {
            _listener = new TcpListener(IPAddress.Any, Port);
            _listener.Start();
            _log($"内置测试 RCS：在端口 {Port} 监听（车连上来后自动回心跳{(AutoAck ? "" : "——当前关闭")}）");
            _ = Task.Run(AcceptAsync);
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch
                {
                    break;
                }
                client.NoDelay = true;
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            var peer = new Peer { Client = client, Remote = client.Client.RemoteEndPoint?.ToString() };
            var splitter = new FrameSplitter(_table.Framing);
            int device = -1;
            var buffer = new byte[4096];
            try
            {
                var stream = client.GetStream();
                while (!_stop.IsCancellationRequested)
                {
                    int n = await stream.ReadAsync(buffer, _stop.Token);
                    if (n == 0)
                    {
                        break;
                    }
                    var frames = new List<byte[]>();
                    splitter.Push(buffer.AsSpan(0, n), frames.Add, m => _log($"内置测试 RCS：{peer.Remote} {m}"));
                    foreach (var frame in frames)
                    {
                        if (frame.Length != _table.Feedback.FrameBytes)
                        {
                            _log($"内置测试 RCS：收到 {frame.Length} 字节心跳，字段表 {_table.Name} 要 {_table.Feedback.FrameBytes} 字节，忽略");
                            continue;
                        }
                        var f = _table.Feedback.Decode(frame, raw: true);
                        int no = (int)f.Int("deviceNo");
                        if (no != device)
                        {
                            device = no;
                            _peers[no] = peer;
                            _log($"内置测试 RCS：车 {no} 连上来了（{peer.Remote}）");
                        }
                        Interlocked.Increment(ref _heartbeats);
                        long seq = f.Int("seqNo");
                        if (AutoAck && seq != 0)
                        {
                            await SendAsync(peer, Build(new Fields { ["seqNo"] = seq, ["deviceType"] = f.Int("deviceType"), ["deviceNo"] = no }));
                        }
                    }
                }
            }
            catch
            {
                // 连接断了
            }
            finally
            {
                if (device >= 0 && _peers.TryGetValue(device, out var p) && ReferenceEquals(p, peer))
                {
                    _peers.TryRemove(device, out _);
                    _log($"内置测试 RCS：车 {device} 断开");
                }
                client.Dispose();
            }
        }

        /// <summary>给某台车发一条任务（values 的键用字段名；报文号自动填 0）。车没连上返回 false</summary>
        public bool SendTask(int device, Fields values)
        {
            if (!_peers.TryGetValue(device, out var peer))
            {
                return false;
            }
            values["seqNo"] = 0L;
            if (_table.Command.Find("deviceType") != null && !values.ContainsKey("deviceType"))
            {
                values["deviceType"] = 1L;
            }
            values["deviceNo"] = (long)device;
            _ = SendAsync(peer, Build(values));
            return true;
        }

        private byte[] Build(Fields values)
        {
            var frame = new byte[_table.Command.FrameBytes];
            var known = new Fields();
            foreach (var pair in values.Where(p => _table.Command.Find(p.Key) != null))
            {
                known[pair.Key] = pair.Value;
            }
            _table.Command.EncodeInto(frame, known);
            _table.Framing.Seal(frame);
            return frame;
        }

        private static async Task SendAsync(Peer peer, byte[] frame)
        {
            await peer.WriteLock.WaitAsync();
            try
            {
                await peer.Client.GetStream().WriteAsync(frame);
            }
            catch
            {
                // 对方断了
            }
            finally
            {
                peer.WriteLock.Release();
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            try
            {
                _listener?.Stop();
            }
            catch
            {
                // 已停
            }
            foreach (var peer in _peers.Values)
            {
                peer.Client.Dispose();
            }
            _peers.Clear();
        }
    }
}

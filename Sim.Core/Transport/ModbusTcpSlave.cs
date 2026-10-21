using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Tools.RgvSimulatorGui.Transport
{
    /// <summary>
    /// Modbus TCP 从站（传输层）：只管寄存器和报文收发，支持功能码 03、06、16，另带通讯级故障注入（不应答、丢包、延迟、分包、断开）。
    /// 不含设备语义：写入通过 <see cref="Written"/> 同步通知（在回应答之前），由设备宿主按字段表解码后交给行为类。
    /// </summary>
    public sealed class ModbusTcpSlave : IDisposable
    {
        // 寄存器数：四向车只用 0–212，提升机反馈区在 46138–46159，故整体留到 46200（每台约 92 KB），超出地址返回异常码 2
        public const int REGISTER_COUNT = 46200;

        /// <summary>写入记录队列上限：只用于观察最近报文，超过就丢最旧的，避免长期运行内存只涨不降</summary>
        private const int MAX_QUEUED_WRITES = 256;

        private readonly ushort[] _registers = new ushort[REGISTER_COUNT];
        private readonly List<Socket> _clients = new();
        private TcpListener _listener;
        private int _accepted;
        private int _resets;
        private int _dropResponses;
        private int _delayNextResponse;

        private readonly IPAddress _address; // 监听地址
        private Trace.ModbusTraceProbe _trace; // 报文追踪（可选）

        /// <param name="port">监听端口，0 表示由系统分配</param>
        /// <param name="unitId">站号</param>
        /// <param name="address">监听地址，缺省为全部地址；本机自检传 127.0.0.1，不对外暴露端口</param>
        public ModbusTcpSlave(int port = 0, byte unitId = 1, IPAddress address = null)
        {
            Port = port;
            UnitId = unitId;
            _address = address ?? IPAddress.Any;
        }

        /// <summary>监听端口（传 0 时启动后为实际端口）</summary>
        public int Port { get; private set; }

        /// <summary>站号，不匹配的请求不应答</summary>
        public byte UnitId { get; }

        /// <summary>收到请求不应答（模拟超时）</summary>
        public bool Mute { get; set; }

        /// <summary>响应逐字节发送（模拟 TCP 分包）</summary>
        public bool SplitResponse { get; set; }

        /// <summary>接下来 N 个请求不应答（模拟偶发丢包）</summary>
        public int DropResponses
        {
            get => _dropResponses;
            set => _dropResponses = value;
        }

        /// <summary>下一个响应延迟发送的毫秒数（模拟迟到响应），发送后自动归零</summary>
        public int DelayNextResponse
        {
            get => _delayNextResponse;
            set => _delayNextResponse = value;
        }

        /// <summary>累计接受的连接数</summary>
        public int Accepted => _accepted;

        /// <summary>当前连接数</summary>
        public int ClientCount
        {
            get { lock (_clients) return _clients.Count; }
        }

        /// <summary>被客户端以 RST 断开的连接数</summary>
        public int Resets => _resets;

        /// <summary>收到的写请求（起始地址、值）</summary>
        public ConcurrentQueue<(ushort Address, ushort[] Values)> Writes { get; } = new();

        /// <summary>最后一个请求的原始报文</summary>
        public byte[] LastRequestFrame { get; private set; }

        /// <summary>收到写请求时发生</summary>
        public event Action<ushort, ushort[]> Written;

        /// <summary>挂上报文追踪：记写入的命令、按 50 ms 采样反馈区；监听期间才采样</summary>
        internal void AttachTrace(Trace.DeviceTracer tracer)
        {
            _trace?.Dispose();
            _trace = tracer == null ? null : new Trace.ModbusTraceProbe(this, tracer);
            if (_listener != null)
            {
                _trace?.Start();
            }
        }

        /// <summary>当前挂着的追踪（换绑端口时交给新从站）</summary>
        internal Trace.DeviceTracer Tracer => _trace?.Tracer;

        public ushort this[int address]
        {
            get { lock (_registers) return _registers[address]; }
            set { lock (_registers) _registers[address] = value; }
        }

        /// <summary>一次读出一段寄存器（加锁，读到的是同一时刻的值）</summary>
        public ushort[] ReadBlock(int address, int count)
        {
            var values = new ushort[count];
            lock (_registers)
            {
                Array.Copy(_registers, address, values, 0, count);
            }
            return values;
        }

        /// <summary>一次写入一段寄存器（加锁，主站不会读到写了一半的块）</summary>
        public void WriteBlock(int address, ushort[] values)
        {
            lock (_registers)
            {
                values.CopyTo(_registers, address);
            }
        }

        public void Start()
        {
            // 独占绑定：Windows 上 ReuseAddress 会让两个监听静默共用同一端口（车/提升机端口撞了也不报错，
            // 连接落到谁身上全凭运气）；独占后端口被占用会直接抛错。断线后同端口重启不受 TIME_WAIT 影响（已实测）
            _listener = new TcpListener(_address, Port) { ExclusiveAddressUse = true };
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _trace?.Start();
            var listener = _listener;
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    Socket client;
                    try
                    {
                        client = await listener.AcceptSocketAsync();
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                    {
                        // 排队中的连接在接受前被客户端重置，跳过继续接受
                        continue;
                    }
                    catch
                    {
                        return; // 监听已停止
                    }
                    Interlocked.Increment(ref _accepted);
                    lock (_clients) _clients.Add(client);
                    _ = Task.Run(() => Serve(client));
                }
            });
        }

        /// <summary>停止监听并断开全部连接（模拟 PLC 断电）</summary>
        public void Stop()
        {
            _listener?.Stop();
            _listener = null;
            _trace?.Stop();
            DropClients();
        }

        /// <summary>断开全部连接，保持监听（模拟 PLC 主动断开）</summary>
        public void DropClients()
        {
            lock (_clients)
            {
                foreach (var client in _clients)
                {
                    try { client.Shutdown(SocketShutdown.Both); } catch { }
                    client.Dispose();
                }
                _clients.Clear();
            }
        }

        public void Dispose() => Stop();

        private async Task Serve(Socket client)
        {
            try
            {
                var header = new byte[7];
                while (true)
                {
                    await ReceiveExactly(client, header);
                    int length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
                    if (length < 2 || length > 254)
                    {
                        break;
                    }
                    var pdu = new byte[length - 1];
                    await ReceiveExactly(client, pdu);
                    var frame = new byte[7 + pdu.Length];
                    header.CopyTo(frame, 0);
                    pdu.CopyTo(frame, 7);
                    LastRequestFrame = frame;
                    if (header[6] != UnitId || Mute)
                    {
                        continue;
                    }
                    var reply = Handle(pdu);
                    if (Volatile.Read(ref _dropResponses) > 0 && Interlocked.Decrement(ref _dropResponses) >= 0)
                    {
                        continue;
                    }
                    var delay = Interlocked.Exchange(ref _delayNextResponse, 0);
                    if (delay > 0)
                    {
                        await Task.Delay(delay);
                    }
                    var response = new byte[7 + reply.Length];
                    Array.Copy(header, response, 4);
                    BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(4), (ushort)(reply.Length + 1));
                    response[6] = header[6];
                    reply.CopyTo(response, 7);
                    if (SplitResponse)
                    {
                        for (int i = 0; i < response.Length; i++)
                        {
                            await client.SendAsync(response.AsMemory(i, 1), SocketFlags.None);
                            await Task.Delay(1);
                        }
                    }
                    else
                    {
                        await client.SendAsync(response, SocketFlags.None);
                    }
                }
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                Interlocked.Increment(ref _resets);
            }
            catch
            {
            }
            finally
            {
                lock (_clients) _clients.Remove(client);
                client.Dispose();
            }
        }

        private static async Task ReceiveExactly(Socket socket, byte[] buffer)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int length = await socket.ReceiveAsync(buffer.AsMemory(offset), SocketFlags.None);
                if (length == 0)
                {
                    throw new IOException("连接已被对端正常关闭。");
                }
                offset += length;
            }
        }

        private byte[] Handle(byte[] pdu)
        {
            byte function = pdu[0];
            switch (function)
            {
                case 0x03:
                    {
                        if (pdu.Length != 5) return Error(function, 3);
                        int address = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(1));
                        int count = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(3));
                        if (count < 1 || count > 125) return Error(function, 3);
                        if (address + count > REGISTER_COUNT) return Error(function, 2);
                        var reply = new byte[2 + count * 2];
                        reply[0] = function;
                        reply[1] = (byte)(count * 2);
                        lock (_registers)
                        {
                            for (int i = 0; i < count; i++)
                            {
                                BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2 + i * 2), _registers[address + i]);
                            }
                        }
                        return reply;
                    }
                case 0x10:
                    {
                        if (pdu.Length < 6) return Error(function, 3);
                        int address = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(1));
                        int count = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(3));
                        if (count < 1 || count > 123 || pdu[5] != count * 2 || pdu.Length != 6 + count * 2) return Error(function, 3);
                        if (address + count > REGISTER_COUNT) return Error(function, 2);
                        var values = new ushort[count];
                        for (int i = 0; i < count; i++)
                        {
                            values[i] = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(6 + i * 2));
                        }
                        Store(address, values);
                        var reply = new byte[5];
                        Array.Copy(pdu, reply, 5);
                        return reply;
                    }
                case 0x06:
                    {
                        if (pdu.Length != 5) return Error(function, 3);
                        int address = BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(1));
                        if (address >= REGISTER_COUNT) return Error(function, 2);
                        Store(address, new[] { BinaryPrimitives.ReadUInt16BigEndian(pdu.AsSpan(3)) });
                        return (byte[])pdu.Clone();   // 写单个寄存器：原样回显
                    }
                default:
                    return Error(function, 1);
            }
        }

        private static byte[] Error(byte function, byte code) => new[] { (byte)(function | 0x80), code };

        /// <summary>按主站写入处理（等同收到 FC16，不经网络）：测试和本机工具用</summary>
        public void MasterWrite(int address, ushort[] values) => Store(address, values);

        /// <summary>写进寄存器、记下来，再同步通知（设备宿主在这里受理命令，应答在它处理完之后才回）</summary>
        private void Store(int address, ushort[] values)
        {
            lock (_registers)
            {
                values.CopyTo(_registers, address);
            }
            Writes.Enqueue(((ushort)address, values));
            while (Writes.Count > MAX_QUEUED_WRITES)
            {
                Writes.TryDequeue(out _);
            }
            Written?.Invoke((ushort)address, values);
        }
    }
}

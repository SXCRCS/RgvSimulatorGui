using Kean.Infrastructure.Network;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Tools.RgvSimulatorGui.Rfid
{
    /// <summary>一次读卡结果：Text 为标签内容按 ASCII 解读（如 T00028），Epc 为 16 进制原值</summary>
    internal sealed record RfidReadOutcome(bool Success, string Text, string Epc, int? Antenna, int? Rssi, IReadOnlyList<string> All, string Message, long Elapsed);

    /// <summary>
    /// 连真实读写器读卡：用 RCS 的 RfidReaderClient（源码链接），流程与 RCS 的 RfidReaderConnection.ReadEpc 一致：
    /// 停止 → 连续读（国军标 / 6C）→ 第一张标签 / 结束通知（原因 1 忽略）/ 超时 → 停止。
    /// </summary>
    internal sealed class RfidReaderTester : IDisposable
    {
        private const byte STOP_REASON = 1; // 读卡结束原因：收到停止指令（开头那条停止的迟到通知，忽略）

        private readonly RfidReaderClient _client;
        private readonly SemaphoreSlim _readLock = new(1, 1);
        private readonly Action<string> _log;
        private volatile Session _current;

        private sealed class Session
        {
            public readonly object Lock = new();
            public readonly List<RfidTag> Tags = new();
            public readonly TaskCompletionSource<RfidTag> FirstTag = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly TaskCompletionSource<byte> Over = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public RfidReaderTester(string name, string host, int port, Action<string> log)
        {
            Name = name;
            _log = log;
            _client = new RfidReaderClient(host, port);
            _client.ConnectSuccess += (_, e) => _log($"RFID {name}：连上 {e.EndPoint}");
            _client.Reconnected += (_, e) => _log($"RFID {name}：{e.EndPoint} 恢复连接");
            _client.ConnectFail += (_, e) =>
            {
                if (e.Attempt <= 1 || e.Attempt % 12 == 0)
                {
                    _log($"RFID {name}：连 {e.EndPoint} 失败（第 {e.Attempt} 次）：{e.Exception?.Message}");
                }
            };
            _client.Disconnected += (_, e) => _log($"RFID {name}：{e.EndPoint} 断开：{e.Exception?.Message}");
            _client.ProtocolError += (_, e) => _log($"RFID {name}：通讯异常：{e.Exception?.Message}");
            _client.TagReported += (_, e) =>
            {
                var session = _current;
                if (session == null || e.Tag.Result is > 0 || string.IsNullOrEmpty(e.Tag.Epc))
                {
                    return;
                }
                lock (session.Lock)
                {
                    session.Tags.Add(e.Tag);
                }
                session.FirstTag.TrySetResult(e.Tag);
            };
            _client.InventoryOver += (_, e) =>
            {
                if (e.Reason != STOP_REASON)
                {
                    _current?.Over.TrySetResult(e.Reason);
                }
            };
        }

        public string Name { get; }
        public string EndPoint => _client.EndPoint;
        public bool Connected => _client.Connected;
        public bool Busy => _current != null;

        /// <summary>开始连接（断线后台自动重连）</summary>
        public void Connect() => _ = _client.Connect();

        /// <summary>读一次卡</summary>
        /// <param name="protocol">标签协议（现场是国军标 Gjb）</param>
        /// <param name="antennas">天线号</param>
        /// <param name="timeout">超时（毫秒）</param>
        /// <param name="window">读到第一张后再多收多久（毫秒），用来看天线前一共有几张；0 = 读到就停</param>
        public async Task<RfidReadOutcome> ReadAsync(RfidTagProtocol protocol, IReadOnlyCollection<int> antennas, int timeout, int window = 0)
        {
            var stopwatch = Stopwatch.StartNew();
            uint mask = 0;
            foreach (var antenna in antennas.Count == 0 ? new[] { 1 } : antennas)
            {
                if (antenna < 1 || antenna > 32)
                {
                    return Fail($"天线号 {antenna} 无效（1–32）", stopwatch, null);
                }
                mask |= 1u << (antenna - 1);
            }
            var deadline = Environment.TickCount64 + 3000;
            while (!_client.Connected && Environment.TickCount64 < deadline)
            {
                await Task.Delay(100);
            }
            if (!_client.Connected)
            {
                return Fail($"{EndPoint} 未连接", stopwatch, null);
            }
            await _readLock.WaitAsync();
            var session = new Session();
            RfidTag tag = null;
            byte? over = null;
            string error = null;
            bool idle = false;
            try
            {
                await _client.Stop();
                idle = true;
                _current = session;
                await _client.InventoryCombo(new[] { protocol }, mask, continuous: true);
                using var delay = new CancellationTokenSource(Math.Clamp(timeout, 200, 30000));
                var wait = Task.Delay(Timeout.Infinite, delay.Token);
                var completed = await Task.WhenAny(session.FirstTag.Task, session.Over.Task, wait);
                delay.Cancel();
                if (completed == session.FirstTag.Task)
                {
                    tag = session.FirstTag.Task.Result;
                    if (window > 0)
                    {
                        await Task.Delay(window);
                    }
                }
                else if (completed == session.Over.Task)
                {
                    over = session.Over.Task.Result;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            finally
            {
                if (idle && _client.Connected)
                {
                    try
                    {
                        await _client.Stop();
                    }
                    catch (Exception ex)
                    {
                        _log($"RFID {Name}：读卡后停止失败：{ex.Message}");
                    }
                }
                _current = null;
                _readLock.Release();
            }
            List<string> all;
            lock (session.Lock)
            {
                all = session.Tags.Select(t => RfidFrame.ToAscii(t.Epc) ?? t.Epc).Distinct().ToList();
            }
            if (error != null)
            {
                return Fail($"读卡失败：{error}", stopwatch, all);
            }
            if (tag == null)
            {
                return Fail(over switch
                {
                    null => $"{timeout} 毫秒内没读到标签",
                    2 => "读写器硬件故障，读卡中断",
                    var r => $"读写器提前结束读卡（原因 {r}）"
                }, stopwatch, all);
            }
            return new RfidReadOutcome(true, RfidFrame.ToAscii(tag.Epc) ?? tag.Epc, tag.Epc, tag.Antenna, tag.Rssi, all, null, stopwatch.ElapsedMilliseconds);
        }

        private static RfidReadOutcome Fail(string message, Stopwatch stopwatch, List<string> all) =>
            new(false, null, null, null, null, (IReadOnlyList<string>)all ?? Array.Empty<string>(), message, stopwatch.ElapsedMilliseconds);

        public void Dispose() => _client.Dispose();
    }
}

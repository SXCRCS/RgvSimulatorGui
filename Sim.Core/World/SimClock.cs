using Kean.Tools.RgvSimulatorGui.Interactions;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>
    /// 全局时钟（设计文档第 8 节第 3 条）：一个后台线程每 50 ms 推进一次全部设备，传的是两次推进之间的真实间隔。
    /// 速度倍率只缩放行驶、动作、交接时长（<see cref="Scale"/>）；中间态的最短保持时间按真实时间计，不缩放。
    /// </summary>
    internal sealed class SimClock : IDisposable
    {
        public const int PERIOD_MS = 50;

        /// <summary>同一个回调一直报同样的错时，隔多久再记一次</summary>
        private const int ERROR_REPEAT_MS = 10000;

        private readonly object _lock = new();
        private readonly List<Action<TimeSpan>> _handlers = new();
        private readonly Dictionary<Action<TimeSpan>, (string Message, long At)> _errors = new();
        private Thread _thread;
        private volatile bool _stopped;

        /// <summary>模拟器进程里共用的那一个</summary>
        public static SimClock Shared { get; } = new();

        /// <summary>速度倍率（1 = 原速，2 = 快一倍）</summary>
        public static double Speed { get; set; } = 1;

        /// <summary>推进出错往哪记（程序入口设）</summary>
        public Action<string> Log { get; set; } = _ => { };

        /// <summary>按速度倍率折算行驶 / 动作时长；保持时间不要用它</summary>
        public static int Scale(int ms) => Speed > 0 && Speed != 1 ? (int)Math.Round(ms / Speed) : ms;

        /// <inheritdoc cref="Scale(int)"/>
        public static double Scale(double ms) => Speed > 0 && Speed != 1 ? ms / Speed : ms;

        /// <summary>挂上一个推进回调（第一次挂时启动线程）</summary>
        public void Add(Action<TimeSpan> handler)
        {
            lock (_lock)
            {
                _handlers.Add(handler);
                if (_thread == null)
                {
                    _thread = new Thread(Run) { IsBackground = true, Name = "模拟时钟 50ms" };
                    _thread.Start();
                }
            }
        }

        public void Remove(Action<TimeSpan> handler)
        {
            lock (_lock)
            {
                _handlers.Remove(handler);
                _errors.Remove(handler);
            }
        }

        public void Dispose() => _stopped = true;

        private void Run()
        {
            var watch = Stopwatch.StartNew();
            long last = 0, next = PERIOD_MS;
            while (!_stopped)
            {
                long wait = next - watch.ElapsedMilliseconds;
                if (wait > 0)
                {
                    Thread.Sleep((int)wait);
                }
                long now = watch.ElapsedMilliseconds;
                // yzc 卡顿（调试断点、机器忙）后不补跑：一次把真实间隔交给设备，最多 2 s
                var elapsed = TimeSpan.FromMilliseconds(Math.Min(now - last, 2000));
                last = now;
                next = Math.Max(next + PERIOD_MS, now + 1);
                Action<TimeSpan>[] handlers;
                lock (_lock)
                {
                    handlers = _handlers.ToArray();
                }
                foreach (var handler in handlers)
                {
                    try
                    {
                        handler(elapsed);
                    }
                    catch (Exception ex)
                    {
                        Report(handler, ex, now);   // 一台设备出错不拖累别的设备
                    }
                }
            }
        }

        private void Report(Action<TimeSpan> handler, Exception ex, long now)
        {
            lock (_lock)
            {
                if (_errors.TryGetValue(handler, out var last) && last.Message == ex.Message && now - last.At < ERROR_REPEAT_MS)
                {
                    return;
                }
                _errors[handler] = (ex.Message, now);
            }
            string who = handler.Target is IDeviceHandle device ? $"设备 {device.Device}" : handler.Target?.GetType().Name;
            Log($"[时钟] {who} 推进出错，这一拍跳过：{ex}");
        }
    }
}

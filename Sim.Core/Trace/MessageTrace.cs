using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;

namespace Kean.Tools.RgvSimulatorGui.Trace
{
    /// <summary>
    /// 报文追踪的落盘：每台设备一个文件、一行一条 JSON，按天分目录（{Folder}\yyyyMMdd\{项目}-{协议}-{设备号}.jsonl，见 <see cref="FileName"/>）。
    /// 行格式见设计文档第 8 节第 5 条：{"t":"10:21:03.120","dev":1012,"ev":"cmd","f":{…}}。
    /// 调用方线程只拼好一行就入队，写文件在后台线程，不拖慢网络线程和界面线程。
    /// </summary>
    internal static class MessageTrace
    {
        private static readonly BlockingCollection<(DateTime Time, string File, string Line)> Queue = new(new ConcurrentQueue<(DateTime, string, string)>(), 100_000);
        private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        private static Thread _writer;
        private static readonly object StartLock = new();

        /// <summary>是否记录（命令行 --no-trace 关掉）</summary>
        public static bool Enabled { get; set; } = true;

        public static string Folder { get; set; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RgvSimulatorGui", "trace");

        /// <summary>
        /// 追踪文件名（不含扩展名）：{项目}-{协议}-{设备号}，没有项目时 {协议}-{设备号}。
        /// 带项目和协议名：两个项目、或智世 / 世仓两种车都有 1001 时不会写进同一个文件
        /// </summary>
        public static string FileName(string project, string protocol, int device)
        {
            string name = string.IsNullOrEmpty(protocol) ? device.ToString() : $"{protocol}-{device}";
            return string.IsNullOrEmpty(project) ? name : $"{project}-{name}";
        }

        /// <summary>记一条（文件名只按设备号，老口径）</summary>
        public static void Write(int device, string ev, Action<Utf8JsonWriter> body) => Write(device.ToString(), device, ev, body);

        /// <summary>记一条：file 见 <see cref="FileName"/>；body 往 JSON 对象里写 t、dev、ev 之外的内容</summary>
        public static void Write(string file, int device, string ev, Action<Utf8JsonWriter> body)
        {
            if (!Enabled)
            {
                return;
            }
            var now = DateTime.Now;
            string line;
            using (var stream = new MemoryStream())
            {
                using (var writer = new Utf8JsonWriter(stream, WriterOptions))
                {
                    writer.WriteStartObject();
                    writer.WriteString("t", now.ToString("HH:mm:ss.fff"));
                    writer.WriteNumber("dev", device);
                    writer.WriteString("ev", ev);
                    body?.Invoke(writer);
                    writer.WriteEndObject();
                }
                line = Encoding.UTF8.GetString(stream.ToArray());
            }
            EnsureWriter();
            // yzc 队列满（磁盘卡住）就丢这一条，不阻塞调用方
            Queue.TryAdd((now, file, line));
        }

        /// <summary>把字段值写成 JSON 值（数组、字节、浮点、文字）</summary>
        public static void WriteValue(Utf8JsonWriter writer, object value)
        {
            switch (value)
            {
                case null: writer.WriteNullValue(); break;
                case string s: writer.WriteStringValue(s); break;
                case double d: writer.WriteNumberValue(Math.Round(d, 3)); break;
                case long l: writer.WriteNumberValue(l); break;
                case byte[] bytes:
                    writer.WriteStartArray();
                    foreach (var b in bytes)
                    {
                        writer.WriteNumberValue(b);
                    }
                    writer.WriteEndArray();
                    break;
                case long[] items:
                    writer.WriteStartArray();
                    foreach (var item in items)
                    {
                        writer.WriteNumberValue(item);
                    }
                    writer.WriteEndArray();
                    break;
                case double[] reals:
                    writer.WriteStartArray();
                    foreach (var item in reals)
                    {
                        writer.WriteNumberValue(Math.Round(item, 3));
                    }
                    writer.WriteEndArray();
                    break;
                default: writer.WriteStringValue(value.ToString()); break;
            }
        }

        private static void EnsureWriter()
        {
            if (_writer != null)
            {
                return;
            }
            lock (StartLock)
            {
                if (_writer != null)
                {
                    return;
                }
                _writer = new Thread(WriteLoop) { IsBackground = true, Name = "报文追踪" };
                _writer.Start();
            }
        }

        private static void WriteLoop()
        {
            var files = new Dictionary<string, StreamWriter>(StringComparer.OrdinalIgnoreCase);
            string day = null;
            while (true)
            {
                var item = Queue.Take();
                try
                {
                    // yzc 按天滚动：日期变了把所有文件关掉，新的一天另起目录
                    string today = item.Time.ToString("yyyyMMdd");
                    if (today != day)
                    {
                        foreach (var file in files.Values)
                        {
                            file.Dispose();
                        }
                        files.Clear();
                        day = today;
                        Directory.CreateDirectory(Path.Combine(Folder, day));
                    }
                    if (!files.TryGetValue(item.File, out var writer))
                    {
                        var path = Path.Combine(Folder, day, $"{item.File}.jsonl");
                        writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false));
                        files[item.File] = writer;
                    }
                    writer.WriteLine(item.Line);
                    if (Queue.Count == 0)
                    {
                        foreach (var file in files.Values)
                        {
                            file.Flush();
                        }
                    }
                }
                catch
                {
                    // 写不进去（磁盘满、目录没权限）不影响模拟
                }
            }
        }
    }
}

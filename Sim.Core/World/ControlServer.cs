using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>
    /// 本机控制口（命令行 --control 端口，只监听 127.0.0.1）：回放工具不用点界面就能做故障注入。
    /// 一行一条 JSON：请求 {"op":"ping"} / {"op":"inject","name":"car.emptyLift","args":{"on":true}}，
    /// 应答 {"ok":true} 或 {"ok":false,"error":"…"}。处理函数返回 null 表示成功，否则是错误说明。
    /// </summary>
    internal sealed class ControlServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Func<JsonObject, Task<string>> _handle;

        public ControlServer(int port, Func<JsonObject, Task<string>> handle)
        {
            _listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
            _handle = handle;
        }

        public void Start()
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync();
                    }
                    catch
                    {
                        return;   // 已停止
                    }
                    _ = Task.Run(() => Serve(client));
                }
            });
        }

        private async Task Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, new UTF8Encoding(false));
                    using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                    string line;
                    while ((line = await reader.ReadLineAsync()) != null)
                    {
                        if (line.Trim().Length == 0)
                        {
                            continue;
                        }
                        string error;
                        try
                        {
                            error = await _handle(JsonNode.Parse(line)?.AsObject() ?? new JsonObject());
                        }
                        catch (Exception ex)
                        {
                            error = ex.Message;
                        }
                        var reply = new JsonObject { ["ok"] = error == null };
                        if (error != null)
                        {
                            reply["error"] = error;
                        }
                        await writer.WriteLineAsync(reply.ToJsonString());
                    }
                }
                catch
                {
                    // 对端断开
                }
            }
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch { }
        }
    }
}

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.World;

/// <summary>Loopback control port for headless conveyor verification: inject cargo, read state, simulate scanner reads.</summary>
internal sealed class ConveyorControl : IDisposable
{
    private readonly ConveyorLine _line;
    private readonly SimWorld _world;
    private readonly PassiveHost[] _passives;
    private readonly ControlServer _server;

    private ConveyorControl(int port, Running<ConveyorLine> line)
    {
        _line = line.Host;
        _world = line.Host.World;
        _passives = line.Station.Hosts.OfType<PassiveHost>().ToArray();
        _server = new ControlServer(port, HandleAsync);
    }

    public static ConveyorControl Start(int port, Running<ConveyorLine> line, Action<string> log)
    {
        var control = new ConveyorControl(port, line);
        control._server.Start();
        log($"Conveyor control listening on 127.0.0.1:{port}");
        return control;
    }

    public void Dispose() => _server.Dispose();

    private async Task<string> HandleAsync(JsonObject req)
    {
        var op = req["op"]?.ToString();
        if (op == "ping") return null;
        if (op == "rules")
        {
            var engine = _world?.Engine;
            if (engine == null) return "DATA:no world";
            var insts = engine.Instances;
            return "DATA:" +
                $"events={engine.PendingEventCount};instances={engine.RunningInstanceCount};reservations={engine.ReservationCount};" +
                string.Join(" | ", insts.Select(i => $"{i.Id}:{i.Rule}@{i.Device}:{i.Step}:{i.Waiting}"));
        }
        if (op == "clear-rules")
        {
            var engine = _world?.Engine;
            return "DATA:" + (engine == null ? "no world" : await engine.ClearPendingAsync());
        }
        if (op is "scanner" or "scannerstatus")
        {
            if (!int.TryParse(req["device"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var scannerId))
                return "device required";
            var passive = _passives.FirstOrDefault(h => h.Members.Any(m => m.Id == scannerId));
            if (passive == null) return $"passive device {scannerId} not on this OPC port";
            if (op == "scanner")
            {
                var barcode = req["barcode"]?.ToString() ?? "";
                var flag = int.TryParse(req["flag"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var f)
                    ? f : (barcode.Length > 0 ? 1 : 0);
                var text = Encoding.ASCII.GetBytes(barcode);
                passive.Update(b =>
                {
                    Array.Clear(b.Data, 0, b.Data.Length);
                    b.Data[0] = (byte)Math.Clamp(flag, 0, 255);
                    Array.Copy(text, 0, b.Data, 6, Math.Min(text.Length, b.Data.Length - 6));
                });
                return null;
            }
            string snapshot = null;
            passive.Read(b => snapshot = $"flag={b.Data[0]};barcode={Encoding.ASCII.GetString(b.Data, 6, Math.Min(21, b.Data.Length - 6)).TrimEnd('\0', ' ')}");
            return "DATA:" + snapshot;
        }
        if (op == "status")
        {
            if (!int.TryParse(req["device"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var statusId))
                return "device required";
            var statusDev = _line.Devices.FirstOrDefault(d => d.DeviceId == statusId);
            if (statusDev == null) return $"conveyor {statusId} not on this OPC port";
            string snapshot = _line.Read(() =>
                $"state={statusDev.State};cargo={statusDev.HasCargo};dest={statusDev.Destination};instr={statusDev.Instruction};note={statusDev.Note};next={statusDev.Next};waiting={statusDev.WaitingForCargo};transfer={statusDev.InTransfer};reserved={statusDev.Reserved};waitDown={statusDev.WaitingDownstream};runLeft={statusDev.RunLeftMs}");
            // ControlServer only returns ok/error; encode snapshot in error channel with prefix DATA:
            return "DATA:" + snapshot;
        }
        if (op is not ("inject" or "ack" or "command" or "reset"))
            return $"unknown op {op}";
        if (!int.TryParse(req["device"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            return "device required";
        var target = _line.Devices.FirstOrDefault(d => d.DeviceId == id);
        if (target == null) return $"conveyor {id} not on this OPC port";
        if (op == "inject")
        {
            var cargoText = req["cargo"]?.ToString();
            bool cargo = string.IsNullOrEmpty(cargoText) || cargoText is "1" or "true" or "True";
            int dest = int.TryParse(req["destination"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var dst) ? dst : id;
            int instr = int.TryParse(req["instruction"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 1;
            _line.Update(target, () =>
            {
                target.HasCargo = cargo;
                target.Destination = dest;
                target.Instruction = (ushort)Math.Clamp(instr, 0, 65535);
                target.Action = 1;
                target.State = 0;
                target.WaitingDownstream = false;
                target.Note = null;
            });
            return null;
        }
        if (op == "reset")
        {
            // Test-only: clear a finished conveyor completely (including the private
            // "waiting for cargo" flag) before the next WMS order reuses it.
            _line.Update(target, () => target.ResetLineToIdle());
            return null;
        }
        if (op == "ack")
        {
            bool ok = false;
            _line.Update(target, () => ok = target.Ack());
            return ok ? null : "not in completed state";
        }
        int type = int.TryParse(req["type"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : 1;
        int number = int.TryParse(req["number"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var num) ? num : 1;
        int destination = int.TryParse(req["destination"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var destinationId) ? destinationId : target.DeviceId;
        string reason = null;
        _line.Update(target, () => reason = target.Start(type, number, destination));
        return reason;
    }
}

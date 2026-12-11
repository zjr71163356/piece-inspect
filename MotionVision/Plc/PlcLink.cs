using System.IO;
using System.Net;
using System.Net.Sockets;

namespace MotionVision;

internal sealed class PlcLink(Func<bool> ready, Func<Guid, Task<string>> execute, Action interrupt, Action<string> log) : IDisposable
{
    private readonly HashSet<Guid> acceptedIds = [];
    private readonly CancellationTokenSource shutdown = new();
    private TcpListener? listener;
    private Guid? job;
    private string? outcome;
    public int Port { get; private set; }
    public bool DropNextRegisterReply { get; set; }
    public string State => job is null ? "IDLE" : outcome is null ? $"BUSY {job}" : $"DONE {job} {outcome}";
    public string Summary => job is null ? "IDLE" : outcome is null ? "BUSY" : $"DONE · {outcome}";
    public Guid? PendingDoneJob => outcome is not null ? job : null;
    public string? PendingOutcome => outcome;

    public void Listen(bool legacy)
    {
        if (listener is not null) return;
        var endpoint = new TcpListener(IPAddress.Loopback, 0);
        endpoint.Start();
        listener = endpoint;
        Port = ((IPEndPoint)endpoint.LocalEndpoint).Port;
        _ = Serve(endpoint, legacy, shutdown.Token);
    }

    private async Task Serve(TcpListener endpoint, bool legacy, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                using var client = await endpoint.AcceptTcpClientAsync(stopping);
                using var stream = client.GetStream();
                try
                {
                    if (legacy)
                    {
                        using var reader = new StreamReader(stream, leaveOpen: true);
                        using var writer = new StreamWriter(stream, leaveOpen: true) { AutoFlush = true };
                        while (await reader.ReadLineAsync(stopping) is { } request)
                            await writer.WriteLineAsync(Reply(request));
                    }
                    else
                    {
                        await ModbusPlc.Serve(stream, () => (job, outcome), Reply, () =>
                        {
                            if (!DropNextRegisterReply) return false;
                            DropNextRegisterReply = false;
                            log("Modbus TCP：已丢弃一次寄存器读响应");
                            return true;
                        }, stopping);
                    }
                }
                finally
                {
                    DropNextRegisterReply = false;
                    if (job is not null && outcome is null)
                    {
                        log("PLC 连接中断，中止当前批次");
                        interrupt();
                    }
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            catch (SocketException) when (stopping.IsCancellationRequested) { return; }
            catch (IOException error) { log($"PLC 通讯中断 · {error.Message}"); }
        }
    }

    private string Reply(string request)
    {
        if (request == "STATUS") return State;
        var parts = request.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !Guid.TryParseExact(parts[1], "D", out Guid id) || id == Guid.Empty)
            return "ERROR BAD_REQUEST";
        switch (parts[0])
        {
            case "START":
                if (job == id) return State;
                if (acceptedIds.Contains(id)) return $"DUPLICATE {id}";
                if (job is not null || !ready()) return "REJECT NOT_READY";
                acceptedIds.Add(id);
                job = id;
                log($"PLC START {id} → BUSY");
                _ = CompleteJob(id);
                return State;
            case "ACK":
                if (job != id || outcome is null) return "REJECT NO_MATCHING_DONE";
                job = null;
                outcome = null;
                log($"PLC ACK {id} → IDLE");
                return State;
            default:
                return "ERROR BAD_REQUEST";
        }
    }

    private async Task CompleteJob(Guid id)
    {
        try { outcome = await execute(id); }
        catch (Exception error)
        {
            outcome = "FAULT";
            log($"PLC 批次失败 · {error.Message}");
        }
        log($"PLC {State}");
    }

    public void Dispose()
    {
        shutdown.Cancel();
        listener?.Stop();
        shutdown.Dispose();
    }
}

internal sealed class PlcSimulator(bool legacy) : IDisposable
{
    private readonly TcpClient client = new();
    private StreamReader? reader;
    private StreamWriter? writer;
    private ModbusPlc.Client? modbus;

    public async Task ConnectAsync(int port, CancellationToken token)
    {
        await client.ConnectAsync(IPAddress.Loopback, port, token);
        var stream = client.GetStream();
        if (legacy)
        {
            reader = new StreamReader(stream);
            writer = new StreamWriter(stream) { AutoFlush = true };
        }
        else modbus = new ModbusPlc.Client(stream);
    }

    public async Task<string> ExchangeAsync(string request, CancellationToken token)
    {
        if (modbus is not null) return await modbus.Exchange(request, token);
        await writer!.WriteLineAsync(request.AsMemory(), token);
        return await reader!.ReadLineAsync(token) ?? throw new IOException("PLC 连接已关闭。");
    }

    public void Dispose()
    {
        client.Dispose();
        reader?.Dispose();
    }
}

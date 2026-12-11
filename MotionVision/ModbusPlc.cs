using System.Buffers.Binary;
using System.IO;

namespace MotionVision;

internal static class ModbusPlc
{
    private const byte UnitId = 1;
    private const byte ReadHolding = 3;
    private const byte WriteMultiple = 16;
    private const int BatchBytes = 16;
    private const int CommandRegisters = 9;
    private const int StateRegister = 9;
    private const int StatusRegisters = 11;

    public static async Task Serve(Stream stream, Func<(Guid? Job, string? Outcome)> state,
        Func<string, string> command, Func<bool> dropReadResponse, CancellationToken token)
    {
        // Command and reply registers are scoped to this connection. The job state is shared across reconnects.
        var registers = new byte[(CommandRegisters + StatusRegisters) * 2];
        while (await ReadFrame(stream, token) is { } frame)
        {
            byte[] request = frame.Pdu;
            byte[] response = request[0] switch
            {
                ReadHolding => ReadRegisters(request, registers, state()),
                WriteMultiple => WriteCommand(request, registers, command),
                _ => ExceptionResponse(request[0], 1)
            };
            if (response[0] != ReadHolding || !dropReadResponse())
                await SendFrame(stream, frame.Transaction, response, token);
        }
    }

    private static byte[] ReadRegisters(byte[] request, byte[] registers, (Guid? Job, string? Outcome) state)
    {
        if (request.Length != 5) return ExceptionResponse(ReadHolding, 3);
        int address = ReadWord(request, 1);
        int count = ReadWord(request, 3);
        if (count is < 1 or > 125) return ExceptionResponse(ReadHolding, 3);
        if (address + count > registers.Length / 2) return ExceptionResponse(ReadHolding, 2);

        WriteWord(registers, StateRegister * 2, state.Job is null ? 0 : state.Outcome is null ? 1 : 2);
        WriteWord(registers, (StateRegister + 1) * 2, state.Outcome switch
        {
            null => 0, "OK" => 1, "NG" => 2, "ABORTED" => 3, _ => 4
        });
        (state.Job ?? Guid.Empty).TryWriteBytes(registers.AsSpan((StateRegister + 2) * 2, BatchBytes), bigEndian: true, out _);
        var response = new byte[2 + count * 2];
        response[0] = ReadHolding;
        response[1] = (byte)(count * 2);
        Array.Copy(registers, address * 2, response, 2, count * 2);
        return response;
    }

    private static byte[] WriteCommand(byte[] request, byte[] registers, Func<string, string> command)
    {
        if (request.Length < 6) return ExceptionResponse(WriteMultiple, 3);
        int address = ReadWord(request, 1);
        int count = ReadWord(request, 3);
        if (count is < 1 or > 123 || request[5] != count * 2 || request.Length != 6 + count * 2)
            return ExceptionResponse(WriteMultiple, 3);
        // Write the entire ID and command in one transaction to avoid acting on a partially written ID.
        if (address != 0 || count != CommandRegisters) return ExceptionResponse(WriteMultiple, 2);
        var id = new Guid(request.AsSpan(6, BatchBytes), bigEndian: true);
        int opcode = ReadWord(request, 6 + BatchBytes);
        if (id == Guid.Empty || opcode is not (1 or 2)) return ExceptionResponse(WriteMultiple, 3);

        string reply = command(opcode == 1 ? $"START {id:D}" : $"ACK {id:D}");
        Array.Copy(request, 6, registers, 0, CommandRegisters * 2);
        WriteWord(registers, (CommandRegisters + StatusRegisters - 1) * 2, reply switch
        {
            "REJECT NOT_READY" => 2,
            "REJECT NO_MATCHING_DONE" => 3,
            _ when reply.StartsWith("DUPLICATE ", StringComparison.Ordinal) => 1,
            _ => 0
        });
        return request[..5];
    }

    public sealed class Client(Stream stream)
    {
        private ushort transaction;

        public async Task<string> Exchange(string request, CancellationToken token)
        {
            bool hasCommand = request != "STATUS";
            Guid id = Guid.Empty;
            if (hasCommand)
            {
                string[] parts = request.Split(' ');
                id = Guid.ParseExact(parts[1], "D");
                var write = new byte[6 + CommandRegisters * 2];
                write[0] = WriteMultiple;
                WriteWord(write, 3, CommandRegisters);
                write[5] = CommandRegisters * 2;
                id.TryWriteBytes(write.AsSpan(6, BatchBytes), bigEndian: true, out _);
                WriteWord(write, 6 + BatchBytes, parts[0] == "START" ? 1 : 2);
                byte[] confirmed = await Request(write, token);
                if (!confirmed.AsSpan().SequenceEqual(write.AsSpan(0, 5)))
                    throw new IOException("Modbus TCP 写入回应与请求不匹配。");
            }

            byte[] reply = await Request([ReadHolding, 0, StateRegister, 0, StatusRegisters], token);
            if (reply.Length != 2 + StatusRegisters * 2 || reply[1] != StatusRegisters * 2)
                throw new IOException("Modbus TCP 寄存器数量不匹配。");
            if (hasCommand)
            {
                switch (ReadWord(reply, reply.Length - 2))
                {
                    case 1: return $"DUPLICATE {id:D}";
                    case 2: return "REJECT NOT_READY";
                    case 3: return "REJECT NO_MATCHING_DONE";
                    case not 0: throw new IOException("未知的 PLC 命令结果。");
                }
            }
            var active = new Guid(reply.AsSpan(6, BatchBytes), bigEndian: true);
            return ReadWord(reply, 2) switch
            {
                0 => "IDLE",
                1 => $"BUSY {active:D}",
                2 => $"DONE {active:D} {Outcome(ReadWord(reply, 4))}",
                _ => throw new IOException("未知的 PLC 批次状态。")
            };
        }

        private async Task<byte[]> Request(byte[] pdu, CancellationToken token)
        {
            ushort id = unchecked(++transaction);
            await SendFrame(stream, id, pdu, token);
            var frame = await ReadFrame(stream, token) ?? throw new IOException("Modbus TCP 连接已关闭。");
            if (frame.Transaction != id)
                throw new IOException("Modbus TCP 事务 ID 不匹配。");
            if (frame.Pdu.Length == 2 && frame.Pdu[0] == (pdu[0] | 0x80))
                throw new IOException($"Modbus TCP 异常码 {frame.Pdu[1]:X2}。");
            if (frame.Pdu[0] != pdu[0])
                throw new IOException("Modbus TCP 功能码不匹配。");
            return frame.Pdu;
        }

        private static string Outcome(int value) => value switch
        {
            1 => "OK", 2 => "NG", 3 => "ABORTED", 4 => "FAULT",
            _ => throw new IOException("未知的 PLC 批次结果。")
        };
    }

    private static async Task<(ushort Transaction, byte[] Pdu)?> ReadFrame(Stream stream, CancellationToken token)
    {
        var header = new byte[7];
        if (await stream.ReadAsync(header.AsMemory(0, 1), token) == 0) return null;
        await stream.ReadExactlyAsync(header.AsMemory(1), token);
        int length = ReadWord(header, 4);
        if (ReadWord(header, 2) != 0 || length is < 2 or > 254 || header[6] != UnitId)
            throw new IOException("无效的 Modbus TCP MBAP 首部（设备 ID 应为 1）。");
        var pdu = new byte[length - 1];
        await stream.ReadExactlyAsync(pdu, token);
        return (ReadWord(header, 0), pdu);
    }

    private static ValueTask SendFrame(Stream stream, ushort transaction, byte[] pdu, CancellationToken token)
    {
        var frame = new byte[7 + pdu.Length];
        WriteWord(frame, 0, transaction);
        WriteWord(frame, 4, pdu.Length + 1);
        frame[6] = UnitId;
        pdu.CopyTo(frame, 7);
        return stream.WriteAsync(frame, token);
    }

    private static ushort ReadWord(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset));
    private static void WriteWord(byte[] bytes, int offset, int value) =>
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(offset), (ushort)value);
    private static byte[] ExceptionResponse(byte function, byte code) => [(byte)(function | 0x80), code];
}

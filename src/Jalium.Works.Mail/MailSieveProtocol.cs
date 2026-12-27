using System.Globalization;
using System.Text;

namespace Jalium.Works.Mail;

/// <summary>Bounded ManageSieve wire framing. Status text, including SASL challenges, never reaches a log or the UI.</summary>
internal sealed class MailSieveProtocol(Stream stream, CancellationToken token)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly byte[] _buffer = new byte[4096];
    private int _offset, _count, _budget;

    internal async Task<List<string[]>> ReadAsync(string operation, bool authentication = false)
    {
        _budget = 512 * 1024;
        var rows = new List<string[]>();
        while (rows.Count <= 512)
        {
            string line = await LineAsync().ConfigureAwait(false);
            if (line.Length == 0) throw InvalidReply();
            string status = line.Split(' ', 2)[0];
            if (status.Equals("NO", StringComparison.OrdinalIgnoreCase) || status.Equals("BYE", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"服务器拒绝{operation}，请核对邮箱权限和服务器能力。");
            bool ok = status.Equals("OK", StringComparison.OrdinalIgnoreCase);
            if (ok && line.StartsWith("OK (WARNINGS", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"服务器在{operation}时报告警告。请到邮箱服务核查脚本和激活状态。");
            var row = new List<string>();
            int i = 0;
            while (i < line.Length)
            {
                if (line[i] == ' ') { i++; continue; }
                if (row.Count >= 64) throw InvalidReply();
                if (line[i] == '"')
                {
                    i++;
                    var value = new StringBuilder();
                    while (i < line.Length && line[i] != '"')
                    {
                        if (line[i] == '\\' && (++i >= line.Length || line[i] is not ('"' or '\\'))) throw InvalidReply();
                        value.Append(line[i++]);
                    }
                    if (i >= line.Length || line[i++] != '"') throw InvalidReply();
                    row.Add(value.ToString());
                }
                else if (line[i] == '{')
                {
                    if (line[^1] != '}' || i >= line.Length - 2 ||
                        !int.TryParse(line.AsSpan(i + 1, line.Length - i - 2), NumberStyles.None, CultureInfo.InvariantCulture, out int length) ||
                        length > 256 * 1024 || length > _budget) throw InvalidReply();
                    var bytes = new byte[length];
                    int buffered = Math.Min(length, _count - _offset);
                    Array.Copy(_buffer, _offset, bytes, 0, buffered);
                    _offset += buffered;
                    if (length > buffered) await stream.ReadExactlyAsync(bytes.AsMemory(buffered), token).ConfigureAwait(false);
                    _budget -= length;
                    row.Add(Utf8.GetString(bytes));
                    line = await LineAsync().ConfigureAwait(false);
                    i = 0;
                }
                else
                {
                    int start = i++;
                    while (i < line.Length && line[i] is not (' ' or '"' or '{')) i++;
                    row.Add(line[start..i]);
                }
            }
            if (ok) return rows;
            if (authentication) throw new InvalidOperationException("服务器要求额外认证步骤，请核对认证方式。");
            rows.Add(row.ToArray());
        }
        throw InvalidReply();
    }

    internal async Task<List<string[]>> CommandAsync(string command, string operation, string? literal = null)
    {
        if (command.Contains('\r') || command.Contains('\n')) throw InvalidReply();
        if (literal is not null)
            command += " {" + Utf8.GetByteCount(literal).ToString(CultureInfo.InvariantCulture) + "+}\r\n" + literal;
        await stream.WriteAsync(Utf8.GetBytes(command + "\r\n"), token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
        return await ReadAsync(operation, command.StartsWith("AUTHENTICATE ", StringComparison.OrdinalIgnoreCase)).ConfigureAwait(false);
    }

    private async Task<string> LineAsync()
    {
        using var bytes = new MemoryStream();
        while (bytes.Length <= 16 * 1024)
        {
            if (_offset == _count)
            {
                _count = await stream.ReadAsync(_buffer.AsMemory(), token).ConfigureAwait(false);
                if (_count == 0) throw new EndOfStreamException("规则服务器提前断开连接。");
                _offset = 0;
            }
            if (--_budget < 0) throw InvalidReply();
            byte next = _buffer[_offset++];
            if (next == 10)
            {
                int length = (int)bytes.Length;
                if (length == 0 || bytes.GetBuffer()[length - 1] != 13) throw InvalidReply();
                return Utf8.GetString(bytes.GetBuffer(), 0, length - 1);
            }
            if (next == 0 || bytes.Length != 0 && bytes.GetBuffer()[bytes.Length - 1] == 13) throw InvalidReply();
            bytes.WriteByte(next);
        }
        throw InvalidReply();
    }

    internal static InvalidDataException InvalidReply() => new("ManageSieve 服务器响应格式无效或超出容量。");
}

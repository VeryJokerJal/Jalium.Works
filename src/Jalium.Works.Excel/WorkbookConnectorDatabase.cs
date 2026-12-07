using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

internal static partial class WorkbookConnectorReader
{
    private const int DatabaseTimeout = 20;

    private static async Task<WorkbookDataTable> ReadDatabaseAsync(WorkbookDatabaseDataInput source, CancellationToken token,
        bool reportTransientFailure)
    {
        string sql = ReadQuery(source.Query);
        var connection = source.Connection ?? throw new InvalidDataException("请提供数据库连接。");
        bool opened = false;
        try
        {
            if (connection.State == ConnectionState.Closed)
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                opened = true;
            }

            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = DatabaseTimeout;
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult | CommandBehavior.SequentialAccess,
                token).ConfigureAwait(false);
            int width = CheckColumnCount(reader.FieldCount);
            var names = Enumerable.Range(0, width).Select(reader.GetName).ToImmutableArray();
            var types = Enumerable.Range(0, width).Select(index => WorkbookConnectorTableBuilder.Hint(reader.GetFieldType(index))).ToImmutableArray();
            var builder = new WorkbookConnectorTableBuilder(names, types);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                var values = ImmutableArray.CreateBuilder<FormulaValue>(width);
                for (int i = 0; i < width; i++) values.Add(WorkbookConnectorTableBuilder.Scalar(reader.GetValue(i)));
                builder.Add(values.MoveToImmutable(), token);
            }
            token.ThrowIfCancellationRequested();
            return builder.Build();
        }
        catch (Exception error) when (error is DbException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            token.ThrowIfCancellationRequested();
            const string message = "数据库连接或查询失败。请检查权限和查询语句。";
            if (reportTransientFailure && error is DbException { IsTransient: true }) throw new WorkbookTransientReadException(message);
            throw new InvalidDataException(message);
        }
        finally
        {
            if (opened)
            {
                try { await connection.CloseAsync().ConfigureAwait(false); }
                catch (Exception error) when (error is DbException or InvalidOperationException or ArgumentException or NotSupportedException)
                {
                    token.ThrowIfCancellationRequested();
                    throw new InvalidDataException("无法释放本次打开的数据库连接。");
                }
            }
        }
    }

    private static int CheckColumnCount(int count)
    {
        if (count is <= 0 or > WorkbookDataConnections.MaximumColumns)
            throw new InvalidDataException("数据库查询须返回 1 至 128 列。");
        return count;
    }

    // Connector statements accept a single SELECT, optionally preceded by WITH.
    private static string ReadQuery(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql) || sql.Length > 32_767 || sql.Contains('\0')) throw InvalidQuery();

        bool started = false, foundSelect = false, ended = false;
        int depth = 0;
        for (int position = 0; position < sql.Length;)
        {
            char character = sql[position];
            var rest = sql.AsSpan(position);
            if (char.IsWhiteSpace(character))
            {
                position++;
                continue;
            }
            if (rest.StartsWith("--", StringComparison.Ordinal))
            {
                int lineBreak = rest.IndexOfAny('\r', '\n');
                position += lineBreak < 0 ? rest.Length : lineBreak;
                continue;
            }
            if (rest.StartsWith("/*", StringComparison.Ordinal))
            {
                if (rest.StartsWith("/*!", StringComparison.Ordinal)) throw InvalidQuery();
                position = SkipSqlComment(sql, position);
                continue;
            }
            if (ended) throw InvalidQuery();
            if (char.IsAsciiLetter(character) || character == '_')
            {
                int start = position++;
                while (position < sql.Length && (char.IsLetterOrDigit(sql[position]) || sql[position] is '_' or '$')) position++;
                string word = sql[start..position].ToUpperInvariant();
                if (!started && word is not ("SELECT" or "WITH")) throw InvalidQuery();
                if (word is "INSERT" or "UPDATE" or "DELETE" or "MERGE" or "INTO" or "CREATE" or "DROP" or "ALTER" or "TRUNCATE" ||
                    word is "ATTACH" or "DETACH" or "EXEC" or "EXECUTE" or "CALL") throw InvalidQuery();
                if (depth == 0 && word == "SELECT") foundSelect = true;
                started = true;
                continue;
            }
            if (!started) throw InvalidQuery();
            if (character is '\'' or '"' or '[' or '\x60')
            {
                position = SkipSqlQuote(sql, position, character == '[' ? ']' : character);
                continue;
            }
            if (character == '$' && TrySkipDollarQuote(sql, ref position)) continue;
            switch (character)
            {
                case '(':
                    depth++;
                    break;
                case ')':
                    if (--depth < 0) throw InvalidQuery();
                    break;
                case ';':
                    if (depth != 0) throw InvalidQuery();
                    ended = true;
                    break;
            }
            position++;
        }

        if (!foundSelect || depth != 0) throw InvalidQuery();
        return sql;
    }

    private static int SkipSqlComment(string sql, int position)
    {
        position += 2;
        while (position + 1 < sql.Length)
        {
            var pair = sql.AsSpan(position, 2);
            if (pair.SequenceEqual("/*"))
            {
                // Some drivers end nested comments at the first close marker.
                throw InvalidQuery();
            }
            if (pair.SequenceEqual("*/")) return position + 2;
            position++;
        }
        throw InvalidQuery();
    }

    private static int SkipSqlQuote(string sql, int position, char quote)
    {
        while (++position < sql.Length)
        {
            if (sql[position] == '\\' && position + 1 < sql.Length && sql[position + 1] == quote)
                throw InvalidQuery();
            if (sql[position] != quote) continue;
            if (position + 1 < sql.Length && sql[position + 1] == quote) position++;
            else return position + 1;
        }
        throw InvalidQuery();
    }

    private static bool TrySkipDollarQuote(string sql, ref int position)
    {
        int end = position + 1;
        while (end < sql.Length && (char.IsAsciiLetterOrDigit(sql[end]) || sql[end] == '_')) end++;
        if (end == sql.Length || sql[end] != '$') return false;
        var tag = sql.AsSpan(position, end - position + 1);
        int offset = sql.AsSpan(end + 1).IndexOf(tag, StringComparison.Ordinal);
        if (offset < 0) throw InvalidQuery();
        position = end + 1 + offset + tag.Length;
        return true;
    }

    private static InvalidDataException InvalidQuery() => new("请输入一条返回数据的 SELECT 查询，可包含 WITH。");
}

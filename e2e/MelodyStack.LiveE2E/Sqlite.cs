using Microsoft.Data.Sqlite;

namespace MelodyStack.LiveE2E;

internal sealed class Sqlite : IDisposable
{
    private readonly SqliteConnection _connection;

    public Sqlite(string path, bool writable)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"SQLite database not found: {path}", path);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = writable ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Shared,
            DefaultTimeout = 30,
            Pooling = false,
        };
        _connection = new SqliteConnection(builder.ToString());
        _connection.Open();
        using var pragma = _connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=30000;";
        pragma.ExecuteNonQuery();
    }

    public List<Dictionary<string, object?>> Query(
        string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var rows = new List<Dictionary<string, object?>>();
        while (reader.Read())
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < reader.FieldCount; index++)
                row[reader.GetName(index)] = reader.IsDBNull(index) ? null : reader.GetValue(index);
            rows.Add(row);
        }
        return rows;
    }

    public object? Scalar(string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command.ExecuteScalar();
    }

    public int Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _connection.Dispose();
        SqliteConnection.ClearAllPools();
    }

    public static string? Text(Dictionary<string, object?> row, string name) =>
        row.TryGetValue(name, out var value) ? value?.ToString() : null;

    public static long? Number(Dictionary<string, object?> row, string name)
    {
        if (!row.TryGetValue(name, out var value) || value is null) return null;
        return value switch
        {
            long l => l,
            int i => i,
            double d => (long)d,
            _ => long.TryParse(value.ToString(), out var parsed) ? parsed : null,
        };
    }

    public static bool Flag(Dictionary<string, object?> row, string name) =>
        Number(row, name) is > 0;
}

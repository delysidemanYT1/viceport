using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PortCatalog;

internal sealed class StateStore
{
    private readonly string connectionString;
    static StateStore() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());

    public StateStore(string root)
    {
        Directory.CreateDirectory(root);
        connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "catalogue.db") }.ToString();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TABLE IF NOT EXISTS state (key TEXT PRIMARY KEY, value TEXT NOT NULL)";
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }

    public T? Get<T>(string key)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT value FROM state WHERE key=$key";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() is string value ? JsonSerializer.Deserialize<T>(value, Catalog.Json) : default;
    }

    public void Set<T>(string key, T value) => SetMany((key, value));

    public void SetMany(params (string Key, object? Value)[] values)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        foreach (var (key, value) in values)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO state VALUES ($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(value, Catalog.Json));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}

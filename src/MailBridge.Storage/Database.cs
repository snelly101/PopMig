using System.Text;
using Microsoft.Data.Sqlite;

namespace MailBridge.Storage;

/// <summary>
/// Single-connection SQLite wrapper. All access is serialised by one lock, which gives safe concurrency for
/// an agent with a handful of worker threads; WAL keeps readers (CLI status, UI) cheap. Statements use '?'
/// placeholders that are bound positionally.
/// </summary>
public sealed class Database : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly Lock _gate = new();
    private SqliteTransaction? _tx;
    private int _txDepth;

    public string Path { get; }

    public Database(string path)
    {
        Path = path;
        var cs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, ForeignKeys = true }.ToString();
        _conn = new SqliteConnection(cs);
        _conn.Open();
        // FULL: the operation journal must survive power loss, since it is what prevents blind retries.
        foreach (var pragma in new[] { "PRAGMA journal_mode=WAL", "PRAGMA synchronous=FULL", "PRAGMA busy_timeout=15000", "PRAGMA temp_store=MEMORY" })
            Exec(pragma);
    }

    public static long Now(TimeProvider time) => time.GetUtcNow().ToUnixTimeMilliseconds();
    public static long? Ms(DateTimeOffset? d) => d?.ToUnixTimeMilliseconds();
    public static DateTimeOffset? Date(long? ms) => ms == null ? null : DateTimeOffset.FromUnixTimeMilliseconds(ms.Value);

    private SqliteCommand Command(string sql, object?[] args)
    {
        var cmd = _conn.CreateCommand();
        cmd.Transaction = _tx;
        if (args.Length == 0) { cmd.CommandText = sql; return cmd; }
        var sb = new StringBuilder(sql.Length + args.Length * 3);
        var n = 0;
        foreach (var ch in sql)
        {
            if (ch == '?') sb.Append("@p").Append(n++); else sb.Append(ch);
        }
        if (n != args.Length) throw new ArgumentException($"SQL expects {n} parameters but {args.Length} were supplied: {sql}");
        cmd.CommandText = sb.ToString();
        for (var i = 0; i < args.Length; i++)
        {
            var v = args[i];
            cmd.Parameters.AddWithValue("@p" + i, v switch
            {
                null => DBNull.Value,
                bool b => b ? 1L : 0L,
                Enum e => Convert.ToInt64(e),
                DateTimeOffset d => d.ToUnixTimeMilliseconds(),
                _ => v,
            });
        }
        return cmd;
    }

    public int Exec(string sql, params object?[] args)
    {
        lock (_gate) { using var cmd = Command(sql, args); return cmd.ExecuteNonQuery(); }
    }

    /// <summary>INSERT and return the new rowid.</summary>
    public long Insert(string sql, params object?[] args)
    {
        lock (_gate)
        {
            using var cmd = Command(sql + "; SELECT last_insert_rowid();", args);
            return (long)cmd.ExecuteScalar()!;
        }
    }

    public T? Scalar<T>(string sql, params object?[] args)
    {
        lock (_gate)
        {
            using var cmd = Command(sql, args);
            var v = cmd.ExecuteScalar();
            if (v is null or DBNull) return default;
            var t = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            return (T)Convert.ChangeType(v, t);
        }
    }

    public List<T> Query<T>(string sql, Func<Row, T> map, params object?[] args)
    {
        lock (_gate)
        {
            using var cmd = Command(sql, args);
            using var reader = cmd.ExecuteReader();
            var list = new List<T>();
            var row = new Row(reader);
            while (reader.Read()) list.Add(map(row));
            return list;
        }
    }

    public T? QueryOne<T>(string sql, Func<Row, T> map, params object?[] args) where T : class
    {
        var list = Query(sql, map, args);
        return list.Count > 0 ? list[0] : null;
    }

    /// <summary>Run a unit of work atomically. Nested calls join the outer transaction.</summary>
    public void Tx(Action work) => Tx(() => { work(); return 0; });

    public T Tx<T>(Func<T> work)
    {
        lock (_gate)
        {
            if (_txDepth++ == 0) _tx = _conn.BeginTransaction();
            try
            {
                var result = work();
                if (--_txDepth == 0) { _tx!.Commit(); _tx.Dispose(); _tx = null; }
                return result;
            }
            catch
            {
                if (_tx != null) { try { _tx.Rollback(); } catch { /* connection already broken */ } _tx.Dispose(); _tx = null; }
                _txDepth = 0;
                throw;
            }
        }
    }

    public string IntegrityCheck() => Scalar<string>("PRAGMA integrity_check") ?? "unknown";

    public void Checkpoint() => Exec("PRAGMA wal_checkpoint(TRUNCATE)");

    public void Dispose()
    {
        lock (_gate) { _tx?.Dispose(); _conn.Dispose(); }
        SqliteConnection.ClearAllPools();
    }
}

public readonly struct Row(SqliteDataReader r)
{
    public long L(int i) => r.GetInt64(i);
    public long? LN(int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
    public int I(int i) => r.GetInt32(i);
    public bool B(int i) => !r.IsDBNull(i) && r.GetInt64(i) != 0;
    public string S(int i) => r.IsDBNull(i) ? "" : r.GetString(i);
    public string? SN(int i) => r.IsDBNull(i) ? null : r.GetString(i);
    public DateTimeOffset? D(int i) => r.IsDBNull(i) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(i));
    public T E<T>(int i) where T : struct, Enum => (T)Enum.ToObject(typeof(T), r.GetInt32(i));
}

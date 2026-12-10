using System.Text;
using Microsoft.Data.Sqlite;

namespace MailBridge.Storage;

/// <summary>
/// Single-connection SQLite wrapper. All access is serialised by one lock, which gives safe concurrency for
/// an agent with a handful of worker threads; WAL keeps readers (CLI status, UI) cheap. Statements use '?'
/// placeholders that are bound positionally. Compiled statements are kept and reused, most recently used
/// first, so a statement that runs for every message is parsed once.
/// </summary>
public sealed class Database : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly Lock _gate = new();
    private SqliteTransaction? _tx;
    private int _txDepth;
    private bool _txCondemned;

    private const int StatementCacheSize = 512;
    private sealed record Statement(string Sql, SqliteCommand Command, int Placeholders) { public bool Busy; }
    private readonly Dictionary<string, LinkedListNode<Statement>> _statements = new();
    private readonly LinkedList<Statement> _recent = new();

    public string Path { get; }

    public Database(string path)
    {
        Path = path;
        var cs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, ForeignKeys = true }.ToString();
        _conn = new SqliteConnection(cs);
        try
        {
            _conn.Open();
            // FULL: the operation journal must survive power loss, since it is what prevents blind retries.
            foreach (var pragma in new[] { "PRAGMA journal_mode=WAL", "PRAGMA synchronous=FULL", "PRAGMA busy_timeout=15000", "PRAGMA temp_store=MEMORY" })
                Exec(pragma);
        }
        catch
        {
            // A file that is not a database fails at the first statement, after the file was opened. Let go of it:
            // on Windows an open handle would stop anyone (including "remove local state") from deleting the file.
            _conn.Dispose();
            SqliteConnection.ClearAllPools();
            throw;
        }
    }

    public static long Now(TimeProvider time) => time.GetUtcNow().ToUnixTimeMilliseconds();
    public static long? Ms(DateTimeOffset? d) => d?.ToUnixTimeMilliseconds();
    public static DateTimeOffset? Date(long? ms) => ms == null ? null : DateTimeOffset.FromUnixTimeMilliseconds(ms.Value);

    /// <summary>
    /// The compiled statement for a piece of SQL, with its parameters bound. Callers hold the lock and hand the
    /// statement back with <see cref="Release"/>. A statement that is still being read (a nested call with the
    /// same text) is never handed out twice: the nested caller gets one of its own, which is not kept.
    /// </summary>
    private Statement Prepare(string sql, object?[] args)
    {
        // Text passed without arguments runs exactly as written (a script may contain a literal question mark),
        // so it is kept apart from the same text used with arguments.
        var key = args.Length == 0 ? "\0" + sql : sql;
        Statement statement;
        if (_statements.TryGetValue(key, out var node) && !node.Value.Busy)
        {
            statement = node.Value;
            _recent.Remove(node);
            _recent.AddFirst(node);
        }
        else
        {
            var cmd = _conn.CreateCommand();
            var n = 0;
            if (args.Length == 0) cmd.CommandText = sql;
            else
            {
                var sb = new StringBuilder(sql.Length + args.Length * 3);
                foreach (var ch in sql)
                {
                    if (ch == '?') sb.Append("@p").Append(n++); else sb.Append(ch);
                }
                cmd.CommandText = sb.ToString();
            }
            statement = new Statement(key, cmd, n);
            if (node == null)
            {
                _statements[key] = _recent.AddFirst(statement);
                for (var oldest = _recent.Last; _statements.Count > StatementCacheSize && oldest != null; oldest = oldest.Previous)
                {
                    if (oldest.Value.Busy || ReferenceEquals(oldest.Value, statement)) continue;
                    _statements.Remove(oldest.Value.Sql);
                    oldest.Value.Command.Dispose();
                    _recent.Remove(oldest);
                    break;
                }
            }
        }
        if (statement.Placeholders != args.Length)
        {
            Release(statement);
            throw new ArgumentException($"SQL expects {statement.Placeholders} parameters but {args.Length} were supplied: {sql}");
        }
        statement.Busy = true;
        var command = statement.Command;
        command.Transaction = _tx;
        command.Parameters.Clear();
        for (var i = 0; i < args.Length; i++)
        {
            var v = args[i];
            command.Parameters.AddWithValue("@p" + i, v switch
            {
                null => DBNull.Value,
                bool b => b ? 1L : 0L,
                Enum e => Convert.ToInt64(e),
                DateTimeOffset d => d.ToUnixTimeMilliseconds(),
                _ => v,
            });
        }
        return statement;
    }

    private void Release(Statement statement)
    {
        statement.Busy = false;
        // One that was made for a nested call, or pushed out of the cache meanwhile, is not kept.
        if (!_statements.TryGetValue(statement.Sql, out var kept) || !ReferenceEquals(kept.Value, statement)) statement.Command.Dispose();
    }

    public int Exec(string sql, params object?[] args)
    {
        lock (_gate)
        {
            var statement = Prepare(sql, args);
            try { return statement.Command.ExecuteNonQuery(); }
            finally { Release(statement); }
        }
    }

    /// <summary>INSERT and return the new rowid.</summary>
    public long Insert(string sql, params object?[] args)
    {
        lock (_gate)
        {
            var statement = Prepare(sql + "; SELECT last_insert_rowid();", args);
            try { return (long)statement.Command.ExecuteScalar()!; }
            finally { Release(statement); }
        }
    }

    public T? Scalar<T>(string sql, params object?[] args)
    {
        lock (_gate)
        {
            var statement = Prepare(sql, args);
            try
            {
                var v = statement.Command.ExecuteScalar();
                if (v is null or DBNull) return default;
                var t = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
                return (T)Convert.ChangeType(v, t);
            }
            finally { Release(statement); }
        }
    }

    public List<T> Query<T>(string sql, Func<Row, T> map, params object?[] args)
    {
        lock (_gate)
        {
            var statement = Prepare(sql, args);
            try
            {
                using var reader = statement.Command.ExecuteReader();
                var list = new List<T>();
                var row = new Row(reader);
                while (reader.Read()) list.Add(map(row));
                return list;
            }
            finally { Release(statement); }
        }
    }

    public T? QueryOne<T>(string sql, Func<Row, T> map, params object?[] args) where T : class
    {
        var list = Query(sql, map, args);
        return list.Count > 0 ? list[0] : null;
    }

    /// <summary>
    /// Run a unit of work atomically. Nested calls join the outer transaction: everything is committed when the
    /// outermost unit ends, or nothing is. A nested unit that throws condemns the whole transaction, even when the
    /// caller catches the exception and carries on: whatever else is done inside the outer unit is rolled back
    /// with it, and the outermost call ends by throwing, so that nobody takes half a unit of work for done.
    /// </summary>
    public void Tx(Action work) => Tx(() => { work(); return 0; });

    public T Tx<T>(Func<T> work)
    {
        lock (_gate)
        {
            var outermost = _txDepth == 0;
            if (outermost)
            {
                _tx = _conn.BeginTransaction();
                _txCondemned = false;
            }
            _txDepth++;
            T result;
            try { result = work(); }
            catch
            {
                _txDepth--;
                if (outermost) RollBack(); else _txCondemned = true;
                throw;
            }
            _txDepth--;
            if (!outermost) return result;
            if (_txCondemned)
            {
                RollBack();
                throw new InvalidOperationException("The transaction was rolled back because a nested unit of work inside it failed. Nothing of it was saved.");
            }
            try { _tx!.Commit(); }
            catch { RollBack(); throw; }
            _tx.Dispose();
            _tx = null;
            return result;
        }
    }

    /// <summary>End the open transaction without saving. Callers hold the lock and are the outermost unit.</summary>
    private void RollBack()
    {
        _txCondemned = false;
        if (_tx == null) return;
        try { _tx.Rollback(); } catch { /* connection already broken */ }
        _tx.Dispose();
        _tx = null;
    }

    public string IntegrityCheck() => Scalar<string>("PRAGMA integrity_check") ?? "unknown";

    public void Checkpoint() => Exec("PRAGMA wal_checkpoint(TRUNCATE)");

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var statement in _recent) statement.Command.Dispose();
            _recent.Clear();
            _statements.Clear();
            _tx?.Dispose();
            _conn.Dispose();
        }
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

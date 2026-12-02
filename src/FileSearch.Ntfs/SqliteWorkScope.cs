using Microsoft.Data.Sqlite;

namespace FileSearch.Ntfs;

/// <summary>Cooperative cancellation on the executing connection, never a pooled foreign handle.</summary>
public sealed class SqliteWorkScope : IDisposable
{
    private static readonly AsyncLocal<SqliteWorkScope?> Current = new();
    private readonly SqliteWorkScope? previous;
    private readonly CancellationToken token;
    private readonly Action? yield;
    private readonly Action? published;
    public static CancellationToken Token => Current.Value?.token ?? default;

    public SqliteWorkScope(CancellationToken token, Action? yield = null, Action? published = null)
    {
        previous = Current.Value;
        this.token = token;
        this.yield = yield ?? previous?.yield;
        this.published = published ?? previous?.published;
        Current.Value = this;
    }

    public static void Yield(bool changed = false)
    {
        Token.ThrowIfCancellationRequested();
        if (changed) Current.Value?.published?.Invoke();
        Current.Value?.yield?.Invoke();
        Token.ThrowIfCancellationRequested();
    }

    public static SqliteConnection Open(string connectionString)
    {
        Token.ThrowIfCancellationRequested();
        var db = new WorkConnection(connectionString);
        try
        {
            db.Open();
            SQLitePCL.raw.sqlite3_progress_handler(db.Handle, 1000, _ => Token.IsCancellationRequested ? 1 : 0, null);
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    public void Dispose() => Current.Value = previous;

    private sealed class WorkConnection(string connectionString) : SqliteConnection(connectionString)
    {
        public override void Close()
        {
            if (State == System.Data.ConnectionState.Open)
                SQLitePCL.raw.sqlite3_progress_handler(Handle, 0, null, null);
            base.Close();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Close();
            base.Dispose(disposing);
        }
    }
}

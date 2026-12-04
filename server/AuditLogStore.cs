using Microsoft.Data.Sqlite;

namespace ViewX.Server;

public sealed record AuditLogEntry(
    long Id,
    string Timestamp,
    long CreatedMs,
    string Ip,
    string Actor,
    string Action,
    string Target,
    string Detail,
    string Status,
    string UserAgent);

public sealed record AuditLogPage(
    IReadOnlyList<AuditLogEntry> Items,
    long Total,
    int Offset,
    int Limit);

public sealed class AuditLogStore
{
    private readonly string connectionString;

    public AuditLogStore(string path)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            ForeignKeys = true,
            DefaultTimeout = 5,
            Pooling = false
        }.ToString();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS audit_logs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                timestamp TEXT NOT NULL,
                created_ms INTEGER NOT NULL,
                ip TEXT NOT NULL,
                actor TEXT NOT NULL,
                action TEXT NOT NULL,
                target TEXT NOT NULL,
                detail TEXT NOT NULL,
                status TEXT NOT NULL,
                user_agent TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_audit_logs_time ON audit_logs(created_ms DESC, id DESC);
            CREATE INDEX IF NOT EXISTS ix_audit_logs_actor ON audit_logs(actor, id DESC);
            CREATE INDEX IF NOT EXISTS ix_audit_logs_ip ON audit_logs(ip, id DESC);
            """;
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }

    private static string Truncate(string? value, int maxLen, string fallback = "")
    {
        var text = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        return text.Length <= maxLen ? text : text[..maxLen];
    }

    public AuditLogEntry Append(
        string ip,
        string actor,
        string action,
        string? target = null,
        string? detail = null,
        string status = "ok",
        string? userAgent = null)
    {
        var now = DateTimeOffset.Now;
        var timestamp = now.ToString("O");
        var createdMs = now.ToUnixTimeMilliseconds();
        var cleanIp = Truncate(ip, 100, "unknown");
        var cleanActor = Truncate(actor, 100, "anonymous");
        var cleanAction = Truncate(action, 64, "unknown");
        var cleanTarget = Truncate(target, 200);
        var cleanDetail = Truncate(detail, 2000);
        var cleanStatus = status == "error" ? "error" : "ok";
        var cleanUa = Truncate(userAgent, 500);

        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO audit_logs(timestamp, created_ms, ip, actor, action, target, detail, status, user_agent)
            VALUES($ts, $ms, $ip, $actor, $action, $target, $detail, $status, $ua);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$ts", timestamp);
        command.Parameters.AddWithValue("$ms", createdMs);
        command.Parameters.AddWithValue("$ip", cleanIp);
        command.Parameters.AddWithValue("$actor", cleanActor);
        command.Parameters.AddWithValue("$action", cleanAction);
        command.Parameters.AddWithValue("$target", cleanTarget);
        command.Parameters.AddWithValue("$detail", cleanDetail);
        command.Parameters.AddWithValue("$status", cleanStatus);
        command.Parameters.AddWithValue("$ua", cleanUa);
        var id = Convert.ToInt64(command.ExecuteScalar());
        return new AuditLogEntry(id, timestamp, createdMs, cleanIp, cleanActor, cleanAction, cleanTarget, cleanDetail, cleanStatus, cleanUa);
    }

    public AuditLogPage List(
        int offset = 0,
        int limit = 50,
        string? actor = null,
        string? ip = null,
        string? action = null,
        string? search = null,
        long? fromMs = null,
        long? toMs = null)
    {
        using var db = Open();
        var filters = new List<string>();
        void AddParams(SqliteCommand cmd)
        {
            if (!string.IsNullOrWhiteSpace(actor))
                cmd.Parameters.AddWithValue("$actor", $"%{actor.Trim()}%");
            if (!string.IsNullOrWhiteSpace(ip))
                cmd.Parameters.AddWithValue("$ip", $"%{ip.Trim()}%");
            if (!string.IsNullOrWhiteSpace(action))
                cmd.Parameters.AddWithValue("$action", action.Trim());
            if (!string.IsNullOrWhiteSpace(search))
                cmd.Parameters.AddWithValue("$search", $"%{search.Trim()}%");
            if (fromMs is not null)
                cmd.Parameters.AddWithValue("$from", fromMs.Value);
            if (toMs is not null)
                cmd.Parameters.AddWithValue("$to", toMs.Value);
        }

        if (!string.IsNullOrWhiteSpace(actor)) filters.Add("actor LIKE $actor");
        if (!string.IsNullOrWhiteSpace(ip)) filters.Add("ip LIKE $ip");
        if (!string.IsNullOrWhiteSpace(action)) filters.Add("action = $action");
        if (!string.IsNullOrWhiteSpace(search))
            filters.Add("(actor LIKE $search OR ip LIKE $search OR action LIKE $search OR target LIKE $search OR detail LIKE $search)");
        if (fromMs is not null) filters.Add("created_ms >= $from");
        if (toMs is not null) filters.Add("created_ms <= $to");

        var where = filters.Count > 0 ? "WHERE " + string.Join(" AND ", filters) : "";

        using var countCmd = db.CreateCommand();
        countCmd.CommandText = $"SELECT COUNT(*) FROM audit_logs {where}";
        AddParams(countCmd);
        var total = Convert.ToInt64(countCmd.ExecuteScalar());

        using var listCmd = db.CreateCommand();
        listCmd.CommandText = $"""
            SELECT id, timestamp, created_ms, ip, actor, action, target, detail, status, user_agent
            FROM audit_logs {where}
            ORDER BY id DESC
            LIMIT $limit OFFSET $offset
            """;
        AddParams(listCmd);
        listCmd.Parameters.AddWithValue("$limit", limit);
        listCmd.Parameters.AddWithValue("$offset", offset);

        var items = new List<AuditLogEntry>();
        using var reader = listCmd.ExecuteReader();
        while (reader.Read())
        {
            items.Add(new AuditLogEntry(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8),
                reader.GetString(9)));
        }

        return new AuditLogPage(items, total, offset, limit);
    }
}

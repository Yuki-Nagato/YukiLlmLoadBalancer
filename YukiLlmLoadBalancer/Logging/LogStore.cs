using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace YukiLlmLoadBalancer.Logging;

public sealed class LogFilter {
    public string? Model { get; set; }
    public string? Ip { get; set; }
    public int? Port { get; set; }
    public string? Upstream { get; set; }
    public int? Status { get; set; }
    public string? Keyword { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public int PageNumber { get; set; } = 1;
}

public sealed record DailyStats(long Count, long Success, double? FirstTokenMs, long[] Hourly);

public sealed class LogStore : BackgroundService {
    public const int PageSize = 30;
    private readonly LogOptions _options;
    private readonly ILogger<LogStore> _logger;
    private readonly Channel<RequestLog> _queue;
    private readonly string _connectionString;
    private long _dropped;
    public long Dropped => Interlocked.Read(ref _dropped);
    public bool Enabled => _options.Enabled;

    public LogStore(LogOptions options, ILogger<LogStore> logger) {
        _options = options;
        _logger = logger;
        if (options.MaxBodyChars <= 0 || options.MaxBodyChars == int.MaxValue || options.QueueCapacity <= 0 ||
            options.RetentionSeconds is double retention && !double.IsFinite(retention)) {
            throw new InvalidOperationException("Invalid request log configuration.");
        }
        Duration.Delay(options.CleanupIntervalSeconds);
        _queue = Channel.CreateBounded<RequestLog>(new BoundedChannelOptions(options.QueueCapacity) { SingleReader = true });
        _connectionString = new SqliteConnectionStringBuilder {
            DataSource = Path.GetFullPath(options.DatabasePath),
            ForeignKeys = true
        }.ToString();
    }

    private SqliteConnection Open() {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        return db;
    }

    public override Task StartAsync(CancellationToken cancellationToken) {
        if (Enabled) {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_options.DatabasePath))!);
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS requests(
                    id TEXT PRIMARY KEY, created INTEGER NOT NULL, meta TEXT NOT NULL,
                    model TEXT AS (meta ->> 'Model'), ip TEXT AS (meta ->> 'ClientIp'),
                    port INTEGER AS (meta ->> 'ClientPort'), status INTEGER AS (meta ->> 'Status')
                );
                CREATE INDEX IF NOT EXISTS by_time ON requests(created DESC);
                CREATE INDEX IF NOT EXISTS by_model ON requests(model, created DESC);
                CREATE INDEX IF NOT EXISTS by_client ON requests(ip, created DESC);
                CREATE TABLE IF NOT EXISTS contents(
                    id TEXT PRIMARY KEY REFERENCES requests(id) ON DELETE CASCADE, request TEXT, response TEXT, headers TEXT
                );
                CREATE TABLE IF NOT EXISTS attempts(
                    id TEXT REFERENCES requests(id) ON DELETE CASCADE, seq INTEGER, data TEXT NOT NULL,
                    upstream TEXT AS (data ->> 'UpstreamId'), PRIMARY KEY(id, seq)
                );
                CREATE INDEX IF NOT EXISTS by_upstream ON attempts(upstream, id);
                """;
            command.ExecuteNonQuery();
            // Databases created before request headers were recorded lack this column.
            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('contents') WHERE name = 'headers'";
            if ((long)command.ExecuteScalar()! == 0) {
                command.CommandText = "ALTER TABLE contents ADD COLUMN headers TEXT";
                command.ExecuteNonQuery();
            }
            Cleanup(db);
        }
        return base.StartAsync(cancellationToken);
    }

    public void Enqueue(RequestLog entry) {
        if (Enabled && !_queue.Writer.TryWrite(entry)) {
            Interlocked.Increment(ref _dropped);
            _logger.LogWarning("Request log queue full or closed; dropped {Id}", entry.Id);
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken) {
        _queue.Writer.TryComplete();
        return base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (!Enabled) {
            return;
        }
        using var db = Open();
        var interval = Duration.Delay(_options.CleanupIntervalSeconds);
        var cleanup = Task.Delay(interval, stoppingToken);
        var ready = _queue.Reader.WaitToReadAsync().AsTask();
        while (true) {
            if (!stoppingToken.IsCancellationRequested && await Task.WhenAny(cleanup, ready) == cleanup) {
                try {
                    Cleanup(db);
                }
                catch (SqliteException ex) {
                    _logger.LogError(ex, "Log retention cleanup failed");
                }
                cleanup = Task.Delay(interval, stoppingToken);
                continue;
            }
            if (!await ready) {
                return;
            }
            var batch = new List<RequestLog>();
            while (batch.Count < 64 && _queue.Reader.TryRead(out var entry)) {
                batch.Add(entry);
            }
            try {
                using var transaction = db.BeginTransaction();
                foreach (var entry in batch) {
                    Insert(db, transaction, entry);
                }
                transaction.Commit();
            }
            catch (SqliteException ex) {
                Interlocked.Add(ref _dropped, batch.Count);
                _logger.LogError(ex, "Unable to persist {Count} request logs", batch.Count);
            }
            ready = _queue.Reader.WaitToReadAsync().AsTask();
        }
    }

    private void Cleanup(SqliteConnection db) {
        if (_options.RetentionSeconds is not > 0) {
            return;
        }
        using var command = db.CreateCommand();
        command.CommandText = "DELETE FROM requests WHERE created < $cutoff";
        command.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _options.RetentionSeconds.Value * 1000);
        command.ExecuteNonQuery();
    }

    private static void Insert(SqliteConnection db, SqliteTransaction transaction, RequestLog entry) {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO requests(id, created, meta) VALUES ($id, $created, $meta);
            INSERT INTO contents(id, request, response, headers) VALUES ($id, $request, $response, $headers);
            """;
        command.Parameters.AddWithValue("$id", entry.Id);
        command.Parameters.AddWithValue("$created", entry.CreatedAt.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$meta", JsonSerializer.Serialize(entry));
        command.Parameters.AddWithValue("$headers", (object?)entry.RequestHeaders ?? DBNull.Value);
        command.Parameters.AddWithValue("$request", (object?)entry.RequestBody ?? DBNull.Value);
        command.Parameters.AddWithValue("$response", (object?)entry.ResponseBody ?? DBNull.Value);
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO attempts(id, seq, data) VALUES ($id, $seq, $data)";
        var seq = command.Parameters.Add("$seq", SqliteType.Integer);
        var data = command.Parameters.Add("$data", SqliteType.Text);
        for (var i = 0; i < entry.Attempts.Count; ++i) {
            seq.Value = i;
            data.Value = JsonSerializer.Serialize(entry.Attempts[i]);
            command.ExecuteNonQuery();
        }
    }

    public List<RequestLog> Search(LogFilter filter) {
        if (!Enabled) {
            return [];
        }
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT meta FROM requests r WHERE 1=1";
        void Where(string clause, string key, object? value) {
            if (value == null || value is "") {
                return;
            }
            command.CommandText += " AND " + clause;
            command.Parameters.AddWithValue(key, value);
        }
        static long? Utc(DateTime? date) => date.HasValue ?
            new DateTimeOffset(DateTime.SpecifyKind(date.Value, DateTimeKind.Utc)).ToUnixTimeMilliseconds() : null;
        Where("created >= $start", "$start", Utc(filter.From));
        Where("created <= $end", "$end", Utc(filter.To));
        Where("model = $model", "$model", filter.Model);
        Where("ip = $ip", "$ip", filter.Ip);
        Where("port = $port", "$port", filter.Port);
        Where("status = $status", "$status", filter.Status);
        Where("id IN (SELECT id FROM attempts WHERE upstream = $node)", "$node", filter.Upstream);
        Where("""
            (instr(r.id, $keyword) OR EXISTS(
                SELECT 1 FROM contents c WHERE c.id = r.id AND
                    (instr(c.request, $keyword) OR instr(c.response, $keyword) OR instr(c.headers, $keyword) OR
                     EXISTS(SELECT 1 FROM json_tree(CASE WHEN json_valid(c.request) THEN c.request END, '$.messages')
                            WHERE type = 'text' AND instr(atom, $keyword)))))
            """, "$keyword", filter.Keyword);
        command.CommandText += " ORDER BY created DESC, id DESC LIMIT $take OFFSET $skip";
        command.Parameters.AddWithValue("$take", PageSize + 1);
        command.Parameters.AddWithValue("$skip", (Math.Max(1, filter.PageNumber) - 1L) * PageSize);
        using var reader = command.ExecuteReader();
        var result = new List<RequestLog>();
        while (reader.Read()) {
            result.Add(JsonSerializer.Deserialize<RequestLog>(reader.GetString(0))!);
        }
        return result;
    }

    public RequestLog? Get(string id) {
        if (!Enabled) {
            return null;
        }
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT meta, request, response, headers FROM requests JOIN contents USING(id) WHERE id = $id;
            SELECT data FROM attempts WHERE id = $id ORDER BY seq;
            """;
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) {
            return null;
        }
        var log = JsonSerializer.Deserialize<RequestLog>(reader.GetString(0))!;
        log.RequestBody = reader.IsDBNull(1) ? null : reader.GetString(1);
        log.ResponseBody = reader.IsDBNull(2) ? null : reader.GetString(2);
        log.RequestHeaders = reader.IsDBNull(3) ? null : reader.GetString(3);
        reader.NextResult();
        while (reader.Read()) {
            log.Attempts.Add(JsonSerializer.Deserialize<AttemptLog>(reader.GetString(0))!);
        }
        return log;
    }

    public DailyStats Today() {
        var hourly = new long[24];
        if (!Enabled) {
            return new(0, 0, null, hourly);
        }
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*), COALESCE(SUM(meta ->> 'Success'),0), AVG(meta ->> 'FirstTokenMs')
            FROM requests WHERE created >= $today;
            SELECT (created - $today) / 3600000, COUNT(*) FROM requests
            WHERE created >= $today AND created < $today + 86400000 GROUP BY 1;
            """;
        command.Parameters.AddWithValue("$today", new DateTimeOffset(DateTime.UtcNow.Date).ToUnixTimeMilliseconds());
        using var reader = command.ExecuteReader();
        reader.Read();
        var stats = new DailyStats(reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetDouble(2), hourly);
        reader.NextResult();
        while (reader.Read()) {
            hourly[reader.GetInt32(0)] = reader.GetInt64(1);
        }
        return stats;
    }
}

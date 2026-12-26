using Dapper;
using Microsoft.Data.Sqlite;

namespace YukiLlmLoadBalancer;

public sealed class LogFilter {
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public string? Model { get; set; }
    public bool OnlyFailed { get; set; }
    public string? Keyword { get; set; }
    public int Page { get; set; } = 1;
}

/// <summary>Stores request logs in SQLite.</summary>
public sealed class RequestLogStore {
    public const int PageSize = 50;

    private const string Schema = """
        PRAGMA journal_mode = WAL;
        CREATE TABLE IF NOT EXISTS RequestLog (
            Id                        TEXT PRIMARY KEY, -- Also sent to the client as X-Request-Id
            StartedAt                 TEXT NOT NULL,    -- UTC
            ClientIp                  TEXT NOT NULL,
            ClientPort                INTEGER NOT NULL,
            Model                     TEXT,             -- Name used by the client
            Upstream                  TEXT,             -- NULL when no upstream received the request
            IsStream                  INTEGER NOT NULL,
            Status                    INTEGER NOT NULL,
            Error                     TEXT,             -- NULL on success
            FinishReason              TEXT,
            PromptTokens              INTEGER,
            CompletionTokens          INTEGER,
            -- One duration for each timeout setting, NULL when the phase did not happen
            DownstreamRequestBodyMs   REAL,
            ProxyConnectMs            REAL,
            ProxyTunnelMs             REAL,
            UpstreamConnectMs         REAL,
            UpstreamTlsMs             REAL,
            UpstreamRequestMs         REAL,
            UpstreamResponseHeadersMs REAL,
            UpstreamFirstContentMs    REAL,
            UpstreamStreamIdleMs      REAL,             -- Longest wait
            DownstreamResponseMs      REAL,             -- Longest write
            FirstTokenMs              REAL,
            TotalMs                   REAL NOT NULL,
            FailedAttempts            TEXT,             -- One line for each upstream that could not be reached
            -- Large columns come last, so that listing requests does not have to read them
            Headers                   TEXT,
            Request                   TEXT,
            Response                  TEXT
        );
        CREATE INDEX IF NOT EXISTS RequestLog_StartedAt ON RequestLog (StartedAt);
        """;

    private static readonly string[] Columns = [.. typeof(RequestLog).GetProperties().Select(property => property.Name)];
    private static readonly string Insert = $"INSERT INTO RequestLog ({string.Join(", ", Columns)}) VALUES (@{string.Join(", @", Columns)})";

    private readonly Lock _writing = new();
    private readonly string _connectionString;
    private readonly Router _router;
    private readonly ILogger<RequestLogStore> _logger;

    public RequestLogStore(Router router, IHostEnvironment environment, ILogger<RequestLogStore> logger) {
        _router = router;
        _logger = logger;
        var path = Path.GetFullPath(router.Current.Options.RequestLog.DatabasePath, environment.ContentRootPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        using var db = Connect();
        db.Execute(Schema);
        logger.LogInformation("Request logs are stored in {Path}", path);
    }

    /// <summary>Writes one request and removes expired ones.</summary>
    public void Add(RequestLog log) {
        try {
            lock (_writing) {
                using var db = Connect();
                db.Execute(Insert, log);
                if (_router.Current.Options.RequestLog.RetentionSeconds is > 0 and var seconds) {
                    // A DateTime cannot go back further than year 1, so the retention ends at about 30 years
                    var oldest = DateTime.UtcNow.AddSeconds(-Math.Min(seconds, 1e9));
                    db.Execute("DELETE FROM RequestLog WHERE StartedAt < @oldest", new { oldest = RequestLog.FormatTime(oldest) });
                }
            }
        }
        catch (SqliteException ex) {
            _logger.LogError(ex, "Unable to store the log of request {Id}", log.Id);
        }
    }

    /// <summary>Returns one page without the large columns, plus one more row if there is another page.</summary>
    public List<RequestLog> Search(LogFilter filter) {
        using var db = Connect();
        return db.Query<RequestLog>("""
            SELECT Id, StartedAt, ClientIp, ClientPort, Model, Upstream, IsStream, Status, Error, PromptTokens, CompletionTokens, FirstTokenMs, TotalMs
            FROM RequestLog
            WHERE StartedAt BETWEEN @From AND @To
                AND (@Model IS NULL OR Model = @Model)
                AND (NOT @OnlyFailed OR Error IS NOT NULL)
                AND (@Keyword IS NULL OR instr(Id, @Keyword) OR instr(ClientIp, @Keyword) OR instr(Upstream, @Keyword) OR instr(Error, @Keyword)
                    OR instr(FailedAttempts, @Keyword) OR instr(Headers, @Keyword) OR instr(Request, @Keyword) OR instr(Response, @Keyword))
            ORDER BY StartedAt DESC
            LIMIT @Take OFFSET @Skip
            """, new {
            From = filter.From is { } from ? RequestLog.FormatTime(from) : "",
            To = filter.To is { } to ? RequestLog.FormatTime(to) : "9999",
            filter.Model,
            filter.OnlyFailed,
            filter.Keyword,
            Take = PageSize + 1,
            Skip = (Math.Max(1, filter.Page) - 1L) * PageSize
        }).AsList();
    }

    public RequestLog? Find(string id) {
        using var db = Connect();
        return db.QuerySingleOrDefault<RequestLog>("SELECT * FROM RequestLog WHERE Id = @id", new { id });
    }

    private SqliteConnection Connect() => new(_connectionString);
}

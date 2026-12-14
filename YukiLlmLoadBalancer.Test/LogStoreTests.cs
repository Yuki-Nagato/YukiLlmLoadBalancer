using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using YukiLlmLoadBalancer.Logging;

namespace YukiLlmLoadBalancer.Test;

public class LogStoreTests {
    [Test]
    public async Task DatabaseCreatedBeforeRequestHeadersWereRecordedIsUpgraded() {
        var root = Directory.CreateTempSubdirectory("yuki-store-");
        var options = new LogOptions { DatabasePath = Path.Combine(root.FullName, "requests.db") };
        try {
            var old = new RequestLog { Model = "old", Status = 200 };
            using (var first = new LogStore(options, NullLogger<LogStore>.Instance)) {
                await first.StartAsync(default);
                first.Enqueue(old);
                Assert.That(() => first.Get(old.Id), Is.Not.Null.After(5000, 10));
                await first.StopAsync(default);
            }
            SqliteConnection.ClearAllPools();
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = options.DatabasePath }.ToString())) {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "ALTER TABLE contents DROP COLUMN headers";
                command.ExecuteNonQuery();
            }

            var current = new RequestLog { Model = "new", Status = 200, RequestHeaders = "Authorization: Bearer abc" };
            using (var second = new LogStore(options, NullLogger<LogStore>.Instance)) {
                await second.StartAsync(default);
                second.Enqueue(current);
                Assert.That(() => second.Get(current.Id), Is.Not.Null.After(5000, 10));
                Assert.That(second.Get(current.Id)!.RequestHeaders, Is.EqualTo("Authorization: Bearer abc"));
                Assert.That(second.Get(old.Id)!.RequestHeaders, Is.Null);
                Assert.That(second.Search(new LogFilter { Keyword = "Bearer abc" }).Select(x => x.Id), Is.EqualTo(new[] { current.Id }));
                await second.StopAsync(default);
            }
        }
        finally {
            SqliteConnection.ClearAllPools();
            root.Delete(true);
        }
    }
}

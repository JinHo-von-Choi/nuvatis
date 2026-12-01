using System.Data.Common;
using Microsoft.Data.Sqlite;
using NuVatis.Configuration;
using NuVatis.Mapping;
using NuVatis.Session;
using NuVatis.Statement;
using Xunit;

namespace NuVatis.Tests;

/**
 * SqlSession 고급 기능 테스트:
 * SelectStream, SelectMultiple, ExecuteInTransaction, FlushStatements, GetMapper 에러 경로.
 *
 * @author 최진호
 * @date   2026-02-26
 */
// SQLite 인메모리 기반 — Docker/외부 DB 불필요. CI 유닛 잡에서 실행된다.
[Trait("Category", "SqliteE2E")]
public class SqlSessionAdvancedTests : IDisposable {

    private readonly SqliteConnection _keepAlive;
    private readonly SqlSessionFactory _factory;

    private sealed class TestProvider : Provider.IDbProvider {
        private readonly string _cs;
        public TestProvider(string cs, string parameterPrefix = "@") {
            _cs = cs;
            ParameterPrefix = parameterPrefix;
        }
        public string Name                              => "Sqlite";
        public DbConnection CreateConnection(string cs) => new SqliteConnection(_cs);
        public string ParameterPrefix                   { get; }
        public string GetParameterName(int index)       => $"{ParameterPrefix}p{index}";
        public string WrapIdentifier(string name)       => $"\"{name}\"";
    }

    private static readonly MappedStatement InsertStmt = new() {
        Id = "Insert", Namespace = "Adv", Type = StatementType.Insert,
        SqlSource = "INSERT INTO adv_test (name) VALUES (#{Name})"
    };

    private static readonly MappedStatement SelectStmt = new() {
        Id = "Select", Namespace = "Adv", Type = StatementType.Select,
        SqlSource = "SELECT name FROM adv_test ORDER BY name"
    };

    private static readonly MappedStatement CountStmt = new() {
        Id = "Count", Namespace = "Adv", Type = StatementType.Select,
        SqlSource = "SELECT COUNT(*) FROM adv_test"
    };

    private static readonly MappedStatement MultiStmt = new() {
        Id = "Multi", Namespace = "Adv", Type = StatementType.Select,
        SqlSource = "SELECT name FROM adv_test; SELECT COUNT(*) FROM adv_test"
    };

    [Theory]
    [InlineData(SelectKeyOrder.Before, false)]
    [InlineData(SelectKeyOrder.Before, true)]
    [InlineData(SelectKeyOrder.After, false)]
    [InlineData(SelectKeyOrder.After, true)]
    public async Task SelectKeyMatchesPersistedId(SelectKeyOrder order, bool asynchronous) {
        var statement = new MappedStatement {
            Id = "Keyed", Namespace = "Adv", Type = StatementType.Insert,
            SqlSource = order == SelectKeyOrder.Before
                ? "INSERT INTO adv_test (id, name) VALUES (#{Id}, #{Name})"
                : InsertStmt.SqlSource,
            SelectKey = new SelectKeyConfig {
                KeyProperty = nameof(KeyedEntry.Id), Order = order,
                Sql = order == SelectKeyOrder.Before ? "SELECT -123" : "SELECT last_insert_rowid()"
            }
        };
        _factory.Configuration.Statements.Add(statement.FullId, statement);
        var entry = new KeyedEntry { Name = Guid.NewGuid().ToString("N") };
        await using (var session = _factory.OpenSession()) {
            Assert.Equal(1, asynchronous
                ? await session.InsertAsync(statement.FullId, entry)
                : session.Insert(statement.FullId, entry));
            await session.CommitAsync();
        }

        using var command = _keepAlive.CreateCommand();
        command.CommandText = "SELECT id FROM adv_test WHERE name = @name";
        command.Parameters.AddWithValue("@name", entry.Name);
        Assert.NotNull(entry.Id);
        Assert.Equal(entry.Id.Value, Assert.IsType<long>(command.ExecuteScalar()));
    }

    [Fact]
    public async Task SelectKeyRejectsInvalidPropertyBeforeExecutingInsert() {
        using var session = _factory.OpenSession(autoCommit: true);
        var before = session.SelectOne<long>(CountStmt.FullId);
        var parameter = new { Id = 123, Name = "Invalid selectKey" };
        foreach (var order in new[] { SelectKeyOrder.Before, SelectKeyOrder.After }) {
            foreach (var property in new[] { "MissingId", "Id" }) {
                var statement = new MappedStatement {
                    Id = $"Invalid{order}{property}", Namespace = "Adv", Type = StatementType.Insert,
                    SqlSource = InsertStmt.SqlSource,
                    SelectKey = new SelectKeyConfig { KeyProperty = property, Order = order, Sql = "SELECT 99" }
                };
                _factory.Configuration.Statements.Add(statement.FullId, statement);
                Assert.Contains(property, Assert.Throws<InvalidOperationException>(() => session.Insert(statement.FullId, parameter)).Message);
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.InsertAsync(statement.FullId, parameter));
                Assert.Contains(property, error.Message);
            }
        }
        Assert.Equal(before, await session.SelectOneAsync<long>(CountStmt.FullId));
    }

    [Fact]
    public async Task ReadOnlySessionRejectsWritesAndRemainsUsable() {
        var counter = new CountingInterceptor();
        _factory.AddInterceptor(counter);
        using var read = _factory.OpenReadOnlySession();
        var parameter = new { Name = Guid.NewGuid().ToString("N") };
        var before = read.SelectOne<long>(CountStmt.FullId);
        var beforeCalls = counter.Count;

        Assert.Throws<InvalidOperationException>(() => read.Insert(InsertStmt.FullId, parameter));
        await Assert.ThrowsAsync<InvalidOperationException>(() => read.UpdateAsync(InsertStmt.FullId, parameter));
        Assert.Throws<InvalidOperationException>(() => read.Delete(InsertStmt.FullId, parameter));
        Assert.Throws<InvalidOperationException>(() => read.ExecuteSql("Adv.Raw", "UPDATE adv_test SET name = 'changed'", []));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            read.ExecuteSqlAsync("Adv.Raw", "DELETE FROM adv_test", []));
        Assert.Throws<InvalidOperationException>(() => read.SelectOne<long>(InsertStmt.FullId, parameter));
        Assert.Throws<InvalidOperationException>(() =>
            read.SelectOneSql(InsertStmt.FullId, "SELECT 1", [], r => r.GetInt64(0)));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => {
            await foreach (var _ in read.SelectStream<long>(InsertStmt.FullId, parameter)) { }
        });

        Assert.Equal(beforeCalls, counter.Count);
        Assert.Equal(before, await read.SelectOneAsync<long>(CountStmt.FullId));
        using var write = _factory.OpenSession(autoCommit: true);
        Assert.Equal(1, write.Insert(InsertStmt.FullId, parameter));
        Assert.Equal(before + 1, read.SelectOne<long>(CountStmt.FullId));
    }

    private sealed class KeyedEntry {
        public long? Id { get; set; }
        public string Name { get; init; } = "";
    }

    private sealed class CountingInterceptor : NuVatis.Interceptor.ISqlInterceptor {
        public int Count { get; private set; }
        public void BeforeExecute(NuVatis.Interceptor.InterceptorContext context) => Count++;
        public void AfterExecute(NuVatis.Interceptor.InterceptorContext context) { }
        public Task BeforeExecuteAsync(NuVatis.Interceptor.InterceptorContext context, CancellationToken ct) {
            BeforeExecute(context);
            return Task.CompletedTask;
        }
        public Task AfterExecuteAsync(NuVatis.Interceptor.InterceptorContext context, CancellationToken ct) =>
            Task.CompletedTask;
    }

    public SqlSessionAdvancedTests() {
        var connStr = "Data Source=AdvTests;Mode=Memory;Cache=Shared";
        _keepAlive  = new SqliteConnection(connStr);
        _keepAlive.Open();

        using var cmd    = _keepAlive.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS adv_test (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT)";
        cmd.ExecuteNonQuery();

        var provider = new TestProvider(connStr);
        var config   = new NuVatisConfiguration {
            DataSource = new DataSourceConfig {
                ProviderName     = "Sqlite",
                ConnectionString = connStr
            }
        };
        config.Statements["Adv.Insert"] = InsertStmt;
        config.Statements["Adv.Select"] = SelectStmt;
        config.Statements["Adv.Count"]  = CountStmt;
        config.Statements["Adv.Multi"]  = MultiStmt;

        _factory = new SqlSessionFactory(config, provider, null);
    }

    [Fact]
    public async Task RegisteredStatement_UsesProviderParameterPrefix() {
        var configuration = _factory.Configuration;
        var statement = new MappedStatement {
            Id = "Double", Namespace = "Adv", Type = StatementType.Select,
            SqlSource = "SELECT #{Value} + :p0"
        };
        configuration.Statements.Add(statement.FullId, statement);
        var factory = new SqlSessionFactory(configuration,
            new TestProvider(configuration.DataSource.ConnectionString, parameterPrefix: ":"));

        await using var session = factory.OpenReadOnlySession();
        Assert.Equal(42L, await session.SelectOneAsync<long>(statement.FullId, new { Value = 21 }));
    }

    [Fact]
    public async Task SelectStream_ReturnsItems() {
        using var session = _factory.OpenSession();
        session.Insert("Adv.Insert", new { Name = "stream1" });
        session.Insert("Adv.Insert", new { Name = "stream2" });
        session.Commit();

        using var session2 = _factory.OpenSession();
        var items          = new List<string>();
        await foreach (var item in session2.SelectStream<string>("Adv.Select")) {
            items.Add(item);
        }
        Assert.True(items.Count >= 2);
    }

    [Fact]
    public void SelectMultiple_ReturnsResultSets() {
        using var session = _factory.OpenSession();
        session.Insert("Adv.Insert", new { Name = "multi1" });
        session.Commit();

        using var session2 = _factory.OpenSession();
        using var group     = session2.SelectMultiple("Adv.Multi");
        Assert.NotNull(group);
    }

    [Fact]
    public async Task SelectMultipleAsync_ReturnsResultSets() {
        using var session = _factory.OpenSession();
        session.Insert("Adv.Insert", new { Name = "multi_async" });
        session.Commit();

        using var session2 = _factory.OpenSession();
        using var group     = await session2.SelectMultipleAsync("Adv.Multi");
        Assert.NotNull(group);
    }

    [Fact]
    public async Task ExecuteInTransactionAsync_Commits_OnSuccess() {
        using var session = _factory.OpenSession();
        await session.ExecuteInTransactionAsync(async () => {
            await session.InsertAsync("Adv.Insert", new { Name = "tx_success" });
        });
    }

    [Fact]
    public async Task ExecuteInTransactionAsync_Rolls_Back_OnFailure() {
        using var session = _factory.OpenSession();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => {
            await session.ExecuteInTransactionAsync(async () => {
                await session.InsertAsync("Adv.Insert", new { Name = "tx_fail" });
                throw new InvalidOperationException("test error");
            });
        });
    }

    [Fact]
    public void GetMapper_Without_Factory_Throws() {
        using var session = _factory.OpenSession();
        Assert.Throws<InvalidOperationException>(() => session.GetMapper<IDisposable>());
    }

    [Fact]
    public void FlushStatements_NonBatch_ReturnsZero() {
        using var session = _factory.OpenSession();
        var result        = session.FlushStatements();
        Assert.Equal(0, result);
    }

    [Fact]
    public async Task FlushStatementsAsync_NonBatch_ReturnsZero() {
        using var session = _factory.OpenSession();
        var result        = await session.FlushStatementsAsync();
        Assert.Equal(0, result);
    }

    [Fact]
    public void SelectOne_WithCustomMapper() {
        using var session = _factory.OpenSession();
        session.Insert("Adv.Insert", new { Name = "custom_map" });
        session.Commit();

        using var s2 = _factory.OpenSession();
        var name     = s2.SelectOne<string>("Adv.Count", null, reader => reader.GetInt32(0).ToString());
        Assert.NotNull(name);
    }

    [Fact]
    public void SelectList_WithCustomMapper() {
        using var session = _factory.OpenSession();
        session.Insert("Adv.Insert", new { Name = "list_map1" });
        session.Insert("Adv.Insert", new { Name = "list_map2" });
        session.Commit();

        using var s2  = _factory.OpenSession();
        var names     = s2.SelectList<string>("Adv.Select", null, reader => reader.GetString(0));
        Assert.True(names.Count >= 2);
    }

    [Fact]
    public async Task SelectOneAsync_WithCustomMapper() {
        using var session = _factory.OpenSession();
        session.Insert("Adv.Insert", new { Name = "async_custom" });
        session.Commit();

        using var s2 = _factory.OpenSession();
        var name     = await s2.SelectOneAsync<string>("Adv.Count", null, reader => reader.GetInt32(0).ToString());
        Assert.NotNull(name);
    }

    [Fact]
    public async Task SelectListAsync_WithCustomMapper() {
        using var session = _factory.OpenSession();
        session.Insert("Adv.Insert", new { Name = "async_list" });
        session.Commit();

        using var s2  = _factory.OpenSession();
        var names     = await s2.SelectListAsync<string>("Adv.Select", null, reader => reader.GetString(0));
        Assert.True(names.Count >= 1);
    }

    public void Dispose() {
        using var cmd    = _keepAlive.CreateCommand();
        cmd.CommandText = "DELETE FROM adv_test";
        cmd.ExecuteNonQuery();
        _keepAlive.Dispose();
    }
}

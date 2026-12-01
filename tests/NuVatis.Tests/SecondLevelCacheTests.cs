using System.Data.Common;
using System.Reflection;
using Microsoft.Data.Sqlite;
using NuVatis.Cache;
using NuVatis.Configuration;
using NuVatis.Interceptor;
using NuVatis.Executor;
using NuVatis.Provider;
using NuVatis.Session;
using NuVatis.Statement;
using NuVatis.Transaction;
using StatementType = NuVatis.Statement.StatementType;

namespace NuVatis.Tests;

/**
 * Second-Level Cache (Phase 6.4 A-4) 테스트.
 * MemoryCacheProvider, 캐시 히트/미스, Write 후 무효화, Thread Safety, LRU Eviction을 검증한다.
 *
 * @author 최진호
 * @date   2026-02-25
 */
public class SecondLevelCacheTests : IDisposable {

    private readonly SqliteConnection   _keepAlive;
    private readonly SqliteProvider     _provider;
    private readonly MemoryCacheProvider _cache;

    private const string CachedNs = "Stats";

    private static readonly MappedStatement SelectCached = new() {
        Id        = "GetCount",
        Namespace = CachedNs,
        Type      = StatementType.Select,
        SqlSource = "SELECT COUNT(*) FROM items",
        UseCache  = true
    };

    private static readonly MappedStatement SelectNonCached = new() {
        Id        = "GetCountNoCache",
        Namespace = CachedNs,
        Type      = StatementType.Select,
        SqlSource = "SELECT COUNT(*) FROM items",
        UseCache  = false
    };

    private static readonly MappedStatement InsertItem = new() {
        Id        = "Add",
        Namespace = CachedNs,
        Type      = StatementType.Insert,
        SqlSource = "INSERT INTO items (name) VALUES ('new')"
    };

    private static readonly MappedStatement SelectWithParam = new() {
        Id        = "GetByName",
        Namespace = CachedNs,
        Type      = StatementType.Select,
        SqlSource = "SELECT COUNT(*) FROM items WHERE name = #{Name}",
        UseCache  = true
    };

    private sealed class SqliteProvider : IDbProvider {
        private readonly string _connStr;
        public SqliteProvider(string connStr) { _connStr = connStr; }
        public string Name => "Sqlite";
        public DbConnection CreateConnection(string connectionString) => new SqliteConnection(_connStr);
        public string ParameterPrefix => "@";
        public string GetParameterName(int index) => $"@p{index}";
        public string WrapIdentifier(string name) => $"\"{name}\"";
    }

    public SecondLevelCacheTests() {
        _keepAlive = new SqliteConnection("Data Source=CacheTests;Mode=Memory;Cache=Shared");
        _keepAlive.Open();

        using var cmd = _keepAlive.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS items (
                id   INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL
            );
            DELETE FROM items;
            INSERT INTO items (name) VALUES ('a');
            INSERT INTO items (name) VALUES ('b');
            INSERT INTO items (name) VALUES ('c');
        """;
        cmd.ExecuteNonQuery();

        _provider = new SqliteProvider("Data Source=CacheTests;Mode=Memory;Cache=Shared");
        _cache    = new MemoryCacheProvider();
        _cache.RegisterNamespace(CachedNs, new CacheConfig { Size = 100 });
    }

    private NuVatisConfiguration CreateConfig(ICacheProvider? cache = null) {
        return new NuVatisConfiguration {
            DataSource = new DataSourceConfig {
                ProviderName     = "Sqlite",
                ConnectionString = "Data Source=CacheTests;Mode=Memory;Cache=Shared"
            },
            Statements = new Dictionary<string, MappedStatement> {
                [SelectCached.FullId]    = SelectCached,
                [SelectNonCached.FullId] = SelectNonCached,
                [InsertItem.FullId]      = InsertItem,
                [SelectWithParam.FullId] = SelectWithParam
            },
            CacheProvider = cache ?? _cache
        };
    }

    /** --- 캐시 히트/미스 --- */

    [Fact]
    public void SelectOne_CacheHit_SkipsExecutor() {
        var config  = CreateConfig();
        var factory = new SqlSessionFactory(config, _provider);

        long firstResult;
        using (var session = factory.OpenReadOnlySession()) {
            firstResult = session.SelectOne<long>(SelectCached.FullId);
            Assert.Equal(3L, firstResult);
        }

        using var cmd = _keepAlive.CreateCommand();
        cmd.CommandText = "INSERT INTO items (name) VALUES ('d')";
        cmd.ExecuteNonQuery();

        using (var session = factory.OpenReadOnlySession()) {
            var secondResult = session.SelectOne<long>(SelectCached.FullId);
            Assert.Equal(3L, secondResult);
        }
    }

    [Fact]
    public void SelectList_CacheHit_ReturnsCachedList() {
        var config  = CreateConfig();
        var factory = new SqlSessionFactory(config, _provider);

        IList<long> firstResult;
        using (var session = factory.OpenReadOnlySession()) {
            firstResult = session.SelectList<long>(SelectCached.FullId);
            Assert.Single(firstResult);
            Assert.Equal(3L, firstResult[0]);
        }

        using (var session = factory.OpenReadOnlySession()) {
            var secondResult = session.SelectList<long>(SelectCached.FullId);
            Assert.Equal(firstResult, secondResult);
        }
    }

    [Fact]
    public void BoundValuesWithDifferentFieldBoundariesDoNotShareCache() {
        var config = CreateConfig();
        var statement = new MappedStatement {
            Id = "Boundary", Namespace = CachedNs, Type = StatementType.Select, UseCache = true,
            SqlSource = "SELECT CASE WHEN #{A} = 'start' THEN #{B} ELSE #{B} END"
        };
        config.Statements.Add(statement.FullId, statement);
        var factory = new SqlSessionFactory(config, _provider);
        using var session = factory.OpenReadOnlySession();
        Assert.Equal("end", session.SelectOne<string>(statement.FullId, new { A = "start;B=mid", B = "end" }));
        Assert.Equal("mid;B=end", session.SelectOne<string>(statement.FullId, new { A = "start", B = "mid;B=end" }));
    }

    [Fact]
    public async Task CallersCannotMutateTheCachedList() {
        var factory = new SqlSessionFactory(CreateConfig(), _provider);
        await using var first = factory.OpenReadOnlySession();
        (await first.SelectListAsync<long>(SelectCached.FullId)).Clear();
        using var second = factory.OpenReadOnlySession();
        var copy = second.SelectList<long>(SelectCached.FullId);
        Assert.Equal(3L, Assert.Single(copy));
        copy[0] = -1;
        Assert.Equal(3L, Assert.Single(await first.SelectListAsync<long>(SelectCached.FullId)));
    }

    [Fact]
    public async Task RegisteredInterceptorRunsEvenWhenThereIsACachedResult() {
        var factory = new SqlSessionFactory(CreateConfig(), _provider);
        using var session = factory.OpenReadOnlySession();
        Assert.Equal(3L, session.SelectOne<long>(SelectCached.FullId));
        var interceptor = new OverrideQueryInterceptor();
        factory.AddInterceptor(interceptor);

        Assert.Equal(10L, session.SelectOne<long>(SelectCached.FullId));
        Assert.Equal(10L, await session.SelectOneAsync<long>(SelectCached.FullId));
        Assert.Equal(2, interceptor.BeforeCount);
        Assert.Equal(2, interceptor.AfterCount);
    }

    [Fact]
    public async Task CachedQueryHonorsPreCanceledToken() {
        var factory = new SqlSessionFactory(CreateConfig(), _provider);
        await using var session = factory.OpenReadOnlySession();
        Assert.Equal(3L, await session.SelectOneAsync<long>(SelectCached.FullId));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.SelectOneAsync<long>(SelectCached.FullId, ct: new CancellationToken(true)));
    }

    private sealed class OverrideQueryInterceptor : ISqlInterceptor {
        public int BeforeCount { get; private set; }
        public int AfterCount { get; private set; }
        public void BeforeExecute(InterceptorContext context) {
            BeforeCount++;
            context.Sql = "SELECT 10";
        }
        public void AfterExecute(InterceptorContext context) => AfterCount++;
        public Task BeforeExecuteAsync(InterceptorContext context, CancellationToken ct) {
            BeforeExecute(context);
            return Task.CompletedTask;
        }
        public Task AfterExecuteAsync(InterceptorContext context, CancellationToken ct) {
            AfterExecute(context);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void SelectOne_NonCached_AlwaysHitsDb() {
        var config  = CreateConfig();
        var factory = new SqlSessionFactory(config, _provider);

        using (var session = factory.OpenReadOnlySession()) {
            session.SelectOne<long>(SelectNonCached.FullId);
        }

        using var cmd = _keepAlive.CreateCommand();
        cmd.CommandText = "INSERT INTO items (name) VALUES ('e')";
        cmd.ExecuteNonQuery();

        using (var session = factory.OpenReadOnlySession()) {
            var count = session.SelectOne<long>(SelectNonCached.FullId);
            Assert.True(count > 3L);
        }
    }

    [Fact]
    public async Task SelectOneAsync_CacheHit_SkipsExecutor() {
        var config  = CreateConfig();
        var factory = new SqlSessionFactory(config, _provider);

        using (var session = factory.OpenReadOnlySession()) {
            var first = await session.SelectOneAsync<long>(SelectCached.FullId);
            Assert.Equal(3L, first);
        }

        using var cmd = _keepAlive.CreateCommand();
        cmd.CommandText = "INSERT INTO items (name) VALUES ('f')";
        cmd.ExecuteNonQuery();

        using (var session = factory.OpenReadOnlySession()) {
            var second = await session.SelectOneAsync<long>(SelectCached.FullId);
            Assert.Equal(3L, second);
        }
    }

    /** --- Write 후 캐시 무효화 --- */

    [Fact]
    public void Insert_FlushesNamespaceCache() {
        var config  = CreateConfig();
        var factory = new SqlSessionFactory(config, _provider);

        using (var session = factory.OpenReadOnlySession()) {
            var first = session.SelectOne<long>(SelectCached.FullId);
            Assert.Equal(3L, first);
        }

        using (var session = factory.OpenSession()) {
            session.Insert(InsertItem.FullId);
            session.Commit();
        }

        using (var session = factory.OpenReadOnlySession()) {
            var afterInsert = session.SelectOne<long>(SelectCached.FullId);
            Assert.Equal(4L, afterInsert);
        }
    }

    [Fact]
    public async Task InsertAsync_FlushesNamespaceCache() {
        var config  = CreateConfig();
        var factory = new SqlSessionFactory(config, _provider);

        using (var session = factory.OpenReadOnlySession()) {
            await session.SelectOneAsync<long>(SelectCached.FullId);
        }

        await using (var session = factory.OpenSession()) {
            await session.InsertAsync(InsertItem.FullId);
            await session.CommitAsync();
        }

        using (var session = factory.OpenReadOnlySession()) {
            var afterInsert = await session.SelectOneAsync<long>(SelectCached.FullId);
            Assert.True(afterInsert > 3L);
        }
    }

    /** --- 파라미터별 캐시 키 분리 --- */

    [Fact]
    public async Task TransactionRead_BypassesSharedCacheBeforeAndAfterRollback() {
        var factory = new SqlSessionFactory(CreateConfig(), _provider);
        await using var read = factory.OpenReadOnlySession();
        Assert.Equal(3L, await read.SelectOneAsync<long>(SelectCached.FullId));

        await using var transaction = factory.OpenSession();
        await transaction.InsertAsync(InsertItem.FullId);
        Assert.Equal(4L, await transaction.SelectOneAsync<long>(SelectCached.FullId));
        await transaction.RollbackAsync();

        Assert.Equal(3L, await read.SelectOneAsync<long>(SelectCached.FullId));
        Assert.Equal(3L, await read.SelectOneAsync<long>(SelectNonCached.FullId));
    }

    [Fact]
    public void CallerMapper_DoesNotReplaceRegisteredResultInSharedCache() {
        var factory = new SqlSessionFactory(CreateConfig(), _provider);
        using var session = factory.OpenReadOnlySession();

        Assert.Equal(6L, session.SelectOne(SelectCached.FullId, null, reader => reader.GetInt64(0) * 2));
        Assert.Equal(3L, session.SelectOne<long>(SelectCached.FullId));
    }

    [Fact]
    public async Task CacheSeparatesSingleAndListResultsAndTheirTypes() {
        var factory = new SqlSessionFactory(CreateConfig(), _provider);
        await using var session = factory.OpenReadOnlySession();

        Assert.Equal(3L, session.SelectOne<long>(SelectCached.FullId));
        Assert.Equal(3L, Assert.Single(await session.SelectListAsync<long>(SelectCached.FullId)));
        Assert.Equal(3, await session.SelectOneAsync<int>(SelectCached.FullId));
    }

    [Fact]
    public void DirectWrite_ForRegisteredIdInvalidatesOnCommit() {
        var factory = new SqlSessionFactory(CreateConfig(), _provider);
        using var read = factory.OpenReadOnlySession();
        Assert.Equal(3L, read.SelectOne<long>(SelectCached.FullId));

        using var write = factory.OpenSession();
        Assert.Equal(1, write.ExecuteSql(InsertItem.FullId, InsertItem.SqlSource, []));
        Assert.Equal(3L, read.SelectOne<long>(SelectCached.FullId));
        write.Commit();

        Assert.Equal(4L, read.SelectOne<long>(SelectCached.FullId));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReadThatStartedBeforeCommit_DoesNotRepopulateInvalidatedCache(bool separateProviders, bool rejectPut) {
        var factory = new SqlSessionFactory(CreateConfig(), _provider);
        var writerFactory = separateProviders
            ? new SqlSessionFactory(CreateConfig(new CacheView(_cache, rejectPut: rejectPut)), _provider)
            : factory;
        await using var reader = factory.OpenReadOnlySession();
        var pendingRead = HoldFirstReadAfterExecution.Attach(reader);
        await using var writer = writerFactory.OpenSession();
        await using var observer = factory.OpenReadOnlySession();

        var oldRead = reader.SelectOneAsync<long>(SelectCached.FullId);
        try {
            await pendingRead.ReadCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await writer.InsertAsync(InsertItem.FullId);
            await writer.CommitAsync();
        } finally {
            pendingRead.Resume.TrySetResult();
        }

        Assert.Equal(3L, await oldRead);
        Assert.Equal(4L, await observer.SelectOneAsync<long>(SelectCached.FullId));
    }

    [Fact]
    public void SharedGenerationsLeaveRoomForOneCachedResult() {
        using var smallCache = new MemoryCacheProvider();
        smallCache.RegisterNamespace(CachedNs, new CacheConfig { Size = 1 });
        var factory = new SqlSessionFactory(CreateConfig(new CacheView(smallCache)), _provider);
        using var reader = factory.OpenReadOnlySession();
        Assert.Equal(3L, reader.SelectOne<long>(SelectCached.FullId));

        using var command = _keepAlive.CreateCommand();
        command.CommandText = InsertItem.SqlSource;
        Assert.Equal(1, command.ExecuteNonQuery());

        Assert.Equal(4L, reader.SelectOne<long>(SelectNonCached.FullId));
        Assert.Equal(3L, reader.SelectOne<long>(SelectCached.FullId));
    }

    [Fact]
    public void SharedCacheGenerationAdvancesWhenDeletingOldResultsFails() {
        var readerFactory = new SqlSessionFactory(CreateConfig(new CacheView(_cache)), _provider);
        var writerFactory = new SqlSessionFactory(CreateConfig(new CacheView(_cache, rejectFlush: true)), _provider);
        using var reader = readerFactory.OpenReadOnlySession();
        Assert.Equal(3L, reader.SelectOne<long>(SelectCached.FullId));

        using var writer = writerFactory.OpenSession();
        Assert.Equal(1, writer.Insert(InsertItem.FullId));
        writer.Commit();

        Assert.Equal(4L, reader.SelectOne<long>(SelectCached.FullId));
    }

    [Fact]
    public void SharedCacheDeletesOldResultsWhenGenerationWriteFails() {
        var readerFactory = new SqlSessionFactory(CreateConfig(new CacheView(_cache)), _provider);
        var writerCache = new CacheView(_cache, rejectPut: true);
        var writerFactory = new SqlSessionFactory(CreateConfig(writerCache), _provider);
        using var reader = readerFactory.OpenReadOnlySession();
        Assert.Equal(3L, reader.SelectOne<long>(SelectCached.FullId));

        using var writer = writerFactory.OpenSession();
        Assert.Equal(1, writer.Insert(InsertItem.FullId));
        writer.Commit();

        Assert.Contains(CachedNs, writerCache.FlushedNamespaces);
        using var fallbackReader = writerFactory.OpenReadOnlySession();
        Assert.Equal(4L, fallbackReader.SelectOne<long>(SelectCached.FullId));
        Assert.Equal(4L, reader.SelectOne<long>(SelectCached.FullId));
    }

    [Fact]
    public void CacheResultWriteFailureDoesNotDiscardDatabaseResult() {
        using (var reader = new SqlSessionFactory(CreateConfig(), _provider).OpenReadOnlySession()) {
            Assert.Equal(3L, reader.SelectOne<long>(SelectCached.FullId));
        }
        _cache.Flush(CachedNs);

        var config = CreateConfig(new CacheView(_cache, rejectPut: true));
        using var fallbackReader = new SqlSessionFactory(config, _provider).OpenReadOnlySession();
        Assert.Equal(3L, fallbackReader.SelectOne<long>(SelectCached.FullId));
    }

    [Fact]
    public void ReservedMapperNamespaceDoesNotChangeOtherMappersCacheGeneration() {
        var config = CreateConfig();
        var reservedStatement = new MappedStatement {
            Id = "Count",
            Namespace = ".nuvatis.cache.generations." + CachedNs,
            Type = StatementType.Select,
            SqlSource = SelectCached.SqlSource,
            UseCache = true
        };
        config.Statements.Add(reservedStatement.FullId, reservedStatement);
        using var reader = new SqlSessionFactory(config, _provider).OpenReadOnlySession();
        Assert.Equal(3L, reader.SelectOne<long>(SelectCached.FullId));
        Assert.Equal(3L, reader.SelectOne<long>(reservedStatement.FullId));

        using var command = _keepAlive.CreateCommand();
        command.CommandText = InsertItem.SqlSource;
        Assert.Equal(1, command.ExecuteNonQuery());
        config.InvalidateCache(reservedStatement.Namespace);

        Assert.Equal(3L, reader.SelectOne<long>(SelectCached.FullId));
        Assert.Equal(4L, reader.SelectOne<long>(reservedStatement.FullId));
    }

    [Fact]
    public void CachedResultSurvivesQueriesAcrossManyOtherNamespaces() {
        var config = CreateConfig();
        using var reader = new SqlSessionFactory(config, _provider).OpenReadOnlySession();
        Assert.Equal(3L, reader.SelectOne<long>(SelectCached.FullId));

        for (var index = 0; index < 1024; index++) {
            var statement = new MappedStatement {
                Id = "Count",
                Namespace = $"Group{index}",
                Type = StatementType.Select,
                SqlSource = SelectCached.SqlSource,
                UseCache = true
            };
            _cache.RegisterNamespace(statement.Namespace, new CacheConfig { Size = 1 });
            config.Statements.Add(statement.FullId, statement);
            Assert.Equal(3L, reader.SelectOne<long>(statement.FullId));
        }

        using var command = _keepAlive.CreateCommand();
        command.CommandText = InsertItem.SqlSource;
        Assert.Equal(1, command.ExecuteNonQuery());

        Assert.Equal(3L, reader.SelectOne<long>(SelectCached.FullId));
        Assert.Equal(4L, reader.SelectOne<long>(SelectNonCached.FullId));
    }

    private sealed class CacheView(ICacheProvider cache, bool rejectFlush = false, bool rejectPut = false) : ICacheProvider {
        public List<string> FlushedNamespaces { get; } = [];

        public object? Get(string namespace_, string cacheKey) => cache.Get(namespace_, cacheKey);

        public void Put(string namespace_, string cacheKey, object value) {
            if (rejectPut) throw new InvalidOperationException("Cache value could not be written.");
            cache.Put(namespace_, cacheKey, value);
        }

        public void Flush(string namespace_) {
            if (rejectFlush) throw new InvalidOperationException("Cached results could not be deleted.");
            FlushedNamespaces.Add(namespace_);
            cache.Flush(namespace_);
        }
        public void RegisterNamespace(string namespace_, CacheConfig config) => cache.RegisterNamespace(namespace_, config);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessfulCommitInvalidatesCacheWhenTransactionDisposalFails(bool asynchronous) {
        var factory = new SqlSessionFactory(CreateConfig(), _provider);
        await using var reader = factory.OpenReadOnlySession();
        await using var writer = factory.OpenSession();
        Assert.Equal(3L, reader.SelectOne<long>(SelectCached.FullId));
        Assert.Equal(1, writer.Insert(InsertItem.FullId));

        ReplaceTransactionWithDisposalFailure(writer);
        if (asynchronous) {
            await Assert.ThrowsAsync<InvalidOperationException>(() => writer.CommitAsync());
        } else {
            Assert.Throws<InvalidOperationException>(() => writer.Commit());
        }

        Assert.Equal(4L, reader.SelectOne<long>(SelectNonCached.FullId));
        Assert.Equal(4L, reader.SelectOne<long>(SelectCached.FullId));
    }

    private static void ReplaceTransactionWithDisposalFailure(ISqlSession session) {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var executor = typeof(SqlSession).GetField("_executor", fields)!.GetValue(session);
        var transaction = typeof(SimpleExecutor).GetField("_transaction", fields)!.GetValue(executor);
        var innerField = typeof(AdoTransaction).GetField("_transaction", fields)!;
        var inner = (DbTransaction)innerField.GetValue(transaction)!;
        innerField.SetValue(transaction, new FailingDisposeTransaction(inner));
    }

    private sealed class FailingDisposeTransaction(DbTransaction inner) : DbTransaction {
        protected override DbConnection? DbConnection => inner.Connection;
        public override System.Data.IsolationLevel IsolationLevel => inner.IsolationLevel;
        public override void Commit() => inner.Commit();
        public override void Rollback() => inner.Rollback();

        protected override void Dispose(bool disposing) {
            if (!disposing) return;
            inner.Dispose();
            throw new InvalidOperationException("Transaction disposal failed.");
        }
    }

    [Fact]
    public async Task ExternalCommitInvalidation_RejectsResultFromAnEarlierRead() {
        var configuration = CreateConfig();
        var factory = new SqlSessionFactory(configuration, _provider);
        await using var reader = factory.OpenReadOnlySession();
        var pendingRead = HoldFirstReadAfterExecution.Attach(reader);
        await using var observer = factory.OpenReadOnlySession();

        var oldRead = reader.SelectOneAsync<long>(SelectCached.FullId);
        try {
            await pendingRead.ReadCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using var transaction = await _keepAlive.BeginTransactionAsync();
            await using var writer = factory.FromExistingConnection(_keepAlive, transaction);
            await writer.InsertAsync(InsertItem.FullId);
            await transaction.CommitAsync();
            configuration.InvalidateCache(CachedNs);
        } finally {
            pendingRead.Resume.TrySetResult();
        }

        Assert.Equal(3L, await oldRead);
        Assert.Equal(4L, await observer.SelectOneAsync<long>(SelectCached.FullId));
    }

    public class HoldFirstReadAfterExecution : DispatchProxy {
        private IExecutor _executor = null!;
        public TaskCompletionSource ReadCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static HoldFirstReadAfterExecution Attach(ISqlSession reader) {
            var field = typeof(SqlSession).GetField("_executor", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var proxy = Create<IExecutor, HoldFirstReadAfterExecution>();
            var gate = (HoldFirstReadAfterExecution)proxy;
            gate._executor = (IExecutor)field.GetValue(reader)!;
            field.SetValue(reader, proxy);
            return gate;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) {
            var result = method!.Invoke(_executor, args);
            return method.Name == nameof(IExecutor.SelectOneAsync) && result is Task<long> count
                ? HoldAsync(count)
                : result;
        }

        private async Task<long> HoldAsync(Task<long> task) {
            var count = await task;
            if (ReadCompleted.TrySetResult()) {
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            return count;
        }
    }

    [Fact]
    public void DifferentParameters_DifferentCacheKeys() {
        var config  = CreateConfig();
        var factory = new SqlSessionFactory(config, _provider);

        using (var session = factory.OpenReadOnlySession()) {
            var countA = session.SelectOne<long>(SelectWithParam.FullId, new { Name = "a" });
            Assert.Equal(1L, countA);

            var countB = session.SelectOne<long>(SelectWithParam.FullId, new { Name = "b" });
            Assert.Equal(1L, countB);

            var countZ = session.SelectOne<long>(SelectWithParam.FullId, new { Name = "z" });
            Assert.Equal(0L, countZ);
        }
    }

    /** --- MemoryCacheProvider LRU Eviction --- */

    [Fact]
    public void MemoryCacheProvider_LruEviction_RemovesOldestEntry() {
        var smallCache = new MemoryCacheProvider();
        smallCache.RegisterNamespace("test", new CacheConfig { Size = 2 });

        smallCache.Put("test", "key1", "value1");
        smallCache.Put("test", "key2", "value2");

        Assert.Equal("value1", smallCache.Get("test", "key1"));
        Assert.Equal("value2", smallCache.Get("test", "key2"));

        smallCache.Put("test", "key3", "value3");

        Assert.Null(smallCache.Get("test", "key1"));
        Assert.Equal("value2", smallCache.Get("test", "key2"));
        Assert.Equal("value3", smallCache.Get("test", "key3"));

        smallCache.Dispose();
    }

    [Fact]
    public void MemoryCacheProvider_LruEviction_AccessRefreshesEntry() {
        var smallCache = new MemoryCacheProvider();
        smallCache.RegisterNamespace("test", new CacheConfig { Size = 2 });

        smallCache.Put("test", "key1", "value1");
        smallCache.Put("test", "key2", "value2");

        smallCache.Get("test", "key1");

        smallCache.Put("test", "key3", "value3");

        Assert.Equal("value1", smallCache.Get("test", "key1"));
        Assert.Null(smallCache.Get("test", "key2"));
        Assert.Equal("value3", smallCache.Get("test", "key3"));

        smallCache.Dispose();
    }

    /** --- Flush --- */

    [Fact]
    public void MemoryCacheProvider_Flush_ClearsNamespace() {
        _cache.Put(CachedNs, "k1", "v1");
        _cache.Put(CachedNs, "k2", "v2");

        Assert.Equal("v1", _cache.Get(CachedNs, "k1"));

        _cache.Flush(CachedNs);

        Assert.Null(_cache.Get(CachedNs, "k1"));
        Assert.Null(_cache.Get(CachedNs, "k2"));
    }

    /** --- Thread Safety --- */

    [Fact]
    public async Task MemoryCacheProvider_ConcurrentAccess_ThreadSafe() {
        var threadSafeCache = new MemoryCacheProvider();
        threadSafeCache.RegisterNamespace("concurrent", new CacheConfig { Size = 1000 });

        var tasks = Enumerable.Range(0, 100).Select(i => Task.Run(() => {
            for (int j = 0; j < 100; j++) {
                var key = $"key_{i}_{j}";
                threadSafeCache.Put("concurrent", key, $"value_{i}_{j}");
                threadSafeCache.Get("concurrent", key);
            }
        }));

        await Task.WhenAll(tasks);

        threadSafeCache.Dispose();
    }

    /** --- CacheKey 유틸리티 --- */

    [Fact]
    public void CacheKey_NullParameter_UsesStatementId() {
        var key = CacheKey.Generate("Stats.GetCount", null);
        Assert.Equal("Stats.GetCount", key);
    }

    [Fact]
    public void CacheKey_SameParameters_SameKey() {
        var key1 = CacheKey.Generate("Stats.Get", new { Name = "test" });
        var key2 = CacheKey.Generate("Stats.Get", new { Name = "test" });
        Assert.Equal(key1, key2);
    }

    [Fact]
    public void CacheKey_DifferentParameters_DifferentKey() {
        var key1 = CacheKey.Generate("Stats.Get", new { Name = "a" });
        var key2 = CacheKey.Generate("Stats.Get", new { Name = "b" });
        Assert.NotEqual(key1, key2);
    }

    public void Dispose() {
        _cache.Dispose();
        _keepAlive.Dispose();
    }
}

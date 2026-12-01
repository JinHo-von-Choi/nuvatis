using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using NuVatis.Binding;
using NuVatis.Cache;
using NuVatis.Configuration;
using NuVatis.Executor;
using NuVatis.Interceptor;
using NuVatis.Internal;
using NuVatis.Mapping;
using NuVatis.Statement;

namespace NuVatis.Session;

/**
 * ISqlSession의 기본 구현.
 * Lazy Connection, Thread Safety 보호, autoCommit, 배치 모드 지원.
 *
 * @author   최진호
 * @date     2026-02-24
 * @modified 2026-02-26 배치 모드 지원 (FlushStatements, OpenBatchSession)
 */
public sealed class SqlSession : ISqlSession {
    private readonly NuVatisConfiguration _configuration;
    private readonly IExecutor _executor;
    private readonly BatchExecutor? _batchExecutor;
    private readonly Func<Type, ISqlSession, object>? _mapperFactory;
    private readonly InterceptorPipeline? _interceptorPipeline;
    private readonly ILogger? _logger;
    private readonly string _parameterPrefix;
    private readonly bool _autoCommit;
    private readonly bool _ownsTransaction;
    private HashSet<string>? _dirtyCacheNamespaces;

    private int  _isBusy;
    private bool _disposed;

    /// <inheritdoc />
    public bool IsBatchMode => _batchExecutor is not null;

    /// <inheritdoc />
    public string ParameterPrefix => _parameterPrefix;

    internal SqlSession(
        NuVatisConfiguration configuration,
        IExecutor executor,
        bool autoCommit = false,
        Func<Type, ISqlSession, object>? mapperFactory = null,
        ILogger? logger = null,
        InterceptorPipeline? interceptorPipeline = null,
        BatchExecutor? batchExecutor = null,
        bool ownsTransaction = true,
        string parameterPrefix = "@") {
        _configuration       = configuration;
        _executor            = executor;
        _parameterPrefix     = parameterPrefix;
        _autoCommit          = autoCommit;
        _ownsTransaction     = ownsTransaction;
        _mapperFactory       = mapperFactory;
        _logger              = logger;
        _interceptorPipeline = interceptorPipeline;
        _batchExecutor       = batchExecutor;
    }

    /// <inheritdoc />
    public T? SelectOne<T>(string statementId, object? parameter = null) {
        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var statement = ResolveStatement(statementId);
            if (TryGetCached<T?>(statement, parameter, list: false, out var cached, out var cacheRead)) return cached;

            var (sql, parameters) = BuildSql(statement, parameter);
            var ctx               = CreateInterceptorContext(statement, sql, parameters, parameter);
            var rowMapper         = statement.RowMapper is { } rm
                ? (Func<DbDataReader, T>)(reader => (T)rm(reader)!)
                : ColumnMapper.MapRow<T>;

            var result = ExecuteTimed(ctx,
                () => _executor.SelectOne(statement, ctx.Sql, ctx.Parameters, rowMapper));
            PutCache(cacheRead, result);
            return result;
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public async Task<T?> SelectOneAsync<T>(string statementId, object? parameter = null, CancellationToken ct = default) {
        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var statement = ResolveStatement(statementId);
            if (TryGetCached<T?>(statement, parameter, list: false, out var cached, out var cacheRead)) return cached;

            var (sql, parameters) = BuildSql(statement, parameter);
            var ctx               = CreateInterceptorContext(statement, sql, parameters, parameter);
            var rowMapper         = statement.RowMapper is { } rm
                ? (Func<DbDataReader, T>)(reader => (T)rm(reader)!)
                : ColumnMapper.MapRow<T>;

            var result = await ExecuteTimedAsync(ctx,
                () => _executor.SelectOneAsync(statement, ctx.Sql, ctx.Parameters, rowMapper, ct), ct)
                .ConfigureAwait(false);
            PutCache(cacheRead, result);
            return result;
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public IList<T> SelectList<T>(string statementId, object? parameter = null) {
        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var statement = ResolveStatement(statementId);
            if (TryGetCached<IList<T>>(statement, parameter, list: true, out var cached, out var cacheRead)) return cached!;

            var (sql, parameters) = BuildSql(statement, parameter);
            var ctx               = CreateInterceptorContext(statement, sql, parameters, parameter);
            var rowMapper         = statement.RowMapper is { } rm
                ? (Func<DbDataReader, T>)(reader => (T)rm(reader)!)
                : ColumnMapper.MapRow<T>;

            var result = ExecuteTimed(ctx,
                () => _executor.SelectList(statement, ctx.Sql, ctx.Parameters, rowMapper));
            PutCache(cacheRead, result);
            return result;
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public async Task<IList<T>> SelectListAsync<T>(string statementId, object? parameter = null, CancellationToken ct = default) {
        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var statement = ResolveStatement(statementId);
            if (TryGetCached<IList<T>>(statement, parameter, list: true, out var cached, out var cacheRead)) return cached!;

            var (sql, parameters) = BuildSql(statement, parameter);
            var ctx               = CreateInterceptorContext(statement, sql, parameters, parameter);
            var rowMapper         = statement.RowMapper is { } rm
                ? (Func<DbDataReader, T>)(reader => (T)rm(reader)!)
                : ColumnMapper.MapRow<T>;

            var result = await ExecuteTimedAsync(ctx,
                () => _executor.SelectListAsync(statement, ctx.Sql, ctx.Parameters, rowMapper, ct), ct)
                .ConfigureAwait(false);
            PutCache(cacheRead, result);
            return result;
        } finally {
            ReleaseBusy();
        }
    }

    /**
     * 대용량 결과를 IAsyncEnumerable로 스트리밍한다.
     * async iterator를 사용하므로 EnsureNotBusy/ReleaseBusy는
     * 열거 시작부터 완료(또는 취소)까지 유지된다.
     * Interceptor Before는 열거 시작 시, After는 열거 종료 시 호출된다.
     */
    public async IAsyncEnumerable<T> SelectStream<T>(
        string statementId,
        object? parameter = null,
        [EnumeratorCancellation] CancellationToken ct = default) {

        EnsureNotDisposed();
        EnsureNotBusy();

        var statement         = ResolveStatement(statementId);
        var (sql, parameters) = BuildSql(statement, parameter);
        var ctx               = CreateInterceptorContext(statement, sql, parameters, parameter);
        var rowMapper         = statement.RowMapper is { } rm
            ? (Func<DbDataReader, T>)(reader => (T)rm(reader)!)
            : ColumnMapper.MapRow<T>;

        await RunBeforeAsync(ctx, ct).ConfigureAwait(false);
        var sw = Stopwatch.StartNew();

        try {
            await foreach (var item in _executor.SelectStream(
                statement, ctx.Sql, ctx.Parameters, rowMapper, ct).ConfigureAwait(false)) {
                yield return item;
            }
        } finally {
            sw.Stop();
            ctx.ElapsedMilliseconds = sw.ElapsedMilliseconds;
            await RunAfterAsync(ctx, ct).ConfigureAwait(false);
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public ResultSetGroup SelectMultiple(string statementId, object? parameter = null) {
        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var statement         = ResolveStatement(statementId);
            var (sql, parameters) = BuildSql(statement, parameter);
            var ctx               = CreateInterceptorContext(statement, sql, parameters, parameter);

            return ExecuteTimed(ctx,
                () => _executor.SelectMultiple(statement, ctx.Sql, ctx.Parameters));
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public async Task<ResultSetGroup> SelectMultipleAsync(
        string statementId, object? parameter = null, CancellationToken ct = default) {
        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var statement         = ResolveStatement(statementId);
            var (sql, parameters) = BuildSql(statement, parameter);
            var ctx               = CreateInterceptorContext(statement, sql, parameters, parameter);

            return await ExecuteTimedAsync(ctx,
                () => _executor.SelectMultipleAsync(statement, ctx.Sql, ctx.Parameters, ct), ct)
                .ConfigureAwait(false);
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public T? SelectOne<T>(string statementId, object? parameter, Func<DbDataReader, T> mapper) {
        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var statement         = ResolveStatement(statementId);
            var (sql, parameters) = BuildSql(statement, parameter);
            var ctx               = CreateInterceptorContext(statement, sql, parameters, parameter);

            var result = ExecuteTimed(ctx,
                () => _executor.SelectOne(statement, ctx.Sql, ctx.Parameters, mapper));
            return result;
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public async Task<T?> SelectOneAsync<T>(
        string statementId, object? parameter, Func<DbDataReader, T> mapper, CancellationToken ct = default) {
        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var statement         = ResolveStatement(statementId);
            var (sql, parameters) = BuildSql(statement, parameter);
            var ctx               = CreateInterceptorContext(statement, sql, parameters, parameter);

            var result = await ExecuteTimedAsync(ctx,
                () => _executor.SelectOneAsync(statement, ctx.Sql, ctx.Parameters, mapper, ct), ct)
                .ConfigureAwait(false);
            return result;
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public IList<T> SelectList<T>(string statementId, object? parameter, Func<DbDataReader, T> mapper) {
        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var statement         = ResolveStatement(statementId);
            var (sql, parameters) = BuildSql(statement, parameter);
            var ctx               = CreateInterceptorContext(statement, sql, parameters, parameter);

            var result = ExecuteTimed(ctx,
                () => _executor.SelectList(statement, ctx.Sql, ctx.Parameters, mapper));
            return result;
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public async Task<IList<T>> SelectListAsync<T>(
        string statementId, object? parameter, Func<DbDataReader, T> mapper, CancellationToken ct = default) {
        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var statement         = ResolveStatement(statementId);
            var (sql, parameters) = BuildSql(statement, parameter);
            var ctx               = CreateInterceptorContext(statement, sql, parameters, parameter);

            var result = await ExecuteTimedAsync(ctx,
                () => _executor.SelectListAsync(statement, ctx.Sql, ctx.Parameters, mapper, ct), ct)
                .ConfigureAwait(false);
            return result;
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public int Insert(string statementId, object? parameter = null) => ExecuteWrite(statementId, parameter);
    /// <inheritdoc />
    public Task<int> InsertAsync(string statementId, object? parameter = null, CancellationToken ct = default) => ExecuteWriteAsync(statementId, parameter, ct);
    /// <inheritdoc />
    public int Update(string statementId, object? parameter = null) => ExecuteWrite(statementId, parameter);
    /// <inheritdoc />
    public Task<int> UpdateAsync(string statementId, object? parameter = null, CancellationToken ct = default) => ExecuteWriteAsync(statementId, parameter, ct);
    /// <inheritdoc />
    public int Delete(string statementId, object? parameter = null) => ExecuteWrite(statementId, parameter);
    /// <inheritdoc />
    public Task<int> DeleteAsync(string statementId, object? parameter = null, CancellationToken ct = default) => ExecuteWriteAsync(statementId, parameter, ct);

    /// <inheritdoc />
    public void Commit() {
        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            if (_batchExecutor is { Count: > 0 }) _batchExecutor.Flush();
            if (_executor is SimpleExecutor executor) executor.Commit(InvalidatePendingCache);
            else {
                _executor.Commit();
                InvalidatePendingCache();
            }
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public async Task CommitAsync(CancellationToken ct = default) {
        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            if (_batchExecutor is { Count: > 0 }) {
                await _batchExecutor.FlushAsync(ct).ConfigureAwait(false);
            }
            if (_executor is SimpleExecutor executor) {
                await executor.CommitAsync(InvalidatePendingCache, ct).ConfigureAwait(false);
            } else {
                await _executor.CommitAsync(ct).ConfigureAwait(false);
                InvalidatePendingCache();
            }
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public void Rollback() {
        EnsureNotDisposed();
        EnsureNotBusy(allowFailedBatch: true);
        try {
            if (_batchExecutor is not null) _batchExecutor.Rollback();
            else _executor.Rollback();
            _dirtyCacheNamespaces?.Clear();
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public async Task RollbackAsync(CancellationToken ct = default) {
        EnsureNotDisposed();
        EnsureNotBusy(allowFailedBatch: true);
        try {
            if (_batchExecutor is not null) await _batchExecutor.RollbackAsync(ct).ConfigureAwait(false);
            else await _executor.RollbackAsync(ct).ConfigureAwait(false);
            _dirtyCacheNamespaces?.Clear();
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public T GetMapper<T>() where T : class {
        EnsureNotDisposed();

        if (_mapperFactory is null) {
            throw new InvalidOperationException(
                "Mapper 팩토리가 등록되지 않았습니다. " +
                "Source Generator가 생성한 코드를 통해 세션을 구성하세요.");
        }

        return (T)_mapperFactory(typeof(T), this);
    }

    /// <inheritdoc />
    public async Task ExecuteInTransactionAsync(Func<Task> action, CancellationToken ct = default) {
        EnsureNotDisposed();
        try {
            await action().ConfigureAwait(false);
            await CommitAsync(ct).ConfigureAwait(false);
        } catch {
            try { await RollbackAsync().ConfigureAwait(false); }
            catch (Exception rollbackError) { _logger?.LogWarning(rollbackError, "SqlSession rollback failed."); }
            throw;
        }
    }

    /// <inheritdoc />
    public void Dispose() {
        if (_disposed) return;
        _disposed = true;

        if (HasPendingWork) {
            _logger?.LogWarning(
                "SqlSession이 Commit() 없이 Dispose되었습니다. 변경 사항이 Rollback됩니다.");
            try { _executor.Rollback(); } catch { /* Dispose 중 예외 무시 */ }
        }

        _batchExecutor?.DiscardPending();
        _executor.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() {
        if (_disposed) return;
        _disposed = true;

        if (HasPendingWork) {
            _logger?.LogWarning(
                "SqlSession이 Commit() 없이 Dispose되었습니다. 변경 사항이 Rollback됩니다.");
            try { await _executor.RollbackAsync().ConfigureAwait(false); } catch { /* Dispose 중 예외 무시 */ }
        }

        _batchExecutor?.DiscardPending();
        await _executor.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public int FlushStatements() {
        EnsureNotDisposed();
        if (_batchExecutor is null) return 0;

        EnsureNotBusy();
        try {
            return _batchExecutor.Flush();
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public async Task<int> FlushStatementsAsync(CancellationToken ct = default) {
        EnsureNotDisposed();
        if (_batchExecutor is null) return 0;

        EnsureNotBusy();
        try {
            return await _batchExecutor.FlushAsync(ct).ConfigureAwait(false);
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public T? SelectOneSql<T>(
        string statementId, string sql,
        IReadOnlyList<DbParameter> parameters,
        Func<DbDataReader, T> mapper) {

        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var ctx = CreateInterceptorContextRaw(statementId, sql, parameters, StatementType.Select);
            return ExecuteTimed(ctx,
                () => _executor.SelectOne(MakeSqlStmt(statementId), ctx.Sql, ctx.Parameters, mapper));
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public async Task<T?> SelectOneSqlAsync<T>(
        string statementId, string sql,
        IReadOnlyList<DbParameter> parameters,
        Func<DbDataReader, T> mapper,
        CancellationToken ct = default) {

        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var ctx = CreateInterceptorContextRaw(statementId, sql, parameters, StatementType.Select);
            return await ExecuteTimedAsync(ctx,
                () => _executor.SelectOneAsync(MakeSqlStmt(statementId), ctx.Sql, ctx.Parameters, mapper, ct), ct)
                .ConfigureAwait(false);
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public IList<T> SelectListSql<T>(
        string statementId, string sql,
        IReadOnlyList<DbParameter> parameters,
        Func<DbDataReader, T> mapper) {

        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var ctx = CreateInterceptorContextRaw(statementId, sql, parameters, StatementType.Select);
            return ExecuteTimed(ctx,
                () => _executor.SelectList(MakeSqlStmt(statementId), ctx.Sql, ctx.Parameters, mapper));
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public async Task<IList<T>> SelectListSqlAsync<T>(
        string statementId, string sql,
        IReadOnlyList<DbParameter> parameters,
        Func<DbDataReader, T> mapper,
        CancellationToken ct = default) {

        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var ctx = CreateInterceptorContextRaw(statementId, sql, parameters, StatementType.Select);
            return await ExecuteTimedAsync(ctx,
                () => _executor.SelectListAsync(MakeSqlStmt(statementId), ctx.Sql, ctx.Parameters, mapper, ct), ct)
                .ConfigureAwait(false);
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public int ExecuteSql(
        string statementId, string sql,
        IReadOnlyList<DbParameter> parameters) {

        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var ctx = CreateInterceptorContextRaw(statementId, sql, parameters, StatementType.Insert);
            return ExecuteTimed(ctx,
                () => ExecuteAndTrackCache(MakeSqlStmt(statementId), ctx, GetRegisteredNamespace(statementId)),
                (c, r) => c.AffectedRows = r);
        } finally {
            ReleaseBusy();
        }
    }

    /// <inheritdoc />
    public async Task<int> ExecuteSqlAsync(
        string statementId, string sql,
        IReadOnlyList<DbParameter> parameters,
        CancellationToken ct = default) {

        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var ctx = CreateInterceptorContextRaw(statementId, sql, parameters, StatementType.Insert);
            return await ExecuteTimedAsync(ctx,
                () => ExecuteAndTrackCacheAsync(MakeSqlStmt(statementId), ctx, GetRegisteredNamespace(statementId), ct), ct,
                (c, r) => c.AffectedRows = r)
                .ConfigureAwait(false);
        } finally {
            ReleaseBusy();
        }
    }

    /**
     * SQL-direct 오버로드용 InterceptorContext를 생성한다.
     * 직접 SQL의 식별자와 파라미터를 인터셉터에 전달한다.
     */
    private InterceptorContext CreateInterceptorContextRaw(
        string statementId,
        string sql,
        IReadOnlyList<DbParameter> parameters,
        StatementType statementType) {

        var ctx               = InterceptorContextPool.Rent();
        ctx.StatementId       = statementId;
        ctx.Sql               = sql;
        ctx.Parameters        = parameters;
        ctx.Parameter         = null;
        ctx.StatementType     = statementType;
        ctx.ElapsedMilliseconds = 0;
        ctx.AffectedRows      = null;
        ctx.Exception         = null;
        return ctx;
    }

    /**
     * SQL-direct 경로에서 IExecutor가 요구하는 MappedStatement를 최소 정보로 생성한다.
     * CommandTimeout은 configuration 기본값을 사용한다. SelectKey, 캐시, 동적 SQL 빌더는 불필요.
     */
    private MappedStatement MakeSqlStmt(string statementId) {
        return new MappedStatement {
            Id        = statementId,
            Namespace = string.Empty,
            Type      = StatementType.Select,
            SqlSource = string.Empty,
            CommandTimeout = _configuration.DefaultCommandTimeout
        };
    }

    private int ExecuteWrite(string statementId, object? parameter) {
        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var statement         = ResolveStatement(statementId);
            var selectKey         = statement.SelectKey;
            var (sql, parameters) = BuildSql(statement, parameter);
            var ctx               = CreateInterceptorContext(statement, sql, parameters, parameter);

            if (_batchExecutor is not null) {
                RunBefore(ctx);
                _batchExecutor.Add(statement, ctx.Sql, ctx.Parameters);
                TrackCacheWrite(statement.Namespace);
                RunAfter(ctx);
                return 0;
            }

            if (selectKey?.Order == SelectKeyOrder.Before) {
                ApplySelectKey(selectKey, parameter);
            }

            var affected = ExecuteTimed(ctx,
                () => ExecuteAndTrackCache(statement, ctx, statement.Namespace),
                (c, r) => c.AffectedRows = r);

            if (selectKey?.Order == SelectKeyOrder.After) {
                ApplySelectKey(selectKey, parameter);
            }

            return affected;
        } finally {
            ReleaseBusy();
        }
    }

    private async Task<int> ExecuteWriteAsync(string statementId, object? parameter, CancellationToken ct) {
        EnsureNotDisposed();
        EnsureNotBusy();
        try {
            var statement         = ResolveStatement(statementId);
            var selectKey         = statement.SelectKey;
            var (sql, parameters) = BuildSql(statement, parameter);
            var ctx               = CreateInterceptorContext(statement, sql, parameters, parameter);

            if (_batchExecutor is not null) {
                await RunBeforeAsync(ctx, ct).ConfigureAwait(false);
                _batchExecutor.Add(statement, ctx.Sql, ctx.Parameters);
                TrackCacheWrite(statement.Namespace);
                await RunAfterAsync(ctx, ct).ConfigureAwait(false);
                return 0;
            }

            if (selectKey?.Order == SelectKeyOrder.Before) {
                await ApplySelectKeyAsync(selectKey, parameter, ct).ConfigureAwait(false);
            }

            var affected = await ExecuteTimedAsync(ctx,
                () => ExecuteAndTrackCacheAsync(statement, ctx, statement.Namespace, ct), ct,
                (c, r) => c.AffectedRows = r)
                .ConfigureAwait(false);

            if (selectKey?.Order == SelectKeyOrder.After) {
                await ApplySelectKeyAsync(selectKey, parameter, ct).ConfigureAwait(false);
            }

            return affected;
        } finally {
            ReleaseBusy();
        }
    }

    /**
     * selectKey 보조 SELECT를 동기 실행하여 결과를 파라미터 객체의 키 프로퍼티에 주입한다.
     */
#pragma warning disable IL2026 // PropertyReflectionCache.GetProperty 런타임 폴백 — 런타임 전용 경로
    private void ApplySelectKey(SelectKeyConfig selectKey, object? parameter) {
        if (parameter is null) return;

        var keyStmt = new MappedStatement {
            Id        = "__selectKey__",
            Namespace = "",
            Type      = StatementType.Select,
            SqlSource = selectKey.Sql,
        };
        var (keySql, keyParams) = ParameterBinder.Bind(keyStmt.SqlSource, null);
        var value               = _executor.SelectOne(keyStmt, keySql, keyParams, reader => reader.GetValue(0));
        if (value is null or DBNull) return;

        var prop = Internal.PropertyReflectionCache.GetProperty(
            parameter.GetType(), selectKey.KeyProperty);
        prop?.SetValue(parameter, Convert.ChangeType(value, prop.PropertyType));
    }
#pragma warning restore IL2026

    /**
     * selectKey 보조 SELECT를 비동기 실행하여 결과를 파라미터 객체의 키 프로퍼티에 주입한다.
     */
#pragma warning disable IL2026 // PropertyReflectionCache.GetProperty 런타임 폴백 — 런타임 전용 경로
    private async Task ApplySelectKeyAsync(
        SelectKeyConfig selectKey, object? parameter, CancellationToken ct) {
        if (parameter is null) return;

        var keyStmt = new MappedStatement {
            Id        = "__selectKey__",
            Namespace = "",
            Type      = StatementType.Select,
            SqlSource = selectKey.Sql,
        };
        var (keySql, keyParams) = ParameterBinder.Bind(keyStmt.SqlSource, null);
        var value               = await _executor.SelectOneAsync(
            keyStmt, keySql, keyParams, reader => reader.GetValue(0), ct).ConfigureAwait(false);
        if (value is null or DBNull) return;

        var prop = Internal.PropertyReflectionCache.GetProperty(
            parameter.GetType(), selectKey.KeyProperty);
        prop?.SetValue(parameter, Convert.ChangeType(value, prop.PropertyType));
    }
#pragma warning restore IL2026

    private bool TryGetCached<T>(MappedStatement statement, object? parameter, bool list, out T? result,
        out SessionCache.Read? read) {
        result = default;
        read = null;
        if (!_autoCommit || !statement.UseCache || _configuration.CacheProvider is not { } cache) return false;

        var key = $"{(list ? "list" : "one")}:{typeof(T).AssemblyQualifiedName}:{CacheKey.Generate(statement.FullId, parameter)}";
        read = SessionCache.For(cache).Get(cache, statement.Namespace, key, out var cached);
        if (cached is null) return false;

        result = (T?)cached;
        return true;
    }

    private static void PutCache(SessionCache.Read? read, object? value) {
        if (value is not null) read?.Put(value);
    }

    private string? GetRegisteredNamespace(string statementId) =>
        _configuration.CacheProvider is not null && _configuration.Statements.TryGetValue(statementId, out var statement)
            ? statement.Namespace : null;

    private int ExecuteAndTrackCache(MappedStatement statement, InterceptorContext context, string? namespaceName) {
        var affected = _executor.Execute(statement, context.Sql, context.Parameters);
        TrackCacheWrite(namespaceName);
        return affected;
    }

    private async Task<int> ExecuteAndTrackCacheAsync(MappedStatement statement, InterceptorContext context,
        string? namespaceName, CancellationToken ct) {
        var affected = await _executor.ExecuteAsync(statement, context.Sql, context.Parameters, ct).ConfigureAwait(false);
        TrackCacheWrite(namespaceName);
        return affected;
    }

    private void TrackCacheWrite(string? namespaceName) {
        if (namespaceName is null || _configuration.CacheProvider is null) return;
        if (_autoCommit) InvalidateCache(namespaceName);
        else if (_ownsTransaction) (_dirtyCacheNamespaces ??= new(StringComparer.Ordinal)).Add(namespaceName);
    }

    private void InvalidatePendingCache() {
        if (_dirtyCacheNamespaces is not { Count: > 0 } namespaces) return;
        foreach (var namespaceName in namespaces) InvalidateCache(namespaceName);
        namespaces.Clear();
    }

    private void InvalidateCache(string namespaceName) {
        try { _configuration.InvalidateCache(namespaceName); }
        catch (Exception error) {
            _logger?.LogWarning(error, "Second-level cache invalidation failed for {Namespace}.", namespaceName);
        }
    }

    private MappedStatement ResolveStatement(string statementId) {
        if (_configuration.Statements.TryGetValue(statementId, out var statement)) {
            return statement;
        }

        throw new InvalidOperationException(
            $"Statement '{statementId}'를 찾을 수 없습니다.");
    }

    /**
     * SQL 내의 #{paramName} 바인딩을 처리하여 실행 가능한 SQL과 파라미터를 반환한다.
     * DynamicSqlBuilder가 설정된 경우 해당 람다를 사용한다 (foreach 등 동적 SQL).
     * 그렇지 않으면 SqlSource + ParameterBinder 경로를 사용한다.
     * 반환된 List는 풀에서 대여된 것이므로 사용 후 ReturnParameters로 반납한다.
     */
    private (string Sql, List<DbParameter> Parameters) BuildSql(
        MappedStatement statement, object? parameter) {
        if (statement.ProviderDynamicSqlBuilder is { } builder) {
            return builder(parameter, _parameterPrefix);
        }
        if (statement.DynamicSqlBuilder is not null) {
            return statement.DynamicSqlBuilder(parameter);
        }
        return ParameterBinder.Bind(statement.SqlSource, parameter, _parameterPrefix);
    }

    private static void ReturnParameters(List<DbParameter> parameters) {
        DbParameterListPool.Return(parameters);
    }

    private void EnsureNotDisposed() {
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
#endif
    }

    private bool HasPendingWork =>
        _batchExecutor is { Count: > 0 } || _executor is SimpleExecutor { HasOwnedTransaction: true };

    private void EnsureNotBusy(bool allowFailedBatch = false) {
        if (Interlocked.CompareExchange(ref _isBusy, 1, 0) != 0) {
            throw new InvalidOperationException(
                "ISqlSession은 동시 접근을 지원하지 않습니다. " +
                "병렬 처리가 필요한 경우 ISqlSessionFactory.OpenSession()으로 별도 세션을 생성하세요.");
        }
        if (!allowFailedBatch) {
            try { _batchExecutor?.EnsureUsable(); }
            catch {
                ReleaseBusy();
                throw;
            }
        }
    }

    private void ReleaseBusy() {
        Interlocked.Exchange(ref _isBusy, 0);
    }

    private InterceptorContext CreateInterceptorContext(
        MappedStatement statement,
        string sql,
        IReadOnlyList<DbParameter> parameters,
        object? parameter) {

        var ctx               = InterceptorContextPool.Rent();
        ctx.StatementId       = statement.FullId;
        ctx.Sql               = sql;
        ctx.Parameters        = parameters;
        ctx.Parameter         = parameter;
        ctx.StatementType     = statement.Type;
        ctx.ElapsedMilliseconds = 0;
        ctx.AffectedRows      = null;
        ctx.Exception         = null;
        return ctx;
    }

    private static void ReturnContext(InterceptorContext ctx) {
        InterceptorContextPool.Return(ctx);
    }

    /**
     * 동기 실행의 Stopwatch 측정 + Interceptor Before/After 호출을 통합한다.
     * enrichContext는 RunAfter 직전에 ctx를 보강할 때 사용한다 (예: AffectedRows 설정).
     */
    private TResult ExecuteTimed<TResult>(
        InterceptorContext ctx,
        Func<TResult> execute,
        Action<InterceptorContext, TResult>? enrichContext = null) {

        RunBefore(ctx);
        var sw = Stopwatch.StartNew();
        try {
            var result             = execute();
            sw.Stop();
            ctx.ElapsedMilliseconds = sw.ElapsedMilliseconds;
            enrichContext?.Invoke(ctx, result);
            RunAfter(ctx);
            return result;
        } catch (Exception ex) {
            sw.Stop();
            ctx.ElapsedMilliseconds = sw.ElapsedMilliseconds;
            ctx.Exception           = ex;
            RunAfter(ctx);
            throw;
        } finally {
            ReturnContext(ctx);
        }
    }

    /**
     * 비동기 실행의 Stopwatch 측정 + Interceptor Before/After 호출을 통합한다.
     */
    private async Task<TResult> ExecuteTimedAsync<TResult>(
        InterceptorContext ctx,
        Func<Task<TResult>> execute,
        CancellationToken ct,
        Action<InterceptorContext, TResult>? enrichContext = null) {

        await RunBeforeAsync(ctx, ct).ConfigureAwait(false);
        var sw = Stopwatch.StartNew();
        try {
            var result             = await execute().ConfigureAwait(false);
            sw.Stop();
            ctx.ElapsedMilliseconds = sw.ElapsedMilliseconds;
            enrichContext?.Invoke(ctx, result);
            await RunAfterAsync(ctx, ct).ConfigureAwait(false);
            return result;
        } catch (Exception ex) {
            sw.Stop();
            ctx.ElapsedMilliseconds = sw.ElapsedMilliseconds;
            ctx.Exception           = ex;
            await RunAfterAsync(ctx, ct).ConfigureAwait(false);
            throw;
        } finally {
            ReturnContext(ctx);
        }
    }

    private void RunBefore(InterceptorContext ctx) {
        if (_interceptorPipeline is { HasInterceptors: true }) {
            _interceptorPipeline.ExecuteBefore(ctx);
        }
    }

    private void RunAfter(InterceptorContext ctx) {
        if (_interceptorPipeline is { HasInterceptors: true }) {
            _interceptorPipeline.ExecuteAfter(ctx);
        }
    }

    private async Task RunBeforeAsync(InterceptorContext ctx, CancellationToken ct) {
        if (_interceptorPipeline is { HasInterceptors: true }) {
            await _interceptorPipeline.ExecuteBeforeAsync(ctx, ct).ConfigureAwait(false);
        }
    }

    private async Task RunAfterAsync(InterceptorContext ctx, CancellationToken ct) {
        if (_interceptorPipeline is { HasInterceptors: true }) {
            await _interceptorPipeline.ExecuteAfterAsync(ctx, ct).ConfigureAwait(false);
        }
    }
}

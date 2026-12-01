using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using NuVatis.Attributes;
using NuVatis.Cache;
using NuVatis.Configuration;
using NuVatis.Session;
using NuVatis.Statement;

namespace NuVatis.Sample;

[NuVatisMapper]
public interface IRevenueMapper {
    IList<RevenueRow> FindTopCustomers(RevenueFilter filter);
}

public sealed record RevenueFilter(int MinimumDay);

public sealed record RevenueRow {
    public string RegionName { get; set; } = "";
    public long CustomerId { get; set; }
    public long OrderCount { get; set; }
    public long RevenueCents { get; set; }
    public long RankNo { get; set; }
}

internal static class ComplexQuerySample {
    private const int Iterations = 31;
    private const int CustomerCount = 1_200;
    private const int OrderCount = 30_000;

    internal static void Run(string? reportPath = null) {
        const string connectionString = "Data Source=RevenueSample;Mode=Memory;Cache=Shared";
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        Seed(connection);

        using var cache = new MemoryCacheProvider();
        cache.RegisterNamespace("ReportBenchmark", new CacheConfig());
        var observedCache = new BenchmarkCache(cache);
        var config = new NuVatisConfiguration {
            DataSource = new DataSourceConfig { ProviderName = "Sqlite", ConnectionString = connectionString },
            CacheProvider = observedCache
        };
        NuVatisMapperRegistry.RegisterXmlStatements(config.Statements);
        var factory = new SqlSessionFactory(config, new global::SqliteProvider());
        var mappers = new Dictionary<Type, Func<ISqlSession, object>>();
        NuVatisMapperRegistry.RegisterAll(factory, (type, create) => mappers.Add(type, create));
        factory.SetMapperFactory((type, session) => mappers[type](session));
        using var session = factory.OpenReadOnlySession();
        var mapper = session.GetMapper<IRevenueMapper>();
        var filter = new RevenueFilter(180);

        var statementId = $"{typeof(IRevenueMapper).FullName}.FindTopCustomers";
        var sql = config.Statements[statementId].SqlSource.Replace("#{MinimumDay}", "@minimumDay", StringComparison.Ordinal);
        DefaultTypeMap.MatchNamesWithUnderscores = true;
        var complex = new QueryPath<IList<RevenueRow>>[] {
            new("ADO.NET", () => ReadWithAdo(connection, sql, filter.MinimumDay)),
            new("Dapper", () => connection.Query<RevenueRow>(sql, new { minimumDay = filter.MinimumDay }).AsList()),
            new("NuVatis XML", () => mapper.FindTopCustomers(filter)),
            new("NuVatis registered", () => session.SelectList<RevenueRow>(statementId, filter))
        };
        var expected = complex[0].Query();
        if (expected.Count != 60 || complex.Any(path => !expected.SequenceEqual(path.Query()))) {
            throw new InvalidOperationException("The complex report rows differ across query paths.");
        }

        const long customerId = 301;
        const string lookupSql = "SELECT id FROM customer WHERE id = @id";
        foreach (var (id, cached) in new[] { ("Lookup", false), ("CachedLookup", true) }) {
            var statement = new MappedStatement {
                Id = id, Namespace = "ReportBenchmark", Type = StatementType.Select,
                SqlSource = "SELECT id FROM customer WHERE id = #{id}", UseCache = cached
            };
            config.Statements.Add(statement.FullId, statement);
        }
        var lookup = new QueryPath<long>[] {
            new("ADO.NET", () => ReadIdWithAdo(connection, lookupSql, customerId)),
            new("Dapper", () => connection.QuerySingle<long>(lookupSql, new { id = customerId })),
            new("NuVatis registered", () => session.SelectOne<long>("ReportBenchmark.Lookup", new { id = customerId })),
            new("NuVatis cached", () => session.SelectOne<long>("ReportBenchmark.CachedLookup", new { id = customerId }),
                () => observedCache.LookupHits)
        };
        if (lookup.Any(path => path.Query() != customerId)) {
            throw new InvalidOperationException("The customer lookup differs across query paths.");
        }

        var results = RunMeasurements("complex-report", complex)
            .Concat(RunMeasurements("customer-lookup", lookup)).ToArray();
        Console.WriteLine(FormattableString.Invariant(
            $"os={RuntimeInformation.OSDescription}, runtime={RuntimeInformation.FrameworkDescription}, sqlite={connection.ServerVersion}"));
        Console.WriteLine(FormattableString.Invariant(
            $"customers={CustomerCount}, orders={OrderCount}, lines={OrderCount * 4}, returned={expected.Count}, iterations={Iterations}"));
        Console.WriteLine("workload,path,p50_ms,p95_ms,median_managed_bytes,cache_hits");
        foreach (var result in results) {
            Console.WriteLine(FormattableString.Invariant(
                $"{result.Workload},{result.Path},{result.P50Milliseconds:F3},{result.P95Milliseconds:F3},{result.MedianBytes},{result.CacheHits}"));
        }

        if (reportPath is not null) {
            var assembly = typeof(ComplexQuerySample).Assembly;
            var report = new {
                Schema = 2,
                Revision = Environment.GetEnvironmentVariable("NUVATIS_BENCHMARK_REVISION")
                    ?? assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                Environment = new {
                    OS = RuntimeInformation.OSDescription,
                    Runtime = RuntimeInformation.FrameworkDescription,
                    Sdk = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                        .FirstOrDefault(attribute => attribute.Key == "DotNetSdkVersion")?.Value,
                    Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                    LogicalProcessors = Environment.ProcessorCount,
                    Sqlite = connection.ServerVersion,
                    Dapper = typeof(SqlMapper).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                },
                Dataset = new { Customers = CustomerCount, Orders = OrderCount, Lines = OrderCount * 4, ReturnedRows = expected.Count },
                Iterations,
                ResultsEqual = true,
                Measurements = results
            };
            File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private static long ReadIdWithAdo(SqliteConnection connection, string sql, long id) {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@id", id);
        return (long)command.ExecuteScalar()!;
    }

    private static List<RevenueRow> ReadWithAdo(SqliteConnection connection, string sql, int minimumDay) {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@minimumDay", minimumDay);
        using var reader = command.ExecuteReader();
        var result = new List<RevenueRow>();
        while (reader.Read()) {
            result.Add(new RevenueRow {
                RegionName = reader.GetString(0),
                CustomerId = reader.GetInt64(1),
                OrderCount = reader.GetInt64(2),
                RevenueCents = reader.GetInt64(3),
                RankNo = reader.GetInt64(4)
            });
        }
        return result;
    }

    private static Measurement Measure<T>(Func<T> query) {
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        query();
        return new Measurement(Stopwatch.GetElapsedTime(start).TotalMilliseconds,
            GC.GetAllocatedBytesForCurrentThread() - allocated);
    }

    private static IEnumerable<PathSummary> RunMeasurements<T>(string workload, QueryPath<T>[] paths) {
        var samples = paths.Select(_ => new Measurement[Iterations]).ToArray();
        for (var warmup = 0; warmup < 4; warmup++) {
            foreach (var path in paths) path.Query();
        }
        var cacheHits = new int[paths.Length];
        for (var iteration = 0; iteration < Iterations; iteration++) {
            for (var offset = 0; offset < paths.Length; offset++) {
                var index = (iteration + offset) % paths.Length;
                var path = paths[index];
                var hitsBefore = path.ReadCacheHits?.Invoke();
                samples[index][iteration] = Measure(path.Query);
                if (hitsBefore is int before) {
                    var hits = path.ReadCacheHits!() - before;
                    if (hits != 1) throw new InvalidOperationException($"The measured cache lookup for {path.Name} did not produce one hit.");
                    cacheHits[index] += hits;
                }
            }
        }
        for (var index = 0; index < paths.Length; index++) {
            var durations = samples[index].Select(sample => sample.Milliseconds).Order().ToArray();
            var allocated = samples[index].Select(sample => sample.Bytes).Order().ToArray();
            yield return new PathSummary(workload, paths[index].Name, paths[index].ReadCacheHits is not null,
                durations[Iterations / 2], durations[(int)Math.Ceiling(Iterations * 0.95) - 1], allocated[Iterations / 2], cacheHits[index]);
        }
    }

    private static void Seed(SqliteConnection connection) {
        using var command = connection.CreateCommand();
        using var transaction = connection.BeginTransaction();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("@customers", CustomerCount);
        command.Parameters.AddWithValue("@orders", OrderCount);
        command.CommandText = """
            CREATE TABLE customer (id INTEGER PRIMARY KEY, region_name TEXT NOT NULL);
            CREATE TABLE product (id INTEGER PRIMARY KEY, price_cents INTEGER NOT NULL);
            CREATE TABLE sales_order (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL,
                                      order_day INTEGER NOT NULL, status TEXT NOT NULL);
            CREATE TABLE order_line (order_id INTEGER NOT NULL, product_id INTEGER NOT NULL, quantity INTEGER NOT NULL);

            WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM numbers WHERE n < @customers)
            INSERT INTO customer SELECT n, 'Region ' || (n % 6 + 1) FROM numbers;
            WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM numbers WHERE n < 200)
            INSERT INTO product SELECT n, 200 + (n * 43) % 8000 FROM numbers;
            WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM numbers WHERE n < @orders)
            INSERT INTO sales_order
            SELECT n, (n * 37) % @customers + 1, n % 365,
                   CASE WHEN n % 11 = 0 THEN 'canceled' ELSE 'completed' END
            FROM numbers;
            INSERT INTO order_line
            SELECT id, (id + line.n * 53) % 200 + 1, (id + line.n) % 5 + 1
            FROM sales_order CROSS JOIN (SELECT 1 AS n UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4) line;
            CREATE INDEX ix_order_day ON sales_order(status, order_day);
            CREATE INDEX ix_order_line ON order_line(order_id);
            ANALYZE;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private sealed class BenchmarkCache(ICacheProvider inner) : ICacheProvider {
        public int LookupHits { get; private set; }

        public object? Get(string namespace_, string cacheKey) {
            var value = inner.Get(namespace_, cacheKey);
            if (namespace_ == "ReportBenchmark" && value is long) LookupHits++;
            return value;
        }

        public void Put(string namespace_, string cacheKey, object value) => inner.Put(namespace_, cacheKey, value);
        public void Flush(string namespace_) => inner.Flush(namespace_);
        public void RegisterNamespace(string namespace_, CacheConfig config) => inner.RegisterNamespace(namespace_, config);
    }

    private sealed record QueryPath<T>(string Name, Func<T> Query, Func<int>? ReadCacheHits = null);
    private sealed record PathSummary(string Workload, string Path, bool CacheEnabled,
        double P50Milliseconds, double P95Milliseconds, long MedianBytes, int CacheHits);
    private readonly record struct Measurement(double Milliseconds, long Bytes);
}

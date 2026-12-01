using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using NuVatis.Attributes;
using NuVatis.Configuration;
using NuVatis.Session;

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

    internal static void Run() {
        const string connectionString = "Data Source=RevenueSample;Mode=Memory;Cache=Shared";
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        Seed(connection);

        var config = new NuVatisConfiguration {
            DataSource = new DataSourceConfig { ProviderName = "Sqlite", ConnectionString = connectionString }
        };
        NuVatisMapperRegistry.RegisterXmlStatements(config.Statements);
        var factory = new SqlSessionFactory(config, new global::SqliteProvider());
        var mappers = new Dictionary<Type, Func<ISqlSession, object>>();
        NuVatisMapperRegistry.RegisterAll(factory, (type, create) => mappers.Add(type, create));
        factory.SetMapperFactory((type, session) => mappers[type](session));
        using var session = factory.OpenReadOnlySession();
        var mapper = session.GetMapper<IRevenueMapper>();
        var filter = new RevenueFilter(180);

        var statement = config.Statements[$"{typeof(IRevenueMapper).FullName}.FindTopCustomers"];
        var sql = statement.SqlSource.Replace("#{MinimumDay}", "@minimumDay", StringComparison.Ordinal);
        List<RevenueRow> QueryAdo() => ReadWithAdo(connection, sql, filter.MinimumDay);
        IList<RevenueRow> QueryNuVatis() => mapper.FindTopCustomers(filter);
        var expected = QueryAdo();
        if (expected.Count != 60 || !expected.SequenceEqual(QueryNuVatis())) {
            throw new InvalidOperationException("The report rows differ between NuVatis and ADO.NET.");
        }

        for (var i = 0; i < 4; i++) {
            QueryAdo();
            QueryNuVatis();
        }

        var ado = new Measurement[Iterations];
        var nuvatis = new Measurement[Iterations];
        for (var i = 0; i < Iterations; i++) {
            if (i % 2 == 0) {
                ado[i] = Measure(QueryAdo);
                nuvatis[i] = Measure(QueryNuVatis);
            } else {
                nuvatis[i] = Measure(QueryNuVatis);
                ado[i] = Measure(QueryAdo);
            }
        }

        Console.WriteLine(FormattableString.Invariant(
            $"os={RuntimeInformation.OSDescription}, runtime={RuntimeInformation.FrameworkDescription}, sqlite={connection.ServerVersion}"));
        Console.WriteLine(FormattableString.Invariant(
            $"customers={CustomerCount}, orders={OrderCount}, lines={OrderCount * 4}, returned={expected.Count}, iterations={Iterations}"));
        Console.WriteLine("path,p50_ms,p95_ms,median_managed_bytes");
        Print("ADO.NET", ado);
        Print("NuVatis XML", nuvatis);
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

    private static void Print(string path, Measurement[] samples) {
        var durations = samples.Select(sample => sample.Milliseconds).Order().ToArray();
        var allocated = samples.Select(sample => sample.Bytes).Order().ToArray();
        Console.WriteLine(FormattableString.Invariant(
            $"{path},{durations[Iterations / 2]:F3},{durations[(int)Math.Ceiling(Iterations * 0.95) - 1]:F3},{allocated[Iterations / 2]}"));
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

    private readonly record struct Measurement(double Milliseconds, long Bytes);
}

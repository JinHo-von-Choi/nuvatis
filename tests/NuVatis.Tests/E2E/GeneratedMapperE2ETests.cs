using System.Security.Cryptography;
using DotNet.Testcontainers.Builders;
using Microsoft.Data.Sqlite;
using NuVatis.Attributes;
using NuVatis.Configuration;
using NuVatis.Oracle;
using NuVatis.Provider;
using NuVatis.Session;
using Oracle.ManagedDataAccess.Client;
using Xunit;

namespace NuVatis.Tests.E2E;

[NuVatisMapper]
public interface IGeneratedE2EMapper {
    int InsertBefore(GeneratedEntry entry);
    Task<int> InsertAfter(GeneratedEntry entry, CancellationToken ct = default);
    long FindId(GeneratedEntry entry);
    int OracleScalar(GeneratedEntry entry);
    int OracleCount(GeneratedIds filter);
    int OracleInsert(GeneratedEntry entry);
}

public sealed class GeneratedEntry {
    public long Id { get; set; }
    public int Seed { get; init; }
}

public sealed record GeneratedIds(int[] Ids);

public class GeneratedMapperE2ETests {
    private const string OracleImage = "container-registry.oracle.com/database/free@sha256:0d714311690f0481b49819ff6f35f756441ca165ad3d757c90a8e351fbf567da";

    [Fact]
    [Trait("Category", "SqliteE2E")]
    public async Task GeneratedSelectKeyMatchesRowsAndHonorsReadOnlySession() {
        var connectionString = new SqliteConnectionStringBuilder {
            DataSource = Guid.NewGuid().ToString("N"),
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared
        }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using (var command = connection.CreateCommand()) {
            command.CommandText = "CREATE TABLE generated_entries (id INTEGER PRIMARY KEY AUTOINCREMENT, seed INTEGER NOT NULL)";
            command.ExecuteNonQuery();
        }

        var factory = CreateFactory(connectionString, new NuVatis.Sqlite.SqliteProvider());
        var before = new GeneratedEntry { Seed = 17 };
        var after = new GeneratedEntry { Seed = 18 };
        var outOfRange = new GeneratedEntry { Seed = 200 };
        using (var session = factory.OpenReadOnlySession()) {
            var mapper = session.GetMapper<IGeneratedE2EMapper>();
            Assert.Throws<InvalidOperationException>(() => mapper.InsertBefore(before));
            await Assert.ThrowsAsync<InvalidOperationException>(() => mapper.InsertAfter(after));
            Assert.Equal(0L, before.Id);
            Assert.Equal(0L, after.Id);
        }

        await using (var session = factory.OpenSession()) {
            var mapper = session.GetMapper<IGeneratedE2EMapper>();
            Assert.Throws<OverflowException>(() => mapper.InsertBefore(outOfRange));
            Assert.Equal(1, mapper.InsertBefore(before));
            Assert.Equal(1, await mapper.InsertAfter(after));
            await session.CommitAsync();
        }

        using var read = factory.OpenReadOnlySession();
        var reader = read.GetMapper<IGeneratedE2EMapper>();
        Assert.Equal(117L, before.Id);
        Assert.Equal(before.Id, reader.FindId(before));
        Assert.True(after.Id > before.Id);
        Assert.Equal(after.Id, reader.FindId(after));
        Assert.Equal(0L, reader.FindId(outOfRange));
    }

    [Fact]
    [Trait("Category", "E2E")]
    [Trait("Provider", "Oracle")]
    public async Task OracleGeneratedAndRegisteredSqlBindAndRollback() {
        var password = $"OraA9{Convert.ToHexString(RandomNumberGenerator.GetBytes(16))}";
        await using var container = new ContainerBuilder(OracleImage)
            .WithEnvironment("ORACLE_PWD", password)
            .WithPortBinding(1521, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("DATABASE IS READY TO USE!",
                settings => settings.WithTimeout(TimeSpan.FromMinutes(6))))
            .Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        await container.StartAsync(timeout.Token);

        var connectionString = new OracleConnectionStringBuilder {
            UserID = "system", Password = password,
            DataSource = $"{container.Hostname}:{container.GetMappedPublicPort(1521)}/FREEPDB1",
            Pooling = false
        }.ToString();
        await using (var connection = new OracleConnection(connectionString)) {
            await connection.OpenAsync(timeout.Token);
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE NUVATIS_GENERATED_ENTRIES (ID NUMBER(10) PRIMARY KEY)";
            await command.ExecuteNonQueryAsync(timeout.Token);
            command.CommandText = "INSERT INTO NUVATIS_GENERATED_ENTRIES (ID) VALUES (1)";
            await command.ExecuteNonQueryAsync(timeout.Token);
        }

        var factory = CreateFactory(connectionString, new OracleProvider());
        var ids = new GeneratedIds([1, 2]);
        using var read = factory.OpenReadOnlySession();
        var mapper = read.GetMapper<IGeneratedE2EMapper>();
        Assert.Equal(42, mapper.OracleScalar(new GeneratedEntry { Seed = 42 }));
        Assert.Equal(1, mapper.OracleCount(ids));
        var statementId = $"{typeof(IGeneratedE2EMapper).FullName}.OracleCount";
        Assert.Equal(1, await read.SelectOneAsync<int>(statementId, ids, timeout.Token));

        await using (var write = factory.OpenSession()) {
            var writer = write.GetMapper<IGeneratedE2EMapper>();
            Assert.Equal(1, writer.OracleInsert(new GeneratedEntry { Seed = 2 }));
            Assert.Equal(2, writer.OracleCount(ids));
            await write.RollbackAsync(timeout.Token);
        }
        Assert.Equal(1, mapper.OracleCount(ids));
    }

    private static SqlSessionFactory CreateFactory(string connectionString, IDbProvider provider) {
        var configuration = new NuVatisConfiguration {
            DataSource = new DataSourceConfig { ProviderName = provider.Name, ConnectionString = connectionString }
        };
        NuVatisMapperRegistry.RegisterXmlStatements(configuration.Statements);
        var factory = new SqlSessionFactory(configuration, provider);
        var mappers = new Dictionary<Type, Func<ISqlSession, object>>();
        NuVatisMapperRegistry.RegisterAll(factory, (type, create) => mappers.Add(type, create));
        factory.SetMapperFactory((type, session) => mappers[type](session));
        return factory;
    }
}

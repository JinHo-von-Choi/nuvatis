# Configuration

## DI 기반 설정

```csharp
builder.Services.AddNuVatis(options => {
    options.ConnectionString = builder.Configuration.GetConnectionString("Default");
    options.Provider         = new PostgreSqlProvider();
    options.AutoCommit       = false;    // 기본값: false (명시적 Commit 필요)
    options.DefaultTimeout   = 30;       // 기본 커맨드 타임아웃 (초)
    options.RegisterMappers(NuVatisMapperRegistry.RegisterAll);
    options.RegisterAttributeStatements(stmts => {
        NuVatisMapperRegistry.RegisterAttributeStatements(stmts);
        NuVatisMapperRegistry.RegisterXmlStatements(stmts);   // XML 매퍼 사용 시 필수
    });
});
```

`RegisterXmlStatements`는 v2.3.0에서 추가된 SG 생성 메서드다. XML 매퍼의 statement를 Source Generator 경로로 등록하며, `<foreach>`/`<if>`/`<where>` 등 동적 태그가 포함된 statement는 `DynamicSqlBuilder` 람다로 등록된다.

XML 매퍼를 사용하지 않거나 `SqlSessionFactoryBuilder.AddXmlMapper()` 런타임 파싱만 사용하는 경우에는 기존 코드 그대로 유지해도 무방하다.

## 수동 설정 (Non-DI)

```csharp
var config = new NuVatisConfigurationBuilder()
    .ConnectionString("Host=localhost;Database=mydb;Username=app;Password=***")
    .Provider(new PostgreSqlProvider())
    .AddXmlMapper("Mappers/UserMapper.xml")
    .Build();

var factory = new SqlSessionFactory(config);
using var session = factory.OpenSession();
```

## Provider 목록

| Provider | Class | NuGet Package |
|----------|-------|---------------|
| PostgreSQL | `PostgreSqlProvider` | NuVatis.PostgreSql |
| MySQL/MariaDB | `MySqlProvider` | NuVatis.MySql |
| SQL Server | `SqlServerProvider` | NuVatis.SqlServer |
| SQLite | `SqliteProvider` | NuVatis.Sqlite |

## autoCommit 모드

| 모드 | 동작 |
|------|------|
| `false` (기본) | Commit 없이 Dispose 시 자동 Rollback. 안전한 기본값 |
| `true` | 매 실행 후 자동 커밋. 읽기 전용 세션에 적합 |

## Command Timeout

Statement 단위로 타임아웃을 설정할 수 있다. 우선순위: Statement > Session Default.

```xml
<select id="HeavyReport" commandTimeout="120">
  SELECT ... FROM large_aggregate_table ...
</select>
```

## Second-Level Cache

자동 커밋 세션에서 등록된 조회에 공유 캐시를 적용한다.

```csharp
using var cache = new MemoryCacheProvider();
cache.RegisterNamespace("Reports", new CacheConfig { Size = 512, FlushIntervalMs = 600_000 });

var configuration = new NuVatisConfiguration {
    DataSource = dataSource,
    CacheProvider = cache,
    Statements = {
        ["Reports.Count"] = new MappedStatement {
            Id = "Count",
            Namespace = "Reports",
            Type = StatementType.Select,
            SqlSource = "SELECT COUNT(*) FROM reports",
            UseCache = true
        }
    }
};

var factory = new SqlSessionFactory(configuration, provider);
using var session = factory.OpenReadOnlySession();
var count = session.SelectOne<long>("Reports.Count");
```

커밋된 쓰기는 해당 네임스페이스를 무효화한다. 외부 트랜잭션과 등록되지 않은 직접 SQL로 쓰기를 수행했다면 호출자가 커밋 후 `factory.Configuration.InvalidateCache(namespaceName)`을 호출한다. 이 메서드는 캐시를 비우고 커밋 전 조회 결과가 다시 저장되는 것을 막는다.

같은 데이터 소스와 매퍼를 사용하는 인스턴스는 캐시 저장소를 공유할 수 있다. 사용자 정의 `ICacheProvider`는 `.nuvatis.cache.generations.`로 시작하는 예약 네임스페이스의 문자열 값도 인스턴스 간에 공유한다. 이 접두사를 사용하는 매퍼는 DB에서 직접 조회한다. 데이터 소스나 매퍼가 다른 애플리케이션에는 별도 캐시 키 공간을 사용한다.

세대 기반 무효화를 지원하는 버전으로 순차 배포할 때는 혼용 기간 동안 모든 인스턴스의 2차 캐시를 끈다. 업그레이드를 마치면 공유 캐시를 비우고 다시 활성화한다. 저장소가 세대 갱신과 삭제를 모두 거부하면, 결과 삭제에 성공해도 다른 인스턴스에서 진행 중인 조회가 이전 결과를 다시 저장할 수 있다.

## Interceptors

```csharp
builder.Services.AddNuVatis(options => {
    options.AddInterceptor(new MetricsInterceptor());
    options.AddInterceptor(new OpenTelemetryInterceptor());
});
```

## TypeHandler

커스텀 타입 변환을 등록한다. 내장 TypeHandler:

| TypeHandler | 변환 |
|-------------|------|
| `DateOnlyTypeHandler` | DateOnly <-> DateTime |
| `TimeOnlyTypeHandler` | TimeOnly <-> TimeSpan |
| `EnumStringTypeHandler<T>` | Enum <-> string |
| `JsonTypeHandler<T>` | POCO <-> JSON string |

```csharp
builder.Services.AddNuVatis(options => {
    options.RegisterTypeHandler<DateOnly>(new DateOnlyTypeHandler());
    options.RegisterTypeHandler<OrderStatus>(new EnumStringTypeHandler<OrderStatus>());
});
```

## Fluent Builder API (Non-DI)

```csharp
var factory = new SqlSessionFactoryBuilder()
    .ConnectionString("Host=localhost;Database=mydb;Username=app;Password=***")
    .Provider(new PostgreSqlProvider())
    .AddXmlMapperDirectory("Mappers")
    .AddInterceptor(new LoggingInterceptor(logger))
    .RegisterTypeHandler<DateOnly>(new DateOnlyTypeHandler())
    .Build();
```

## .NET Aspire 통합

```csharp
builder.AddNuVatisAspire(options => {
    options.ConnectionString = builder.Configuration.GetConnectionString("Default");
    options.Provider         = new PostgreSqlProvider();
});
```

Aspire 통합 시 Health Check와 OpenTelemetry 트레이싱이 자동 구성된다.

## Health Check

```csharp
builder.Services.AddHealthChecks().AddNuVatis();
```

`SELECT 1` 핑 쿼리로 DB 연결 상태를 검증한다.

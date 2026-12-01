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
| `false` (기본) | `Commit()` 없이 세션을 닫으면 열린 트랜잭션을 롤백한다. |
| `true` | 쓰기 명령을 실행할 때마다 커밋한다. |

쓰기 메서드를 막으려면 `OpenReadOnlySession()`으로 세션을 연다. DB에서 쓰기 권한을 막으려면 읽기 전용 계정을 사용한다.

## Command Timeout

등록된 구문의 `timeout`은 세션의 기본값보다 우선한다. 단위는 초다.

```xml
<select id="HeavyReport" timeout="120">
  SELECT ... FROM large_aggregate_table ...
</select>
```

## Second-Level Cache

여러 자동 커밋 세션에서 같은 보고서 건수를 반복해서 읽는다고 하자. `Reports` 네임스페이스를 등록한 뒤 `Reports.Count`에 `UseCache = true`를 지정하면 조회 결과를 공유할 수 있다.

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

NuVatis는 구문 ID, DB 공급자, 실행할 SQL, 반환 타입과 조회 형태로 캐시 키를 만든다. 파라미터의 값과 타입도 바인딩 순서대로 키에 넣는다. 숫자나 문자열처럼 값을 바꿀 수 없는 타입과 그 목록을 캐시할 수 있다. 목록은 복사해서 저장하고, 캐시에서 읽을 때마다 새 목록을 반환한다.

수정 가능한 객체를 반환하거나 캐시에서 지원하지 않는 타입을 바인딩하면 DB에서 읽는다. 인터셉터가 등록된 세션과 트랜잭션 안의 조회도 DB에서 읽는다. 직접 SQL과 스트리밍은 2차 캐시를 거치지 않는다.

NuVatis는 등록된 쓰기 구문을 커밋할 때 그 네임스페이스의 캐시를 비운다. 외부 트랜잭션이나 등록되지 않은 직접 SQL로 데이터를 바꿨다면 커밋 후 `factory.Configuration.InvalidateCache(namespaceName)`을 호출한다.

같은 데이터 소스와 매퍼를 쓰는 인스턴스끼리 캐시를 공유한다. `ICacheProvider`를 직접 구현할 때는 `.nuvatis.cache.generations.`로 시작하는 네임스페이스의 문자열 값도 인스턴스 간에 공유한다. 매퍼가 이 접두사를 쓰면 NuVatis는 조회를 DB로 보낸다. 데이터 소스나 매퍼가 다르면 캐시를 따로 둔다.

캐시 키나 캐시를 비우는 방식이 바뀌는 버전으로 순차 배포할 때는 먼저 모든 인스턴스에서 2차 캐시를 끈다. 마지막 인스턴스까지 업그레이드한 뒤 공유 캐시를 비우고 다시 켠다.

캐시를 읽거나 저장하지 못하면 NuVatis는 DB 조회 결과를 반환한다. 로그에는 실패한 작업과 예외 타입을 남긴다. 캐시 세대를 갱신하지 못하면 캐시를 비웠더라도 다른 인스턴스에서 진행 중인 조회가 이전 결과를 다시 저장할 수 있다.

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

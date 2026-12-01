# Session Lifecycle

## 세션 생명주기

```
SqlSessionFactory.OpenSession()
    |
    v
SqlSession 생성 (커넥션 미획득, Lazy)
    |
    v
첫 쿼리 실행 시 -> DbConnection 획득
    |
    v
쿼리 실행 (SelectOne, SelectList, Insert, Update, Delete, ...)
    |
    v
Commit() 또는 Rollback()
    |
    v
Dispose() -> 커넥션 반환, autoCommit=false이고 Commit 없으면 자동 Rollback
```

## 환경별 생명주기

| 환경 | 등록 방식 | 생명주기 |
|------|---------|---------|
| ASP.NET Core (DI) | Scoped | HTTP 요청 당 1개 세션 |
| Generic Host (DI) | Scoped | DI Scope 당 1개 |
| Console/Batch | Manual | using 블록 |

## Thread Safety

ISqlSession은 스레드 안전하지 않다. `Interlocked.CompareExchange`로 동시 접근을 감지하여 `InvalidOperationException`을 발생시킨다.

병렬 처리가 필요하면 각 스레드에서 별도 세션을 생성한다:

```csharp
await Parallel.ForEachAsync(items, async (item, ct) => {
    using var session = factory.OpenSession(autoCommit: true);
    var mapper = session.GetMapper<IItemMapper>();
    await mapper.ProcessAsync(item, ct);
});
```

## autoCommit 모드

### autoCommit: false (기본)

```csharp
using var session = factory.OpenSession();
session.Insert("...", data);
session.Commit();        // 명시적 Commit 필요
```

열린 트랜잭션이나 대기 중인 배치를 남긴 채 세션을 종료하면 롤백 처리와 경고 로그가 발생한다. 같은 세션에서 Commit 또는 Rollback 후 명령을 실행하면 다음 트랜잭션이 시작된다.

트랜잭션 세션은 항상 현재 트랜잭션의 DB 결과를 읽는다. 반복 조회에 공유 캐시를 적용하려면 트랜잭션 밖에서 `OpenReadOnlySession()`을 사용한다. 외부에서 쓰기를 커밋한 경우 `factory.Configuration.InvalidateCache(namespaceName)`을 호출한다.

### autoCommit: true

```csharp
using var session = factory.OpenSession(autoCommit: true);
var data = session.SelectList<Item>("Items.GetAll");
// Dispose 시 별도 처리 없음
```

`OpenSession(autoCommit: true)`에서는 조회와 쓰기를 모두 할 수 있다. 쓰기 명령은 실행할 때마다 커밋된다.

`OpenReadOnlySession()`은 자동 커밋으로 조회하는 세션을 연다. NuVatis는 등록된 쓰기 구문, 생성 매퍼의 쓰기 메서드, `ExecuteSql`과 `ExecuteSqlAsync`를 인터셉터나 DB 호출 전에 거부한다. 직접 작성한 조회 SQL이나 저장 프로시저에서도 쓰기를 막으려면 DB 읽기 전용 계정으로 연결한다.

## Interceptor 실행 순서

```
RunBefore(ctx)          -- 실행 전 인터셉터
    |
    v
Stopwatch.Start()
    |
    v
Executor 실행 (DB 쿼리)
    |
    v
Stopwatch.Stop()
    |
    v
ctx.ElapsedMilliseconds 설정
    |
    v
RunAfter(ctx)           -- 실행 후 인터셉터 (elapsed, 예외 정보 포함)
```

예외 발생 시에도 RunAfter가 호출된다 (ctx.Exception에 예외 정보 포함).

## Lazy Connection

세션 생성 시점에는 커넥션을 획득하지 않는다. 첫 쿼리 실행 시점에 커넥션을 열어 커넥션 풀 고갈을 방지한다.

```
OpenSession()      -- 커넥션: 없음
SelectOne(...)     -- 커넥션: 획득
SelectList(...)    -- 커넥션: 기존 것 재사용
Commit()           -- 커넥션: 트랜잭션 커밋
Dispose()          -- 커넥션: 반환
```

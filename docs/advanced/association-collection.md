# 조인 결과를 객체에 담기

소스 생성 매퍼는 결과를 한 행씩 읽어 `resultMap`에 지정한 속성을 채운다. 조인으로 읽은 부서나 주문 목록을 사용자 객체에 담으려면 `DbDataReader`를 `ResultMapper`에 넘긴다.

## 사용자와 부서처럼 1:1로 연결된 객체

`ResultMapDefinition.Associations`에 부서를 담을 속성과 부서 매핑의 ID를 지정한다. 부서 매핑이 `id`를 읽고 `ColumnPrefix`를 `dept_`로 설정했다면 `SELECT`에 `d.id AS dept_id`를 쓴다. `MapRow<T>`는 현재 행에서 사용자와 부서를 함께 읽는다.

`LEFT JOIN`에 맞는 부서가 없어도 `MapRow<T>`는 부서 객체를 만든다. 부서가 실제로 있는지 확인하려면 ID를 `long?` 같은 nullable 속성에 담고 `null`인지 검사한다.

## 사용자별 주문 목록처럼 1:N으로 연결된 객체

열린 DB 연결을 `connection`에 전달한다. 이 예제는 사용자마다 주문 목록을 채운다.

```csharp
using System.Collections.Generic;
using NuVatis.Mapping;

var maps = new Dictionary<string, ResultMapDefinition> {
    ["Order"] = new() {
        Id = "Order", Type = typeof(Order).FullName!,
        Mappings = [
            new() { Column = "id", Property = nameof(Order.Id), IsId = true },
            new() { Column = "amount", Property = nameof(Order.Amount) }
        ]
    },
    ["UserWithOrders"] = new() {
        Id = "UserWithOrders", Type = typeof(User).FullName!,
        Mappings = [
            new() { Column = "user_id", Property = nameof(User.Id), IsId = true },
            new() { Column = "user_name", Property = nameof(User.Name) }
        ],
        Collections = [
            new() { Property = nameof(User.Orders), ResultMapId = "Order", ColumnPrefix = "order_" }
        ]
    }
};

using var command = connection.CreateCommand();
command.CommandText = """
    SELECT u.id AS user_id, u.user_name, o.id AS order_id, o.amount AS order_amount
    FROM users u LEFT JOIN orders o ON o.user_id = u.id
    ORDER BY u.id, o.id
    """;
using var reader = command.ExecuteReader();
var users = new ResultMapper(maps).MapRows<User>(reader, "UserWithOrders");

public class User {
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public List<Order> Orders { get; set; } = [];
}

public class Order {
    public long Id { get; set; }
    public decimal Amount { get; set; }
}
```

`MapRows`는 같은 사용자 ID가 있는 행을 한 사용자로 묶는다. 주문 ID의 모든 컬럼에 값이 있을 때 주문을 추가한다. 같은 사용자의 목록에 같은 주문 ID가 다시 나오면 건너뛴다. 주문이 없는 사용자는 빈 목록을 유지한다. 주문 ID를 지정하지 않으면 매핑할 값이 있는 행을 순서대로 추가한다.

복합 ID는 컬럼마다 값과 타입을 비교한다. 복합 부모 ID에서는 조회에 빠진 컬럼과 조회 결과가 `NULL`인 컬럼을 구분한다.

목록 여러 개를 한 번에 조인하면 같은 행이 반복될 수 있다. 주문마다 상세 항목까지 담아야 한다면 주문과 상세를 따로 조회한 뒤 주문 ID로 묶는다. 상세가 필요할 때만 읽으려면 별도 매퍼 메서드를 두거나 `LazyValue<T>`에 조회 함수를 넘긴다.

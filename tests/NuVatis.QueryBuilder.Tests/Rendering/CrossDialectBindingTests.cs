using NuVatis.QueryBuilder.Rendering;

namespace NuVatis.QueryBuilder.Tests.Rendering;

public class CrossDialectBindingTests {
    [Theory]
    [InlineData("sqlserver", '[', ']', " AS ", "@p0", "@p1", "@p2", "@p3", "OFFSET 20 ROWS FETCH NEXT 10 ROWS ONLY")]
    [InlineData("mysql", '`', '`', " AS ", "@p0", "@p1", "@p2", "@p3", "LIMIT 10 OFFSET 20")]
    [InlineData("postgres", '"', '"', " AS ", "$1", "$2", "$3", "$4", "LIMIT 10 OFFSET 20")]
    [InlineData("oracle", '"', '"', " ", ":p0", ":p1", ":p2", ":p3", "OFFSET 20 ROWS FETCH NEXT 10 ROWS ONLY")]
    public void JoinAndPaginationKeepFieldAliasesAndParameterOrder(string engine, char left, char right,
        string aliasSeparator, string p0, string p1, string p2, string p3, string pagination) {
        var customers = new TableNode("sales", "customers").As("c");
        var orders = new TableNode("sales", "orders").As("o");
        var customerId = new FieldNode<int>(customers, "id");
        var orderId = new FieldNode<int>(orders, "customer_id");
        var status = new FieldNode<string>(orders, "status");
        var total = Agg.Sum("o.id");
        ISqlDialect dialect = engine switch {
            "sqlserver" => new SqlServerDialect(),
            "mysql" => new MySqlDialect(),
            "postgres" => new PostgreSqlDialect(),
            "oracle" => new OracleDialect(),
            _ => throw new ArgumentOutOfRangeException(nameof(engine))
        };
        var query = new SelectQuery().Select(customerId, total).From(customers).LeftJoin(orders)
            .On(customerId.Eq(orderId).And(status.Eq("paid")))
            .Where(customerId.In([4, 7]))
            .GroupBy(customerId).Having(total.Gt(5m))
            .OrderBy(customerId.Asc()).Limit(10).Offset(20);

        var result = dialect.Render(query);
        string Q(string value) => $"{left}{value}{right}";
        var aggregate = $"SUM({Q("o")}.{Q("id")})";
        Assert.Equal($"SELECT {Q("c")}.{Q("id")}, {aggregate} FROM {Q("sales")}.{Q("customers")}{aliasSeparator}{Q("c")}" +
            $" LEFT JOIN {Q("sales")}.{Q("orders")}{aliasSeparator}{Q("o")}" +
            $" ON {Q("c")}.{Q("id")} = {Q("o")}.{Q("customer_id")} AND {Q("o")}.{Q("status")} = {p0}" +
            $" WHERE {Q("c")}.{Q("id")} IN ({p1}, {p2}) GROUP BY {Q("c")}.{Q("id")} HAVING {aggregate} > {p3}" +
            $" ORDER BY {Q("c")}.{Q("id")} ASC {pagination}", result.Sql);
        Assert.Equal(new object?[] { "paid", 4, 7, 5m }, result.Parameters);
    }
}

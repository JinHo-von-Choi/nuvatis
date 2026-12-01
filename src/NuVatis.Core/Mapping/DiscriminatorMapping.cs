namespace NuVatis.Mapping;

/**
 * MyBatis &lt;discriminator&gt; 설정을 표현하는 모델.
 * 컬럼 값별 ResultMap 식별자를 보관한다.
 *
 * @author 최진호
 * @date   2026-02-24
 */
public sealed class DiscriminatorMapping {
    /// <summary>판별 기준이 되는 DB 컬럼 이름.</summary>
    public required string              Column   { get; init; }
    /// <summary>판별 컬럼의 JDBC/DB 타입 이름 (예: "INTEGER", "VARCHAR").</summary>
    public required string              JdbcType { get; init; }
    /// <summary>컬럼 값(key) → 적용할 ResultMap ID(value) 매핑 테이블.</summary>
    public Dictionary<string, string>   Cases    { get; init; } = new();
}

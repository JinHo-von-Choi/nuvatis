# XML Mapper Tag Reference

작성자: 최진호
작성일: 2026-03-01

모든 XML 매퍼 태그와 속성의 완전한 레퍼런스.

---

## mapper (루트 요소)

모든 Mapper XML 파일의 루트 요소.

```xml
<mapper namespace="MyApp.Mappers.IUserMapper">
  <!-- 태그들 -->
</mapper>
```

**속성**

| 속성 | 필수 | 설명 |
|------|------|------|
| `namespace` | 예 | C# Mapper 인터페이스의 완전한 이름. `[NuVatisMapper]` 인터페이스의 FQN과 정확히 일치해야 한다. |

**주의**: namespace 불일치 시 Source Generator가 NV002를 발생시켜 빌드가 실패한다.

---

## select

SELECT 쿼리를 정의한다. 단일 행 또는 여러 행 조회 모두 이 태그를 사용한다.

```xml
<select id="GetById" resultMap="UserResult" timeout="30">
  SELECT id, user_name, email FROM users WHERE id = #{Id}
</select>
```

**속성**

| 속성 | 필수 | 기본값 | 설명 |
|------|------|--------|------|
| `id` | 예 | — | Statement 식별자. Mapper 인터페이스 메서드명과 일치해야 한다 |
| `resultMap` | 조건부 | — | 결과 매핑에 사용할 `<resultMap>` id. `resultType`과 중복 불가 |
| `resultType` | 조건부 | — | 결과 C# 타입명. `resultMap`과 중복 불가. 컬럼명 자동 매칭(ColumnMapper 사용) |
| `timeout` | 아니오 | 팩토리 기본값 | Statement별 실행 타임아웃 (초). 기본값은 `NuVatisOptions.DefaultCommandTimeout` |

**resultMap vs resultType**

| 방식 | 장점 | 단점 |
|------|------|------|
| `resultMap` | 명시적 컬럼-프로퍼티 매핑, Association/Collection 지원, Source Generator 최적화 | XML 정의 필요 |
| `resultType` | 정의 없이 간단히 사용 | 런타임 ColumnMapper(리플렉션), Association/Collection 불가 |

**예제 — 단일 행 반환**

```csharp
// 인터페이스
User? GetById(int id);
```

```xml
<select id="GetById" resultMap="UserResult">
  SELECT id, user_name, email FROM users WHERE id = #{Id}
</select>
```

**예제 — 여러 행 반환**

인터페이스 메서드의 반환 타입이 `IList<T>` / `IEnumerable<T>` / `Task<IList<T>>` 이면 Source Generator가 `SelectList` 호출 코드를 생성한다.

```csharp
IList<User> GetAll();
Task<IList<User>> SearchAsync(UserSearchParam param);
```

```xml
<select id="GetAll" resultMap="UserResult">
  SELECT id, user_name, email FROM users ORDER BY id
</select>
```

**예제 — 스트리밍 반환**

인터페이스 메서드의 반환 타입이 `IAsyncEnumerable<T>`이면 `SelectStream` 호출 코드가 생성된다.

```csharp
IAsyncEnumerable<LogEntry> StreamAll(CancellationToken ct = default);
```

```xml
<select id="StreamAll" resultType="LogEntry">
  SELECT id, message, level, created_at FROM logs ORDER BY created_at
</select>
```

---

## insert

INSERT 쿼리를 정의한다. 반환값은 영향받은 행 수(`int`).

```xml
<insert id="Insert" timeout="30">
  INSERT INTO users (user_name, email, created_at)
  VALUES (#{UserName}, #{Email}, #{CreatedAt})
</insert>
```

**속성**

| 속성 | 필수 | 기본값 | 설명 |
|------|------|--------|------|
| `id` | 예 | — | Statement 식별자. Mapper 메서드명과 일치 |
| `timeout` | 아니오 | 팩토리 기본값 | 실행 타임아웃 (초) |

**Auto-Increment Key 반환 — selectKey**

`<selectKey>`는 INSERT 전이나 후에 키를 구해 파라미터 객체에 넣는다. SQLite의 자동 증가 키는 INSERT를 실행한 연결에서 `last_insert_rowid()`로 읽는다.

```xml
<insert id="Insert">
  <selectKey keyProperty="Id" order="After">
    SELECT last_insert_rowid()
  </selectKey>
  INSERT INTO users (user_name, email) VALUES (#{UserName}, #{Email})
</insert>
```

```csharp
session.Insert("UserMapper.Insert", user);
// user.Id에 DB가 생성한 PK 값이 주입되어 있다
```

**selectKey 속성**

| 속성 | 필수 | 설명 |
|------|------|------|
| `keyProperty` | 예 | PK 값을 설정할 파라미터 객체의 프로퍼티명 |
| `order` | 아니오 | `Before` 또는 `After` (기본: `After`). INSERT 전/후 실행 시점 |
| `resultType` | 아니오 | 키 값을 변환할 타입. CLR 타입명, `int` 같은 C# 기본 별칭, 등록한 타입 별칭을 쓸 수 있다. 생략하면 키 속성의 타입을 사용한다. |

`keyProperty`에 적은 속성이 없거나 읽기 전용이면 NuVatis는 INSERT 전에 오류를 낸다.

`Before`는 키를 먼저 구한다. INSERT 조건이나 파라미터에서 그 값을 바로 쓸 수 있다. Oracle 시퀀스에서 키를 구하는 예는 `SELECT user_seq.NEXTVAL FROM DUAL`이다. `After`는 INSERT 다음에 키를 구한다. `resultType`을 지정하면 먼저 그 타입으로 바꾼 뒤 키 속성에 넣는다. 등록 구문과 생성 매퍼에 같은 규칙을 적용한다.

배치 세션은 `Before`에서 키를 구한 뒤 INSERT를 큐에 넣는다. `After`가 필요하면 일반 세션을 사용한다. 롤백하면 DB의 변경은 취소되고 객체에 넣은 키 값은 남는다.

자동 커밋에서는 `After`로 키를 읽거나 변환하기 전에 INSERT가 이미 커밋됐을 수 있다. 키를 구하지 못했을 때 INSERT도 취소하려면 트랜잭션에서 실행한다.

**PostgreSQL RETURNING 방식 (대안)**

`selectKey` 없이 `RETURNING` 절과 별도 `<select>` 를 조합하는 방식도 사용 가능하다:

```xml
<select id="InsertAndReturnId" resultType="long">
  INSERT INTO users (user_name, email) VALUES (#{UserName}, #{Email})
  RETURNING id
</select>
```

```csharp
long newId = mapper.InsertAndReturnId(param);
```

---

## update

UPDATE 쿼리를 정의한다. 반환값은 업데이트된 행 수(`int`).

```xml
<update id="Update">
  UPDATE users SET user_name = #{UserName}, email = #{Email}
  WHERE id = #{Id}
</update>
```

**속성**

| 속성 | 필수 | 설명 |
|------|------|------|
| `id` | 예 | Statement 식별자 |
| `timeout` | 아니오 | 실행 타임아웃 (초) |

---

## delete

DELETE 쿼리를 정의한다. 반환값은 삭제된 행 수(`int`).

```xml
<delete id="Delete">
  DELETE FROM users WHERE id = #{Id}
</delete>
```

---

## resultMap

소스 생성기는 `<id>`와 `<result>`에 지정한 컬럼의 값을 C# 속성에 넣는다. 조인 결과를 관계 객체나 목록으로 읽는 방법은 별도 가이드에서 설명한다. [조인 결과를 객체에 담기](../advanced/association-collection.md)

```xml
<resultMap id="UserResult" type="User">
  <id column="user_id" property="Id" />
  <result column="user_name" property="UserName" />
  <result column="email" property="Email" />
  <result column="status" property="Status" />
</resultMap>
```

**속성**

| 속성 | 필수 | 설명 |
|------|------|------|
| `id` | 예 | ResultMap 식별자. `<select>`의 `resultMap` 속성에서 참조 |
| `type` | 예 | 매핑할 C# 타입명. 완전한 이름 또는 타입 별칭 |
| `extends` | 아니오 | XML 파서가 읽는 상속 정보. 생성 매퍼에서 쓸 컬럼은 각각의 `resultMap`에 직접 적는다. |

### id

생성 매퍼는 `<id>`와 `<result>`를 같은 방식으로 읽는다. `ResultMapper`에서 조인 결과를 ID로 묶으려면 해당 `ResultMapping`에 `IsId = true`를 지정한다.

```xml
<id column="user_id" property="Id" />
```

| 속성 | 필수 | 설명 |
|------|------|------|
| `column` | 예 | DB 컬럼명 |
| `property` | 예 | C# 프로퍼티명 |

### result

일반 컬럼을 프로퍼티에 매핑한다.

```xml
<result column="user_name" property="UserName" />
<result column="status" property="Status" />
```

| 속성 | 필수 | 설명 |
|------|------|------|
| `column` | 예 | DB 컬럼명 |
| `property` | 예 | C# 프로퍼티명 |

### association (1:1 관계)

부서나 프로필처럼 연결된 객체를 함께 읽으려면 `ResultMapDefinition.Associations`에 관계를 설정하고 `ResultMapper`를 호출한다.

### collection (1:N 관계)

조인 결과를 목록에 담으려면 `ResultMapDefinition.Collections`를 설정하고 `ResultMapper.MapRows`를 호출한다. 목록이 필요할 때만 조회하려면 별도 매퍼 메서드를 두거나 `LazyValue<T>`에 조회 함수를 넘긴다.

### discriminator (다형성 매핑)

생성 매퍼는 `<discriminator>` 설정을 무시한다. 조회 결과에 따라 다른 객체 타입을 만들려면 직접 작성한 행 매퍼에서 판별 컬럼을 읽고 타입을 선택한다.

## 2차 캐시

자동 커밋 세션에서 프로그래밍 방식으로 등록한 `MappedStatement`의 `UseCache`를 설정한다. `NuVatisConfiguration.CacheProvider`에 공급자를 지정하고 `RegisterNamespace`로 해당 네임스페이스를 등록한다. 트랜잭션 세션은 공유 캐시를 우회한다. 외부 트랜잭션을 커밋한 호출자는 `factory.Configuration.InvalidateCache(namespaceName)`으로 변경한 네임스페이스를 무효화한다.

캐시에 저장할 수 있는 결과와 인터셉터 사용 시 동작은 [2차 캐시 설정](../getting-started/configuration.md#second-level-cache)을 참고한다.

---

## if

조건이 참일 때만 해당 SQL 조각을 포함한다.

```xml
<if test="UserName != null">
  AND user_name LIKE #{UserName}
</if>
```

**속성**

| 속성 | 필수 | 설명 |
|------|------|------|
| `test` | 예 | 평가할 C# 표현식. `true`이면 내부 SQL 포함. 파라미터 객체의 프로퍼티에 직접 접근 가능 |

**test 표현식 규칙**

- 파라미터가 POCO인 경우: 프로퍼티명 직접 참조 (`UserName != null`, `Age > 0`)
- 문자열 비교: `SortBy == 'name'` (작은따옴표 사용)
- null 체크: `Property != null`
- 숫자 비교: `Count > 0`, `Age >= 18`
- 복합 조건: `&&`, `||` 사용 (`Name != null && Age > 0`)

**Source Generator**는 `test` 표현식을 컴파일 타임에 검증한다. 잘못된 표현식은 NV005 오류.

---

## where

자동 WHERE 절 처리기. 내부 조건들이 모두 비어 있으면 WHERE 자체를 생성하지 않는다. 첫 조건의 선행 `AND`/`OR`을 자동 제거한다.

```xml
<where>
  <if test="UserName != null">AND user_name LIKE #{UserName}</if>
  <if test="Email != null">AND email = #{Email}</if>
</where>
```

**동작 예시**

```sql
-- UserName만 있을 때
WHERE user_name LIKE @p0

-- UserName, Email 모두 있을 때
WHERE user_name LIKE @p0 AND email = @p1

-- 모두 null일 때
(WHERE 절 없음)
```

---

## set

자동 SET 절 처리기. 동적 UPDATE에 사용한다. 내부 조건들의 후행 쉼표를 자동 제거한다.

```xml
<update id="UpdatePartial">
  UPDATE users
  <set>
    <if test="UserName != null">user_name = #{UserName},</if>
    <if test="Email != null">email = #{Email},</if>
    <if test="IsActive != null">is_active = #{IsActive},</if>
  </set>
  WHERE id = #{Id}
</update>
```

**동작 예시**

```sql
-- Email만 있을 때
UPDATE users SET email = @p0 WHERE id = @p1

-- UserName, IsActive가 있을 때
UPDATE users SET user_name = @p0, is_active = @p1 WHERE id = @p2
```

---

## foreach

컬렉션을 반복하며 SQL을 생성한다. `WHERE IN` 절, 배치 INSERT 등에 활용한다.

```xml
<foreach collection="Ids" item="id" open="(" separator="," close=")">
  #{id}
</foreach>
```

**속성**

| 속성 | 필수 | 설명 |
|------|------|------|
| `collection` | 예 | 파라미터 객체의 컬렉션 프로퍼티명 |
| `item` | 예 | 각 요소를 참조할 변수명. `#{item}` 또는 `#{item.Property}` 형태로 사용 |
| `open` | 아니오 | 반복 시작 전 출력할 문자열 |
| `separator` | 아니오 | 각 요소 사이에 삽입할 문자열 |
| `close` | 아니오 | 반복 종료 후 출력할 문자열 |
| `index` | 아니오 | 현재 인덱스를 참조할 변수명 (0부터 시작) |

**WHERE IN 예제**

```xml
<select id="GetByIds" resultMap="UserResult">
  SELECT * FROM users WHERE id IN
  <foreach collection="Ids" item="id" open="(" separator="," close=")">
    #{id}
  </foreach>
</select>
```

```csharp
var users = mapper.GetByIds(new { Ids = new[] { 1, 2, 3, 4 } });
```

**배치 INSERT 예제**

```xml
<insert id="InsertBatch">
  INSERT INTO users (user_name, email) VALUES
  <foreach collection="Users" item="u" separator=",">
    (#{u.UserName}, #{u.Email})
  </foreach>
</insert>
```

**index 활용 예제**

```xml
<foreach collection="Items" item="item" index="idx" separator=",">
  (@p#{idx}_name, @p#{idx}_value)
</foreach>
```

---

## choose / when / otherwise

Switch-case 구조의 조건 분기. 첫 번째 `true`인 `<when>` 하나만 실행된다. 모든 `<when>`이 `false`이면 `<otherwise>`가 실행된다.

```xml
<choose>
  <when test="SortBy == 'name'">user_name ASC</when>
  <when test="SortBy == 'email'">email ASC</when>
  <when test="SortBy == 'date'">created_at DESC</when>
  <otherwise>id ASC</otherwise>
</choose>
```

`<if>`는 독립적으로 평가되지만, `<choose>`는 첫 번째 매칭 조건에서 멈춘다.

---

## bind

OGNL 표현식 결과를 변수로 바인딩한다. 반복 사용되는 표현식이나 SQL 파라미터로 직접 전달하기 어려운 값을 가공할 때 유용하다.

```xml
<bind name="searchPattern" value="'%' + Keyword + '%'" />
SELECT * FROM users WHERE user_name LIKE #{searchPattern}
```

**속성**

| 속성 | 필수 | 설명 |
|------|------|------|
| `name` | 예 | 바인딩 변수명. 이후 `#{name}` 또는 `${name}`으로 참조 |
| `value` | 예 | C# 표현식. 문자열 연결(`+`), 조건 연산자 등 사용 가능 |

**LIKE 패턴 예제**

```xml
<select id="Search" resultMap="UserResult">
  <bind name="namePattern" value="'%' + Name + '%'" />
  SELECT * FROM users WHERE user_name LIKE #{namePattern}
</select>
```

---

## sql / include

재사용 가능한 SQL 조각을 정의하고 참조한다.

### sql

```xml
<sql id="userColumns">
  id, user_name, email, created_at, is_active
</sql>
```

**속성**: `id` — SQL 조각의 식별자.

### include

```xml
<select id="GetById" resultMap="UserResult">
  SELECT <include refid="userColumns" />
  FROM users WHERE id = #{Id}
</select>
```

**속성**: `refid` — 참조할 `<sql>` 태그의 `id`.

**다른 파일의 sql 참조** (cross-file include):

```xml
<!-- 다른 namespace의 sql 참조 -->
<include refid="CommonMappers.ICommonMapper.commonColumns" />
```

---

## 파라미터 문법

### #{param} — 파라미터 바인딩 (안전)

```xml
WHERE id = #{Id}
```

값이 DB 드라이버의 파라미터(`@p0`)로 전달된다. SQL Injection이 원천 차단된다.

- `#{Property}` — POCO의 프로퍼티
- `#{nested.Property}` — 중첩 객체의 프로퍼티
- `#{item}` — foreach 내부에서 현재 요소

### ${param} — 문자열 치환 (위험)

```xml
ORDER BY ${Column}
```

값이 SQL 문자열에 직접 삽입된다. v2.0.0부터 파라미터 타입이 `string`이면 **NV004 빌드 오류**. `SqlIdentifier` 타입만 허용된다.

---

## 완성된 XML 매퍼 예제

```xml
<?xml version="1.0" encoding="utf-8" ?>
<mapper namespace="MyApp.Mappers.IUserMapper">

  <!-- SQL 재사용 조각 -->
  <sql id="userColumns">
    u.id, u.user_name, u.email, u.status, u.created_at
  </sql>

  <!-- ResultMap 정의 -->
  <resultMap id="UserResult" type="User">
    <id     column="id"         property="Id" />
    <result column="user_name"  property="UserName" />
    <result column="email"      property="Email" />
    <result column="status"     property="Status" />
    <result column="created_at" property="CreatedAt" />
  </resultMap>

  <!-- 단일 행 조회 -->
  <select id="GetById" resultMap="UserResult">
    SELECT <include refid="userColumns" />
    FROM users u
    WHERE u.id = #{Id}
  </select>

  <!-- 동적 검색 -->
  <select id="Search" resultMap="UserResult">
    SELECT <include refid="userColumns" />
    FROM users u
    <where>
      <if test="UserName != null">AND u.user_name LIKE #{UserName}</if>
      <if test="Status != null">AND u.status = #{Status}</if>
      <if test="Ids != null">
        AND u.id IN
        <foreach collection="Ids" item="id" open="(" separator="," close=")">
          #{id}
        </foreach>
      </if>
      <if test="StartDate != null">AND u.created_at >= #{StartDate}</if>
    </where>
    ORDER BY
    <choose>
      <when test="SortBy == 'name'">u.user_name</when>
      <when test="SortBy == 'date'">u.created_at DESC</when>
      <otherwise>u.id</otherwise>
    </choose>
    LIMIT #{PageSize} OFFSET #{Offset}
  </select>

  <!-- INSERT -->
  <insert id="Insert">
    INSERT INTO users (user_name, email, status, created_at)
    VALUES (#{UserName}, #{Email}, #{Status}, #{CreatedAt})
  </insert>

  <!-- 동적 UPDATE -->
  <update id="Update">
    UPDATE users
    <set>
      <if test="UserName != null">user_name = #{UserName},</if>
      <if test="Email != null">email = #{Email},</if>
      <if test="Status != null">status = #{Status},</if>
    </set>
    WHERE id = #{Id}
  </update>

  <!-- DELETE -->
  <delete id="Delete">
    DELETE FROM users WHERE id = #{Id}
  </delete>

  <!-- 배치 INSERT -->
  <insert id="InsertBatch">
    INSERT INTO users (user_name, email) VALUES
    <foreach collection="Users" item="u" separator=",">
      (#{u.UserName}, #{u.Email})
    </foreach>
  </insert>

  <!-- 동적 정렬 (SqlIdentifier 필수) -->
  <select id="GetSorted" resultMap="UserResult">
    SELECT <include refid="userColumns" /> FROM users u
    ORDER BY ${Column} ${Direction}
  </select>

</mapper>
```

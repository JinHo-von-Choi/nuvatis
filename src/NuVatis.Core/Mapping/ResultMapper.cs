using System.Collections;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;

namespace NuVatis.Mapping;

/**
 * ResultMap 정의를 기반으로 DbDataReader에서 객체를 매핑하는 런타임 엔진.
 * Association(1:1)과 Collection(1:N) 중첩 매핑을 지원한다.
 *
 * @author 최진호
 * @date   2026-02-24
 */
public sealed class ResultMapper {

    private readonly Dictionary<string, ResultMapDefinition> _resultMaps;
    private readonly ConcurrentDictionary<Type, PropertyInfo[]> _propertyCache = new();

    /// <summary>지정된 ResultMap 정의로 ResultMapper를 초기화한다.</summary>
    /// <param name="resultMaps">ResultMap ID를 키로 하는 ResultMapDefinition 사전.</param>
    public ResultMapper(Dictionary<string, ResultMapDefinition> resultMaps) {
        _resultMaps = resultMaps;
    }

    /// <summary>
    /// DbDataReader의 현재 행을 지정된 resultMapId 정의에 따라 T 인스턴스로 매핑한다.
    /// SG(Source Generator) 경로에서는 정적 생성 코드를 사용하며, 이 메서드는 런타임 폴백 경로이다.
    /// </summary>
    [RequiresUnreferencedCode(
        "런타임 ResultMap 폴백 경로. Source Generator가 생성한 매핑 코드가 있으면 호출되지 않는다.")]
#if NET7_0_OR_GREATER
    [RequiresDynamicCode(
        "Activator.CreateInstance(Type) 호출을 포함한다. Source Generator 경로에서는 호출되지 않는다.")]
#endif
    public T MapRow<T>(DbDataReader reader, string resultMapId) where T : new() {
        if (!_resultMaps.TryGetValue(resultMapId, out var def))
            throw new KeyNotFoundException($"ResultMap '{resultMapId}'을 찾을 수 없습니다.");

        return (T)MapRowInternal(reader, def, null, typeof(T));
    }

    /// <summary>
    /// DbDataReader의 모든 행을 resultMapId 정의에 따라 T 리스트로 매핑한다.
    /// ID 컬럼이 정의된 경우 1:N Collection 그룹핑을 수행한다.
    /// </summary>
    [RequiresUnreferencedCode(
        "런타임 ResultMap 폴백 경로. Source Generator가 생성한 매핑 코드가 있으면 호출되지 않는다.")]
#if NET7_0_OR_GREATER
    [RequiresDynamicCode(
        "Activator.CreateInstance(Type) 호출을 포함한다. Source Generator 경로에서는 호출되지 않는다.")]
#endif
    public IList<T> MapRows<T>(DbDataReader reader, string resultMapId) where T : new() {
        if (!_resultMaps.TryGetValue(resultMapId, out var def))
            throw new KeyNotFoundException($"ResultMap '{resultMapId}'을 찾을 수 없습니다.");

        var results    = new List<T>();
        var idMappings = def.Mappings.Where(m => m.IsId).ToArray();

        if (def.Collections.Count == 0 || idMappings.Length == 0) {
            while (reader.Read()) {
                results.Add(MapRow<T>(reader, resultMapId));
            }
            return results;
        }

        var collections = new List<CollectionResultMap>();
        foreach (var collection in def.Collections) {
            if (collection.ResultMapId is { } id && _resultMaps.TryGetValue(id, out var child)) {
                collections.Add(new CollectionResultMap(collection, child, child.Mappings.Where(m => m.IsId).ToArray()));
            }
        }

        var lookup = new Dictionary<ResultIdentity, (T Item, HashSet<ResultIdentity>?[] ChildKeys)>();
        while (reader.Read()) {
            var id = GetIdKey(reader, idMappings, null, requireAll: idMappings.Length == 1);
            if (id is null) continue;

            if (!lookup.TryGetValue(id, out var root)) {
                root       = (MapRow<T>(reader, resultMapId), new HashSet<ResultIdentity>?[collections.Count]);
                lookup[id] = root;
                results.Add(root.Item);
            }

            for (var index = 0; index < collections.Count; index++) {
                ProcessCollection(reader, collections[index], root.Item!, ref root.ChildKeys[index]);
            }
        }

        return results;
    }

#pragma warning disable IL2070, IL2067 // 호출자(MapRow<T>)가 RequiresUnreferencedCode 보장
    private object MapRowInternal(
        DbDataReader reader,
        ResultMapDefinition def,
        string? columnPrefix,
        Type targetType) {

        var instance = Activator.CreateInstance(targetType)!;
        var props    = _propertyCache.GetOrAdd(targetType,
            t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance));

        foreach (var mapping in def.Mappings) {
            var colName = (columnPrefix ?? "") + mapping.Column;
            if (FindOrdinal(reader, colName) is int ordinal && !reader.IsDBNull(ordinal)) {
                var val  = reader.GetValue(ordinal);
                var prop = props.FirstOrDefault(p => p.Name == mapping.Property);
                if (prop is { CanWrite: true }) {
                    prop.SetValue(instance, ConvertValue(val, prop.PropertyType));
                }
            }
        }

        foreach (var assoc in def.Associations) {
            if (string.IsNullOrEmpty(assoc.ResultMapId)
                || !_resultMaps.TryGetValue(assoc.ResultMapId, out var assocDef))
                continue;

            var prop = props.FirstOrDefault(p => p.Name == assoc.Property);
            if (prop is { CanWrite: true }) {
                var nestedPrefix = (columnPrefix ?? "") + (assoc.ColumnPrefix ?? "");
                var nestedObj    = MapRowInternal(reader, assocDef, nestedPrefix, prop.PropertyType);
                prop.SetValue(instance, nestedObj);
            }
        }

        return instance;
    }
#pragma warning restore IL2070, IL2067

#pragma warning disable IL2070, IL2067, IL3050 // 호출자(MapRow<T>)가 RequiresUnreferencedCode/RequiresDynamicCode 보장
    private void ProcessCollection(
        DbDataReader reader,
        CollectionResultMap collectionMap,
        object root,
        ref HashSet<ResultIdentity>? seen) {

        var (mapping, def, idMappings) = collectionMap;
        if (idMappings.Length > 0) {
            var id = GetIdKey(reader, idMappings, mapping.ColumnPrefix, requireAll: true);
            if (id is null || !(seen ??= new()).Add(id)) return;
        } else if (!def.Mappings.Any(m => GetColumnValue(reader, m, mapping.ColumnPrefix) is not (null or DBNull))) {
            return;
        }

        var rootProps  = _propertyCache.GetOrAdd(root.GetType(),
            t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance));
        var prop       = rootProps.FirstOrDefault(p => p.Name == mapping.Property);
        if (prop is null) return;

        var collection = (IList?)prop.GetValue(root);
        if (collection is null) {
            var itemType = prop.PropertyType.IsGenericType
                ? prop.PropertyType.GetGenericArguments()[0]
                : typeof(object);
            collection = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(itemType))!;
            prop.SetValue(root, collection);
        }

        var itemTypeInColl = collection.GetType().GetGenericArguments()[0];
        var child          = MapRowInternal(reader, def, mapping.ColumnPrefix, itemTypeInColl);
        collection.Add(child);
    }
#pragma warning restore IL2070, IL2067

    private static readonly object MissingIdColumn = new();

    private static ResultIdentity? GetIdKey(
        DbDataReader reader, ResultMapping[] idMappings, string? prefix, bool requireAll) {
        var parts = new object[idMappings.Length];
        for (var index = 0; index < idMappings.Length; index++) {
            var value = GetColumnValue(reader, idMappings[index], prefix);
            if (requireAll && value is (null or DBNull)) return null;
            parts[index] = value is byte[] bytes ? bytes.ToArray() : value ?? MissingIdColumn;
        }
        return new ResultIdentity(parts);
    }

    private static object? GetColumnValue(DbDataReader reader, ResultMapping mapping, string? prefix) {
        if (FindOrdinal(reader, prefix + mapping.Column) is not int ordinal) return null;
        return reader.IsDBNull(ordinal) ? DBNull.Value : reader.GetValue(ordinal);
    }

    private static int? FindOrdinal(DbDataReader reader, string columnName) {
        try { return reader.GetOrdinal(columnName); }
        catch (Exception error) when (error is IndexOutOfRangeException or ArgumentOutOfRangeException) { return null; }
    }

    private sealed record CollectionResultMap(CollectionMapping Mapping, ResultMapDefinition Definition, ResultMapping[] IdMappings);

    private sealed class ResultIdentity(object[] parts) : IEquatable<ResultIdentity> {
        private readonly object[] _parts = parts;

        public bool Equals(ResultIdentity? other) =>
            other is not null && StructuralComparisons.StructuralEqualityComparer.Equals(_parts, other._parts);

        public override bool Equals(object? obj) => Equals(obj as ResultIdentity);
        public override int GetHashCode() => StructuralComparisons.StructuralEqualityComparer.GetHashCode(_parts);
    }

    private static object? ConvertValue(object val, Type targetType) {
        if (val is null or DBNull) return null;
        var t = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (t.IsEnum) return Enum.ToObject(t, val);
        return Convert.ChangeType(val, t, CultureInfo.InvariantCulture);
    }
}

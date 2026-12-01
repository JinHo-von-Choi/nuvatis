using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NuVatis.Binding;

namespace NuVatis.Cache;

/**
 * 캐시 키 생성 유틸리티.
 * statementId + 파라미터를 조합하여 고유한 캐시 키를 생성한다.
 *
 * JsonSerializer.Serialize(object) 대신 결정적(deterministic) 문자열 빌더를 사용하므로
 * AOT/trim 환경에서 IL2026 경고가 발생하지 않는다.
 *
 * @author 최진호
 * @date   2026-03-12
 */
public static class CacheKey {
    /**
     * statementId와 파라미터 객체로부터 캐시 키를 생성한다.
     * 파라미터가 null이면 statementId만 키가 된다.
     *
     * @param statementId SQL 구문 ID (namespace.id)
     * @param parameter   바인딩 파라미터 (nullable)
     * @returns 캐시 키 문자열
     */
    public static string Generate(string statementId, object? parameter) {
        if (parameter is null) {
            return statementId;
        }

        var raw       = BuildDeterministicString(parameter);
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        var hash      = Convert.ToHexString(hashBytes)[..16];

        return $"{statementId}:{hash}";
    }

    internal static string? ForCommand(string statementId, string provider, string sql,
        Type resultType, bool list, IReadOnlyList<DbParameter> parameters) {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        WriteString(writer, statementId);
        WriteString(writer, provider);
        WriteString(writer, sql);
        WriteString(writer, resultType.AssemblyQualifiedName ?? resultType.Name);
        writer.Write(list);
        writer.Write(parameters.Count);
        foreach (var parameter in parameters) {
            if (parameter is not ParameterBinder.GenericDbParameter || parameter.Direction != ParameterDirection.Input) {
                return null;
            }

            WriteString(writer, parameter.ParameterName);
            writer.Write((int)parameter.DbType);
            writer.Write(parameter.Size);
            writer.Write(parameter.Precision);
            writer.Write(parameter.Scale);
            if (!WriteValue(writer, parameter.Value)) return null;
        }
        return $"v2:{Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)))}";
    }

    internal static bool IsImmutableResult(Type resultType) {
        var type = Nullable.GetUnderlyingType(resultType) ?? resultType;
        return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal)
            || type == typeof(Guid) || type == typeof(DateTime) || type == typeof(DateTimeOffset)
            || type == typeof(TimeSpan) || type == typeof(DateOnly) || type == typeof(TimeOnly);
    }

    private static bool WriteValue(BinaryWriter writer, object? value) {
        if (value is null or DBNull) {
            writer.Write(false);
            return true;
        }

        var type = value.GetType();
        writer.Write(true);
        WriteString(writer, type.AssemblyQualifiedName ?? type.Name);
        if (type.IsEnum) value = Convert.ChangeType(value, Enum.GetUnderlyingType(type), CultureInfo.InvariantCulture);

        switch (value) {
            case string text: WriteString(writer, text); break;
            case bool boolean: writer.Write(boolean); break;
            case char character: writer.Write((ushort)character); break;
            case byte number: writer.Write(number); break;
            case sbyte number: writer.Write(number); break;
            case short number: writer.Write(number); break;
            case ushort number: writer.Write(number); break;
            case int number: writer.Write(number); break;
            case uint number: writer.Write(number); break;
            case long number: writer.Write(number); break;
            case ulong number: writer.Write(number); break;
            case float number: writer.Write(number); break;
            case double number: writer.Write(number); break;
            case decimal number: writer.Write(number); break;
            case DateTime date: writer.Write(date.ToBinary()); break;
            case DateTimeOffset date:
                writer.Write(date.Ticks);
                writer.Write(date.Offset.Ticks);
                break;
            case TimeSpan time: writer.Write(time.Ticks); break;
            case DateOnly date: writer.Write(date.DayNumber); break;
            case TimeOnly time: writer.Write(time.Ticks); break;
            case Guid id: writer.Write(id.ToByteArray()); break;
            case byte[] bytes:
                writer.Write(bytes.Length);
                writer.Write(bytes);
                break;
            default: return false;
        }
        return true;
    }

    private static void WriteString(BinaryWriter writer, string value) {
        writer.Write(value.Length);
        foreach (var character in value) writer.Write((ushort)character);
    }

#pragma warning disable IL2026 // PropertyReflectionCache.GetOrBuild은 캐시 키 생성 전용 런타임 경로
    private static string BuildDeterministicString(object parameter) {
        if (parameter is string s)
            return s;

        if (parameter.GetType().IsPrimitive || parameter is decimal || parameter is Enum)
            return parameter.ToString()!;

        if (parameter is System.Collections.IDictionary dict) {
            var sb = new StringBuilder();
            foreach (System.Collections.DictionaryEntry kv in dict)
                sb.Append(kv.Key).Append('=').Append(kv.Value ?? "null").Append(';');
            return sb.ToString();
        }

        if (parameter is System.Collections.IEnumerable seq)
            return string.Join(",", seq.Cast<object?>().Select(o => o?.ToString() ?? "null"));

        var props   = NuVatis.Internal.PropertyReflectionCache.GetOrBuild(
            parameter.GetType(), normalizeUnderscore: false);
        var ordered = props.OrderBy(kv => kv.Key, StringComparer.Ordinal);
        var builder = new StringBuilder();
        foreach (var kv in ordered)
            builder.Append(kv.Key).Append('=').Append(kv.Value.GetValue(parameter) ?? "null").Append(';');
        return builder.ToString();
    }
#pragma warning restore IL2026
}

#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using NuVatis.Generators.Analysis;
using NuVatis.Generators.Models;

namespace NuVatis.Generators.Emitters;

/**
 * NuVatisMapperRegistry 클래스 소스 코드를 생성한다.
 * SG가 발견한 모든 Mapper를 DI 비의존적 방식으로 등록하고,
 * Attribute SQL 기반 MappedStatement와 XML 매퍼 기반 MappedStatement도 등록하는 코드.
 *
 * @author 최진호
 * @date   2026-02-24
 * @modified 2026-03-06 RegisterXmlStatements 생성 추가 (foreach 중첩 프로퍼티 수정)
 */
public static class RegistryEmitter {

    public static string Emit(
        ImmutableArray<MapperInterfaceInfo> interfaces,
        ImmutableArray<ParsedMapper> xmlMappers = default,
        System.Collections.Generic.Dictionary<string, string>? typeToMethod = null) {
        return Emit(interfaces, xmlMappers, typeToMethod, null);
    }

    /**
     * 파라미터 정적 타입이 해석되는 statement에 대해 직접 접근 방출을 켠 내부 오버로드.
     * Compilation은 TypedPropertyAccessResolver 심볼 조회에만 쓰인다.
     */
    internal static string Emit(
        ImmutableArray<MapperInterfaceInfo> interfaces,
        ImmutableArray<ParsedMapper> xmlMappers,
        System.Collections.Generic.Dictionary<string, string>? typeToMethod,
        Microsoft.CodeAnalysis.Compilation? compilation) {

        var sb = new StringBuilder(4096);

        sb.AppendLine("#nullable enable annotations");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using NuVatis.Session;");
        sb.AppendLine("using NuVatis.Statement;");
        sb.AppendLine();
        sb.AppendLine("namespace NuVatis");
        sb.AppendLine("{");
        sb.AppendLine("    [System.CodeDom.Compiler.GeneratedCode(\"NuVatis.Generators\", \"1.0.0\")]");
        sb.AppendLine("    public static class NuVatisMapperRegistry");
        sb.AppendLine("    {");

        EmitRegisterAll(sb, interfaces);
        sb.AppendLine();
        EmitRegisterStatements(sb, interfaces, typeToMethod);

        if (!xmlMappers.IsDefaultOrEmpty) {
            sb.AppendLine();
            EmitRegisterXmlStatements(sb, xmlMappers, typeToMethod, interfaces, compilation);
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");

        return sb.ToString();
    }

    private static void EmitRegisterAll(StringBuilder sb, ImmutableArray<MapperInterfaceInfo> interfaces) {
        sb.AppendLine("        public static void RegisterAll(");
        sb.AppendLine("            ISqlSessionFactory factory,");
        sb.AppendLine("            Action<Type, Func<ISqlSession, object>> register)");
        sb.AppendLine("        {");

        foreach (var info in interfaces) {
            var implName     = GetImplementationName(info.Name);
            var fullImplName = $"{info.Namespace}.{implName}";
            sb.AppendLine($"            register(typeof({info.FullyQualifiedName}), session => new {fullImplName}(session));");
        }

        sb.AppendLine("        }");
    }

    /**
     * Attribute SQL ([Select], [Insert] 등)이 있는 메서드를
     * MappedStatement으로 등록하는 코드 생성.
     */
    private static void EmitRegisterStatements(
        StringBuilder sb,
        ImmutableArray<MapperInterfaceInfo> interfaces,
        System.Collections.Generic.Dictionary<string, string>? typeToMethod) {

        var attrMethods = interfaces
            .SelectMany(i => i.Methods
                .Where(m => m.SqlAttributeValue is not null)
                .Select(m => (Interface: i, Method: m)))
            .ToList();

        sb.AppendLine("        public static void RegisterAttributeStatements(");
        sb.AppendLine("            Dictionary<string, MappedStatement> statements)");
        sb.AppendLine("        {");

        foreach (var (iface, method) in attrMethods) {
            var fullId   = $"{iface.FullyQualifiedName}.{method.Name}";
            var stmtType = method.SqlAttributeType ?? "Select";
            var escaped  = method.SqlAttributeValue!.Replace("\"", "\"\"");

            var resultTypeFqn = method.ElementType ?? method.UnwrappedReturnType;
            var hasRowMapper  = typeToMethod is not null
                                && resultTypeFqn is not null
                                && method.ResultMapAttributeValue is null
                                && typeToMethod.TryGetValue(resultTypeFqn, out _);

            sb.AppendLine($"            statements[\"{fullId}\"] = new MappedStatement");
            sb.AppendLine("            {");
            sb.AppendLine($"                Id        = \"{method.Name}\",");
            sb.AppendLine($"                Namespace = \"{iface.FullyQualifiedName}\",");
            sb.AppendLine($"                Type      = StatementType.{stmtType},");

            if (hasRowMapper && typeToMethod!.TryGetValue(resultTypeFqn!, out var mapperMethod)) {
                sb.AppendLine($"                SqlSource = @\"{escaped}\",");
                sb.AppendLine($"                RowMapper = reader => global::NuVatis.NuVatisTypeMappers.{mapperMethod}(reader)");
            } else {
                sb.AppendLine($"                SqlSource = @\"{escaped}\"");
            }

            sb.AppendLine("            };");
        }

        sb.AppendLine("        }");
    }

    /**
     * XML 매퍼의 모든 statement를 MappedStatement로 등록하는 코드 생성.
     *
     * 정적 SQL (동적 태그 없음): SqlSource에 평탄화된 SQL 문자열 직접 삽입
     * 동적 SQL (foreach, if, where 등 포함): DynamicSqlBuilder 람다 생성
     */
    /**
     * XML statement에 대응하는 매퍼 메서드의 데이터 파라미터 타입 FQN을 찾는다.
     * ProxyEmitter.FindDataParam과 같은 규칙(CancellationToken 제외)을 쓴다.
     */
    private static string? FindDataParamType(
        ImmutableArray<MapperInterfaceInfo> interfaces,
        string mapperNamespace,
        string statementId) {

        foreach (var iface in interfaces) {
            if (!string.Equals(iface.FullyQualifiedName, mapperNamespace, StringComparison.Ordinal)) continue;

            var method = iface.Methods.FirstOrDefault(m => m.Name == statementId);
            if (method is null) continue;

            return method.Parameters.FirstOrDefault(p => !p.IsCancellationToken)?.Type;
        }
        return null;
    }

    private static void EmitRegisterXmlStatements(
        StringBuilder sb,
        ImmutableArray<ParsedMapper> xmlMappers,
        System.Collections.Generic.Dictionary<string, string>? typeToMethod,
        ImmutableArray<MapperInterfaceInfo> interfaces,
        Microsoft.CodeAnalysis.Compilation? compilation) {

        sb.AppendLine("        public static void RegisterXmlStatements(");
        sb.AppendLine("            Dictionary<string, MappedStatement> statements)");
        sb.AppendLine("        {");

        var builderIndex = 0;
        foreach (var mapper in xmlMappers) {
            foreach (var stmt in mapper.Statements) {
                var fullId    = $"{mapper.Namespace}.{stmt.Id}";
                var stmtType  = CapitalizeFirst(stmt.StatementType);
                string? builder = null;
                if (DynamicSqlEmitter.HasDynamicNodes(stmt.RootNode)) {
                    builder = $"__buildSql{builderIndex++}_";
                    var typedAccess = TypedPropertyAccessResolver.Resolve(
                        compilation, FindDataParamType(interfaces, mapper.Namespace, stmt.Id), stmt.RootNode);
                    var lambda = ParameterEmitter.EmitDynamicBuilderLambda(stmt.RootNode, "@", typedAccess, useProviderPrefix: true);
                    sb.AppendLine($"            var {builder} = {lambda};");
                }

                sb.AppendLine($"            statements[\"{EscapeString(fullId)}\"] = new MappedStatement");
                sb.AppendLine("            {");
                sb.AppendLine($"                Id        = \"{EscapeString(stmt.Id)}\",");
                sb.AppendLine($"                Namespace = \"{EscapeString(mapper.Namespace)}\",");
                sb.AppendLine($"                Type      = StatementType.{stmtType},");

                if (stmt.ResultMapId is not null) {
                    sb.AppendLine($"                ResultMapId = \"{EscapeString(stmt.ResultMapId)}\",");
                }
                if (stmt.Timeout.HasValue) {
                    sb.AppendLine($"                CommandTimeout = {stmt.Timeout.Value},");
                }
                if (stmt.SelectKey is not null) {
                    var order = stmt.SelectKey.Order == "Before"
                        ? "NuVatis.Statement.SelectKeyOrder.Before"
                        : "NuVatis.Statement.SelectKeyOrder.After";
                    sb.AppendLine($"                SelectKey = new NuVatis.Statement.SelectKeyConfig");
                    sb.AppendLine("                {");
                    sb.AppendLine($"                    KeyProperty = \"{EscapeString(stmt.SelectKey.KeyProperty)}\",");
                    sb.AppendLine($"                    Sql         = @\"{stmt.SelectKey.Sql.Replace("\"", "\"\"")}\",");
                    sb.AppendLine($"                    Order       = {order},");
                    if (stmt.SelectKey.ResultType is not null) {
                        sb.AppendLine($"                    ResultType  = \"{EscapeString(stmt.SelectKey.ResultType)}\",");
                    }
                    sb.AppendLine("                },");
                }

                if (builder is not null) {
                    sb.AppendLine("                SqlSource = \"\",");
                    sb.AppendLine($"                DynamicSqlBuilder = parameter => {builder}(parameter, \"@\"),");
                    sb.AppendLine($"                ProviderDynamicSqlBuilder = {builder},");
                } else {
                    var sqlSource = FlattenToSqlSource(stmt.RootNode).Replace("\"", "\"\"");
                    sb.AppendLine($"                SqlSource = @\"{sqlSource}\",");
                }

                if (stmt.ResultType is not null
                    && stmt.ResultMapId is null
                    && typeToMethod is not null
                    && typeToMethod.TryGetValue(stmt.ResultType, out var xmlMapperMethod)) {
                    sb.AppendLine($"                RowMapper = reader => global::NuVatis.NuVatisTypeMappers.{xmlMapperMethod}(reader),");
                }

                sb.AppendLine("            };");
            }
        }

        sb.AppendLine("        }");
    }

    /**
     * ParsedSqlNode 트리에서 정적 SQL 소스 문자열을 재구성한다.
     * #{...} 파라미터와 텍스트 노드만 처리한다 (동적 노드는 포함하지 않는다).
     */
    private static string FlattenToSqlSource(ParsedSqlNode node) {
        var sb = new StringBuilder(256);
        FlattenNode(sb, node);
        return sb.ToString().Trim();
    }

    private static void FlattenNode(StringBuilder sb, ParsedSqlNode node) {
        switch (node) {
            case TextNode t:
                sb.Append(t.Text);
                break;
            case ParameterNode p:
                sb.Append(p.IsStringSubstitution ? "${" : "#{");
                sb.Append(p.Name);
                sb.Append('}');
                break;
            case MixedNode m:
                foreach (var child in m.Children) {
                    FlattenNode(sb, child);
                }
                break;
        }
    }

    private static string CapitalizeFirst(string s) {
        if (string.IsNullOrEmpty(s)) return s;
        return char.ToUpperInvariant(s[0]) + s.Substring(1).ToLowerInvariant();
    }

    private static string EscapeString(string s) {
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }

    private static string GetImplementationName(string interfaceName) {
        return interfaceName.StartsWith("I") && interfaceName.Length > 1 && char.IsUpper(interfaceName[1])
            ? interfaceName.Substring(1) + "Impl"
            : interfaceName + "Impl";
    }
}

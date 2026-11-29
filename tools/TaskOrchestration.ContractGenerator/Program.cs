using System.Reflection;
using System.Text;
using System.Text.Json;
using TaskOrchestration.Core.Contracts;

var output = args.FirstOrDefault(x => x != "--check") ?? "web/src/api/contracts.generated.ts";
var nullability = new NullabilityInfoContext();
var types = typeof(HealthResponse).Assembly.GetExportedTypes()
    .Where(x => x.Namespace == typeof(HealthResponse).Namespace && !x.IsAbstract)
    .OrderBy(x => x.Name, StringComparer.Ordinal);
var text = new StringBuilder("// Generated from TaskOrchestration.Core.Contracts. Do not edit manually.\n\n");
foreach (var type in types)
{
    var name = type.Name.Split('`')[0];
    if (type.IsEnum)
    {
        text.Append("export type ").Append(name).Append(" = ").AppendJoin(" | ", Enum.GetNames(type).Select(x => $"'{x}'")).Append("\n\n");
        continue;
    }
    text.Append("export interface ").Append(name);
    if (type.IsGenericTypeDefinition) text.Append('<').AppendJoin(", ", type.GetGenericArguments().Select(x => x.Name)).Append('>');
    text.Append(" {\n");
    foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
    {
        text.Append("  ").Append(JsonNamingPolicy.CamelCase.ConvertName(property.Name)).Append(": ")
            .Append(ToType(property.PropertyType, nullability.Create(property))).Append('\n');
    }
    text.Append("}\n\n");
}
var content = text.ToString().TrimEnd() + "\n";
if (args.Contains("--check"))
{
    if (!File.Exists(output) || File.ReadAllText(output).Replace("\r\n", "\n") != content)
    { Console.Error.WriteLine("Generated TypeScript contracts are stale. Run the contract generator."); return 1; }
    Console.WriteLine("TypeScript contracts match Core.");
}
else
{
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
    File.WriteAllText(output, content, new UTF8Encoding(false));
    Console.WriteLine($"Generated {output}.");
}
return 0;

string ToType(Type type, NullabilityInfo? nullable = null)
{
    if (Nullable.GetUnderlyingType(type) is { } valueType) return ToType(valueType) + " | null";
    string value;
    if (type == typeof(string) || type == typeof(Guid) || type == typeof(DateTimeOffset)) value = "string";
    else if (type == typeof(bool)) value = "boolean";
    else if (type.IsPrimitive || type == typeof(decimal)) value = "number";
    else if (type == typeof(JsonElement)) value = "unknown";
    else if (type.IsArray) value = $"Array<{ToType(type.GetElementType()!, nullable?.ElementType)}>";
    else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>)) value = $"Record<string, {ToType(type.GetGenericArguments()[1], nullable?.GenericTypeArguments[1])}>";
    else if (type.IsGenericType) value = $"{type.Name.Split('`')[0]}<{string.Join(", ", type.GetGenericArguments().Select(x => ToType(x)))}>";
    else value = type.Name;
    return value + (!type.IsValueType && nullable?.ReadState == NullabilityState.Nullable ? " | null" : "");
}

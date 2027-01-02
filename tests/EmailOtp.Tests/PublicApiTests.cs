using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using EmailOtp.EntityFramework;

namespace EmailOtp.Tests;

/// <summary>
/// Lists the public API of both packages and compares it with the files under <c>PublicApi/</c>.
/// <c>dotnet pack</c> already fails on a breaking change; this list also shows additions, so every change to the
/// public surface is visible in review. After an intended change, re-record with EMAILOTP_RECORD_PUBLIC_API=1 and
/// review the diff. The list does not show nullability or attributes.
/// </summary>
public class PublicApiTests
{
    [Theory]
    [InlineData("EmailOtp.Core")]
    [InlineData("EmailOtp.EntityFramework")]
    public void Public_api_matches_the_recorded_list(string assemblyName)
    {
        var assembly = assemblyName == "EmailOtp.Core"
            ? typeof(EmailOtpOptions).Assembly
            : typeof(ModelBuilderExtensions).Assembly;
        var actual = Describe(assembly);
        var fileName = assemblyName + ".txt";

        if (Environment.GetEnvironmentVariable("EMAILOTP_RECORD_PUBLIC_API") == "1")
        {
            File.WriteAllText(Path.Combine(SourceFolder(), fileName), actual);
            return;
        }

        var path = Path.Combine(AppContext.BaseDirectory, "PublicApi", fileName);
        Assert.True(File.Exists(path), $"{path} is missing; record it with EMAILOTP_RECORD_PUBLIC_API=1.");
        var expected = File.ReadAllText(path).ReplaceLineEndings("\n");
        Assert.Equal(expected, actual);
    }

    // The test project folder, set at build time. [CallerFilePath] is not used: a deterministic build
    // (ContinuousIntegrationBuild) maps source paths to /_/.
    private static string SourceFolder()
        => typeof(PublicApiTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "PublicApiSourceFolder").Value!;

    private const BindingFlags Declared =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.DeclaredOnly;

    internal static string Describe(Assembly assembly)
    {
        var lines = new List<string>();
        foreach (var type in assembly.GetTypes().Where(IsVisible).OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            lines.Add(TypeLine(type));
            var members = new List<string>();
            foreach (var member in type.GetMembers(Declared))
            {
                var line = MemberLine(member);
                if (line is not null)
                    members.Add("  " + line);
            }
            members.Sort(StringComparer.Ordinal);
            lines.AddRange(members);
        }
        return string.Join("\n", lines) + "\n";
    }

    private static bool IsVisible(Type type)
        => type.IsPublic || (type.IsNestedPublic || type.IsNestedFamily || type.IsNestedFamORAssem)
            && type.DeclaringType is { } outer && IsVisible(outer);

    private static bool IsVisible(MethodBase? method)
        => method is not null && (method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly);

    private static string TypeLine(Type type)
    {
        var kind = type.IsInterface ? "interface"
            : type.IsEnum ? "enum"
            : type.IsValueType ? "struct"
            : typeof(Delegate).IsAssignableFrom(type) ? "delegate"
            : type.IsAbstract && type.IsSealed ? "static class"
            : type.IsAbstract ? "abstract class"
            : type.IsSealed ? "sealed class"
            : "class";
        var bases = new List<string>();
        if (type.BaseType is { } b && b != typeof(object) && b != typeof(ValueType) && b != typeof(Enum)
            && b != typeof(MulticastDelegate))
            bases.Add(Name(b));
        bases.AddRange(type.GetInterfaces().Select(Name).Order(StringComparer.Ordinal));
        return $"{kind} {Name(type)}" + (bases.Count > 0 ? " : " + string.Join(", ", bases) : "")
            + (type.IsGenericTypeDefinition ? Constraints(type.GetGenericArguments()) : "");
    }

    private static string? MemberLine(MemberInfo member)
    {
        switch (member)
        {
            case ConstructorInfo c when IsVisible(c):
                return $"{Access(c)}{(c.IsStatic ? "static " : "")}.ctor({Parameters(c)})";
            // Property and event accessors are listed with their property or event; operators are special names too
            // but are listed like methods.
            case MethodInfo m when IsVisible(m) && (!m.IsSpecialName || m.Name.StartsWith("op_", StringComparison.Ordinal)):
                var extension = m.IsDefined(typeof(ExtensionAttribute)) ? "this " : "";
                return $"{Access(m)}{Modifiers(m)}{Name(m.ReturnType)} {m.Name}{Generic(m)}({extension}{Parameters(m)}){Constraints(m)}";
            case PropertyInfo p:
                var get = p.GetMethod is { } g && IsVisible(g) ? "get; " : "";
                var set = p.SetMethod is { } s && IsVisible(s)
                    ? (s.ReturnParameter.GetRequiredCustomModifiers().Any(t => t.Name == "IsExternalInit") ? "init; " : "set; ")
                    : "";
                if (get.Length + set.Length == 0)
                    return null;
                var accessor = IsVisible(p.GetMethod) ? p.GetMethod! : p.SetMethod!;
                var index = p.GetIndexParameters();
                var name = index.Length > 0 ? $"this[{string.Join(", ", index.Select(Parameter))}]" : p.Name;
                return $"{Access(accessor)}{Modifiers(accessor)}{Name(p.PropertyType)} {name} {{ {get}{set}}}";
            case EventInfo e when IsVisible(e.AddMethod):
                return $"{Access(e.AddMethod!)}{Modifiers(e.AddMethod!)}event {Name(e.EventHandlerType!)} {e.Name}";
            case FieldInfo f when (f.IsPublic || f.IsFamily || f.IsFamilyOrAssembly) && !f.IsSpecialName:
                var value = f.IsLiteral ? $" = {f.GetRawConstantValue()}" : "";
                var modifiers = f.IsLiteral ? "const " : (f.IsStatic ? "static " : "") + (f.IsInitOnly ? "readonly " : "");
                return $"{(f.IsPublic ? "public " : "protected ")}{modifiers}{Name(f.FieldType)} {f.Name}{value}";
            default:
                return null;
        }
    }

    private static string Access(MethodBase m) => m.IsPublic ? "public " : "protected ";

    private static string Modifiers(MethodInfo m)
    {
        if (m.IsStatic)
            return m.IsAbstract ? "static abstract " : m.IsVirtual ? "static virtual " : "static ";
        if (m.DeclaringType!.IsInterface)
            return m.IsAbstract ? "" : "default ";
        if (m.IsAbstract)
            return "abstract ";
        if (m.IsVirtual && !m.IsFinal)
            return m.GetBaseDefinition() == m ? "virtual " : "override ";
        if (m.IsVirtual && m.GetBaseDefinition() != m)
            return "sealed override ";
        return "";
    }

    private static string Generic(MethodInfo m)
        => m.IsGenericMethodDefinition ? "<" + string.Join(", ", m.GetGenericArguments().Select(a => a.Name)) + ">" : "";

    private static string Constraints(MethodInfo m)
        => m.IsGenericMethodDefinition ? Constraints(m.GetGenericArguments()) : "";

    private static string Constraints(Type[] arguments)
    {
        var text = new StringBuilder();
        foreach (var argument in arguments)
        {
            var parts = new List<string>();
            var flags = argument.GenericParameterAttributes;
            if (flags.HasFlag(GenericParameterAttributes.ReferenceTypeConstraint))
                parts.Add("class");
            if (flags.HasFlag(GenericParameterAttributes.NotNullableValueTypeConstraint))
                parts.Add("struct");
            parts.AddRange(argument.GetGenericParameterConstraints()
                .Where(c => c != typeof(ValueType)).Select(Name).Order(StringComparer.Ordinal));
            if (flags.HasFlag(GenericParameterAttributes.DefaultConstructorConstraint)
                && !flags.HasFlag(GenericParameterAttributes.NotNullableValueTypeConstraint))
                parts.Add("new()");
            if (parts.Count > 0)
                text.Append($" where {argument.Name} : {string.Join(", ", parts)}");
        }
        return text.ToString();
    }

    private static string Parameters(MethodBase m) => string.Join(", ", m.GetParameters().Select(Parameter));

    private static string Parameter(ParameterInfo p)
    {
        var prefix = p.IsOut ? "out " : p.ParameterType.IsByRef ? (p.IsIn ? "in " : "ref ") : "";
        if (p.IsDefined(typeof(ParamArrayAttribute)))
            prefix += "params ";
        var type = p.ParameterType.IsByRef ? p.ParameterType.GetElementType()! : p.ParameterType;
        var value = p.HasDefaultValue ? " = " + (p.DefaultValue switch
        {
            null => "null",
            string s => $"\"{s}\"",
            bool b => b ? "true" : "false",
            var v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture),
        }) : "";
        return $"{prefix}{Name(type)} {p.Name}{value}";
    }

    private static string Name(Type type)
    {
        if (type.IsGenericParameter)
            return type.Name;
        if (type.IsArray)
            return Name(type.GetElementType()!) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
        if (type.IsPointer)
            return Name(type.GetElementType()!) + "*";
        var name = type.IsNested ? Name(type.DeclaringType!) + "." + type.Name : type.Namespace + "." + type.Name;
        if (!type.IsGenericType)
            return name;
        var tick = name.IndexOf('`');
        var bare = tick < 0 ? name : name[..tick];
        var args = type.IsGenericTypeDefinition
            ? type.GetGenericArguments().Select(a => a.Name)
            : type.GetGenericArguments().Select(Name);
        return $"{bare}<{string.Join(", ", args)}>";
    }
}

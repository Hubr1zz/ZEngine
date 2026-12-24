using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ZEngine.Analyzers;

/// <summary>
/// Reads a <c>[State]</c> type (docs/模拟状态与回放格式.md 2.1 节) once for both users: <see cref="StateGenerator"/> takes
/// the generated code, <see cref="StateAnalyzer"/> the problems. Code is only complete when there are no problems.
/// </summary>
internal static class StateModel
{
    public const string StateAttribute = "ZEngine.Core.StateAttribute";
    public const string StateFieldAttribute = "ZEngine.Core.StateFieldAttribute";
    public const string StateByHandAttribute = "ZEngine.Core.StateByHandAttribute";
    public const string NotStateAttribute = "ZEngine.Core.NotStateAttribute";
    public const string WorldModule = "ZEngine.Simulation.IWorldModule";

    private const string Text = "global::ZEngine.Core.StateText";
    private const string Reader = "global::ZEngine.Core.ParamReader";
    private const string Interface = "global::ZEngine.Core.IStateText";
    private const string Writer = "global::ZEngine.Core.ParamWriter";

    private enum Kind
    {
        Bool,
        Integer,
        UInt64,
        Float,
        String,
        Vector,
        Enum,
        Parsed,
        Nested,
    }

    private enum Collection
    {
        None,
        Array,
        List,
        ImmutableArray,
    }

    /// <summary>What one value (a member, or an element of a collection member) is in text.</summary>
    private sealed class Value(Kind kind, ITypeSymbol type)
    {
        public Kind Kind { get; } = kind;

        public ITypeSymbol Type { get; } = type;

        public string TypeName { get; } = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }

    private sealed class Member(string name, string? key, Value value, Collection collection)
    {
        public string Name { get; } = name;

        /// <summary>Null for a nested state type written under the prefix of this one.</summary>
        public string? Key { get; } = key;

        public Value Value { get; } = value;

        public Collection Collection { get; } = collection;

        public string CountKey { get; set; } = "";

        public string? Length { get; set; }

        public int MaxCount { get; set; }

        public string? When { get; set; }

        public bool IsInit { get; set; }

        public bool IsNullable { get; set; }
    }

    public static bool Has(ISymbol symbol, string attribute) => symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == attribute);

    /// <summary>The instance fields of <paramref name="type"/> that hold data: those written in source and the ones behind auto-properties.</summary>
    public static IEnumerable<IFieldSymbol> DataFields(INamedTypeSymbol type) => type.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic && !f.IsConst);

    /// <summary>Generated members of the state type, or null when it has problems or no <c>[StateField]</c>.</summary>
    public static GeneratedState? Read(INamedTypeSymbol type, Action<Diagnostic>? report, CancellationToken cancellation)
    {
        var valid = true;
        void Problem(DiagnosticDescriptor rule, Location? location, params object[] arguments)
        {
            valid = false;
            report?.Invoke(Diagnostic.Create(rule, location, arguments));
        }

        var typeLocation = type.Locations.FirstOrDefault();
        var declarations = type.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax(cancellation)).OfType<TypeDeclarationSyntax>().ToArray();
        var hasBase = type.TypeKind == TypeKind.Class && type.BaseType?.SpecialType != SpecialType.System_Object;
        var capturesParameters = !type.IsRecord && declarations.Any(declaration => declaration.ParameterList != null);
        // Without a [StateField] there is nothing to generate, only fields to classify: that works for a generic type too.
        var isGenericForm = IsGeneric(type) && DataFields(type).Any(field => Has(field.AssociatedSymbol ?? field, StateFieldAttribute));
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || type.IsStatic || type.IsRefLikeType || isGenericForm || hasBase || capturesParameters)
            Problem(StateAnalyzer.TypeRule, typeLocation, type.Name, "it must be a class or struct without a base class, without type parameters when it has a [StateField] and, unless it is a record, without a primary constructor");

        var members = new List<Member>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in DataFields(type).OrderBy(f => Position(f).Path, StringComparer.Ordinal).ThenBy(f => Position(f).Start))
        {
            cancellation.ThrowIfCancellationRequested();
            var owner = field.AssociatedSymbol ?? field;
            var location = owner.Locations.FirstOrDefault();
            var attributes = owner.GetAttributes().Concat(SymbolEqualityComparer.Default.Equals(owner, field) ? [] : field.GetAttributes()).ToArray();
            var stateFields = attributes.Where(a => a.AttributeClass?.ToDisplayString() == StateFieldAttribute).ToArray();
            var others = attributes.Where(a => a.AttributeClass?.ToDisplayString() is StateByHandAttribute or NotStateAttribute).ToArray();
            if (stateFields.Length + others.Length == 0)
            {
                Problem(StateAnalyzer.UnclassifiedRule, location, owner.Name, type.Name);
                continue;
            }
            if (stateFields.Length + others.Length > 1)
            {
                Problem(StateAnalyzer.OptionRule, location, owner.Name, "it has more than one of [StateField], [StateByHand] and [NotState]");
                continue;
            }
            if (others.Length == 1)
            {
                if (others[0].ConstructorArguments.FirstOrDefault().Value is not string reason || string.IsNullOrWhiteSpace(reason))
                    Problem(StateAnalyzer.OptionRule, location, owner.Name, "the reason must say why it is not generated state");
                continue;
            }
            var member = ReadMember(type, field, owner, stateFields[0], keys, Problem);
            if (member != null)
                members.Add(member);
        }

        var isInitForm = members.Any(member => member.IsInit);
        var isConstructible = type.TypeKind == TypeKind.Struct || (!type.IsAbstract && type.InstanceConstructors.Any(constructor => constructor.Parameters.Length == 0));
        if (isInitForm && !isConstructible)
            Problem(StateAnalyzer.TypeRule, typeLocation, type.Name, "a type with init-only state members needs a parameterless constructor");
        foreach (var member in members.Where(m => isInitForm && (m.When != null || m.Length != null)))
            Problem(StateAnalyzer.OptionRule, typeLocation, member.Name, "When and Length need a type without init-only state members");
        // Members are read in the order they are declared, so a condition or a length must be there before it is asked.
        for (var i = 0; i < members.Count; i++)
        {
            var later = members.Skip(i).FirstOrDefault(other => other.Name == members[i].When || other.Name == members[i].Length);
            if (later != null)
                Problem(StateAnalyzer.OptionRule, typeLocation, members[i].Name, $"'{later.Name}' is read after it; declare '{later.Name}' first");
        }
        if (members.Count == 0)
            return null;
        if (!IsPartial(type, cancellation))
            Problem(StateAnalyzer.TypeRule, typeLocation, type.Name, "it and the types it is nested in must be partial, so the generated members can be added");
        if (!valid)
            return null;
        return new GeneratedState(HintName(type), Generate(type, members, isInitForm, isConstructible));
    }

    // Nested types are joined with '+', so Outer.Inner and a type Inner in a namespace Outer get two files.
    private static string HintName(INamedTypeSymbol type)
    {
        var name = type.Name;
        for (var current = type.ContainingType; current != null; current = current.ContainingType)
            name = current.Name + "+" + name;
        return (type.ContainingNamespace.IsGlobalNamespace ? name : type.ContainingNamespace.ToDisplayString() + "." + name) + ".State.g.cs";
    }

    private delegate void ProblemReporter(DiagnosticDescriptor rule, Location? location, params object[] arguments);

    private static Member? ReadMember(INamedTypeSymbol type, IFieldSymbol field, ISymbol owner, AttributeData attribute, HashSet<string> keys, ProblemReporter problem)
    {
        var location = owner.Locations.FirstOrDefault();
        var isValid = true;
        void Option(string what)
        {
            isValid = false;
            problem(StateAnalyzer.OptionRule, location, owner.Name, what);
        }

        var key = attribute.ConstructorArguments.FirstOrDefault().Value as string;
        var isInline = attribute.ConstructorArguments.Length == 0;
        var countKey = Argument(attribute, "CountKey") as string;
        var length = Argument(attribute, "Length") as string;
        var when = Argument(attribute, "When") as string;
        var hasMaxCount = attribute.NamedArguments.Any(a => a.Key == "MaxCount");
        var maxCount = Argument(attribute, "MaxCount") is int max ? max : 65536;

        var (collection, elementType) = CollectionOf(field.Type);
        var value = field.IsFixedSizeBuffer ? null : ValueOf(elementType, type);
        if (value == null)
        {
            problem(StateAnalyzer.MemberTypeRule, location, owner.Name, field.Type.ToDisplayString());
            return null;
        }
        if (isInline && (collection != Collection.None || value.Kind != Kind.Nested))
            Option("[StateField] without a key is only for a member that is one other state type");
        if (!isInline && (key == null || !IsKey(key)))
        {
            isValid = false;
            problem(StateAnalyzer.KeyRule, location, key ?? "", owner.Name, "is not a key: expected segments of [a-z0-9_] joined by dots, starting with a letter");
        }
        if (collection == Collection.None && (countKey != null || length != null || hasMaxCount))
            Option("CountKey, Length and MaxCount are only for arrays, List and ImmutableArray");
        if (countKey != null && length != null)
            Option("CountKey and Length exclude each other: with Length no count is written");
        if (countKey != null && !IsKey(countKey))
        {
            isValid = false;
            problem(StateAnalyzer.KeyRule, location, countKey, owner.Name, "is not a key: expected segments of [a-z0-9_] joined by dots, starting with a letter");
        }
        if (maxCount < 0)
            Option("MaxCount must not be negative");
        if (length != null && !type.GetMembers(length).Any(IsInt))
            Option($"Length names '{length}', which is not an int field or property of {type.Name}");
        if (when != null && !type.GetMembers(when).Any(IsBool))
            Option($"When names '{when}', which is not a bool field or property of {type.Name}");
        var isNullable = field.Type.IsReferenceType && field.Type.NullableAnnotation == NullableAnnotation.Annotated;
        if (isNullable && when == null)
            Option("a member that may be null needs When, which says when it is there");
        if (isNullable && collection != Collection.None)
            Option("a collection may be empty but not null");

        var isInit = false;
        if (owner is IPropertySymbol property)
        {
            isInit = property.SetMethod?.IsInitOnly == true;
            if (property.SetMethod == null)
            {
                isValid = false;
                problem(StateAnalyzer.AssignRule, location, owner.Name, "give the property a set or init accessor (it may be private)");
            }
        }
        else if (field.IsReadOnly)
        {
            isValid = false;
            problem(StateAnalyzer.AssignRule, location, owner.Name, "remove readonly from the field");
        }
        if (!isValid)
            return null;

        var member = new Member(owner.Name, key, value, collection) { Length = length, MaxCount = maxCount, When = when, IsInit = isInit, IsNullable = isNullable };
        if (collection != Collection.None && length == null)
            member.CountKey = countKey ?? key + "_count";
        foreach (var claimed in new[] { key, member.CountKey }.Where(k => !string.IsNullOrEmpty(k)))
        {
            if (!keys.Add(claimed!))
                problem(StateAnalyzer.KeyRule, location, claimed!, owner.Name, "is already used by another member of the type");
        }
        return member;
    }

    private static (Collection Collection, ITypeSymbol Element) CollectionOf(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol { Rank: 1 } array)
            return (Collection.Array, array.ElementType);
        if (type is not INamedTypeSymbol { TypeArguments.Length: 1 } named)
            return (Collection.None, type);
        return named.ConstructedFrom.ToDisplayString() switch
        {
            "System.Collections.Generic.List<T>" => (Collection.List, named.TypeArguments[0]),
            "System.Collections.Immutable.ImmutableArray<T>" => (Collection.ImmutableArray, named.TypeArguments[0]),
            _ => (Collection.None, type),
        };
    }

    private static Value? ValueOf(ITypeSymbol type, INamedTypeSymbol user)
    {
        var kind = type.SpecialType switch
        {
            SpecialType.System_Boolean => Kind.Bool,
            SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 => Kind.Integer,
            SpecialType.System_UInt64 => Kind.UInt64,
            SpecialType.System_Single => Kind.Float,
            SpecialType.System_String => Kind.String,
            _ => (Kind?)null,
        };
        if (kind != null)
            return new Value(kind.Value, type);
        if (type.ToDisplayString() is "System.Numerics.Vector2" or "System.Numerics.Vector3" or "System.Numerics.Vector4" or "System.Numerics.Quaternion")
            return new Value(Kind.Vector, type);
        if (type is not INamedTypeSymbol named || named.IsGenericType)
            return null;
        if (named.TypeKind == TypeKind.Enum)
        {
            var constants = EnumMembers(named).Select(member => member.ConstantValue).ToArray();
            return constants.Length > 0 && constants.Distinct().Count() == constants.Length && !Has(named, "System.FlagsAttribute") ? new Value(Kind.Enum, type) : null;
        }
        if (Has(named, StateAttribute))
            return CanReadState(named, user) ? new Value(Kind.Nested, type) : null;
        // Not the framework's own types (double, decimal, DateTime, Guid …): their ToString follows the culture of the machine.
        var parses = named.TypeKind == TypeKind.Struct && !IsFramework(named) && named.GetMembers("TryParse").OfType<IMethodSymbol>().Any(method => method.IsStatic && method.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal
            && method.ReturnType.SpecialType == SpecialType.System_Boolean && method.Parameters.Length == 2 && method.Parameters[0].Type.SpecialType == SpecialType.System_String
            && method.Parameters[1].RefKind == RefKind.Out && SymbolEqualityComparer.Default.Equals(method.Parameters[1].Type, named));
        return parses ? new Value(Kind.Parsed, type) : null;
    }

    // The generator gives a state type ReadState when it has a [StateField] and can be made without arguments; from
    // another assembly it must also be public to be called.
    private static bool CanReadState(INamedTypeSymbol nested, INamedTypeSymbol user)
    {
        if (nested.TypeKind == TypeKind.Class && (nested.IsAbstract || !nested.InstanceConstructors.Any(constructor => constructor.Parameters.Length == 0)))
            return false;
        if (!SymbolEqualityComparer.Default.Equals(nested.ContainingAssembly, user.ContainingAssembly) && !IsPublic(nested))
            return false;
        return DataFields(nested).Any(field => Has(field.AssociatedSymbol ?? field, StateFieldAttribute));
    }

    private static bool IsFramework(INamedTypeSymbol type)
    {
        var outermost = type.ContainingNamespace;
        while (outermost is { IsGlobalNamespace: false, ContainingNamespace.IsGlobalNamespace: false })
            outermost = outermost.ContainingNamespace;
        return outermost?.Name is "System" or "Microsoft";
    }

    private static IEnumerable<IFieldSymbol> EnumMembers(INamedTypeSymbol type) => type.GetMembers().OfType<IFieldSymbol>().Where(member => member.HasConstantValue);

    private static string Generate(INamedTypeSymbol type, List<Member> members, bool isInitForm, bool isConstructible)
    {
        var typeName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var access = IsPublic(type) ? "public" : "internal";
        var code = new StringBuilder();
        // CS8656: When and Length may name a property whose getter is not readonly; the copy it takes of a struct is harmless.
        code.Append("// <auto-generated/>\n#nullable enable\n#pragma warning disable CS8656\n\n");
        if (!type.ContainingNamespace.IsGlobalNamespace)
            code.Append("namespace ").Append(type.ContainingNamespace.ToDisplayString()).Append(";\n\n");
        var containers = new List<INamedTypeSymbol>();
        for (var current = type.ContainingType; current != null; current = current.ContainingType)
            containers.Insert(0, current);
        foreach (var container in containers)
            code.Append("partial ").Append(Keyword(container)).Append(' ').Append(container.Name).Append("\n{\n");
        code.Append("partial ").Append(Keyword(type)).Append(' ').Append(type.Name);
        if (isConstructible)
            code.Append(" : ").Append(Interface).Append('<').Append(typeName).Append('>');
        code.Append("\n{\n");

        code.Append("    /// <summary>Writes the [StateField] members; every key gets <paramref name=\"prefix\"/> in front (generated).</summary>\n");
        code.Append("    ").Append(access).Append(type.TypeKind == TypeKind.Struct ? " readonly" : "").Append(" void WriteState(").Append(Writer).Append(" writer, string prefix)\n    {\n");
        foreach (var member in members)
            AppendWrite(code, member);
        code.Append("    }\n\n");

        if (!isInitForm)
        {
            code.Append("    /// <summary>Reads what <see cref=\"WriteState\"/> wrote into this object, then calls OnStateRead (generated).</summary>\n");
            code.Append("    ").Append(access).Append(" void LoadState(").Append(Reader).Append(" reader, string prefix)\n    {\n");
            foreach (var member in members)
            {
                var indent = member.When == null ? "        " : "            ";
                if (member.When != null)
                    code.Append("        if (").Append(member.When).Append(")\n");
                code.Append(indent).Append(member.Name).Append(" = ").Append(ReadMember(member)).Append(";\n");
            }
            code.Append("        OnStateRead(reader, prefix);\n    }\n\n");
        }
        if (isConstructible)
        {
            code.Append("    /// <summary>A new object from what <see cref=\"WriteState\"/> wrote (generated).</summary>\n");
            code.Append("    ").Append(access).Append(" static ").Append(typeName).Append(" ReadState(").Append(Reader).Append(" reader, string prefix)\n    {\n");
            if (isInitForm)
            {
                code.Append("        var value = new ").Append(typeName).Append("\n        {\n");
                foreach (var member in members)
                    code.Append("            ").Append(member.Name).Append(" = ").Append(ReadMember(member)).Append(",\n");
                code.Append("        };\n        value.OnStateRead(reader, prefix);\n");
            }
            else
            {
                code.Append("        var value = new ").Append(typeName).Append("();\n        value.LoadState(reader, prefix);\n");
            }
            code.Append("        return value;\n    }\n\n");
            // Explicit: WriteState and ReadState of a type that is not public are not public either.
            code.Append("    void ").Append(Interface).Append('<').Append(typeName).Append(">.WriteState(").Append(Writer).Append(" writer, string prefix) => WriteState(writer, prefix);\n\n");
            code.Append("    static ").Append(typeName).Append(' ').Append(Interface).Append('<').Append(typeName).Append(">.ReadState(").Append(Reader).Append(" reader, string prefix) => ReadState(reader, prefix);\n\n");
        }
        code.Append("    /// <summary>Called after the members were read: checks ranges (throw FormatException) and rebuilds what is derived from them.</summary>\n");
        code.Append("    partial void OnStateRead(").Append(Reader).Append(" reader, string prefix);\n");

        foreach (var member in members.Where(member => member.Collection != Collection.None))
            AppendReadItems(code, member);
        var helpers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in members.Select(member => member.Value).Where(value => value.Kind is Kind.Enum or Kind.Parsed))
        {
            if (helpers.Add(value.TypeName))
                AppendValueHelpers(code, value);
        }
        code.Append("}\n");
        foreach (var _ in containers)
            code.Append("}\n");
        return code.ToString();
    }

    private static void AppendWrite(StringBuilder code, Member member)
    {
        var indent = "        ";
        if (member.When != null)
        {
            code.Append(indent).Append("if (").Append(member.When).Append(")\n").Append(indent).Append("{\n");
            indent += "    ";
        }
        var name = member.Name;
        if (member.IsNullable)
            name = $"({member.Name} ?? throw new global::System.InvalidOperationException({Literal($"{member.Name} is null while {member.When} is true")}))";
        if (member.Collection == Collection.None)
        {
            code.Append(indent).Append(WriteValue(member.Value, name, member.Key == null ? null : "prefix + " + Literal(member.Key))).Append('\n');
        }
        else
        {
            var count = member.Name + (member.Collection == Collection.List ? ".Count" : ".Length");
            if (member.Length == null)
            {
                code.Append(indent).Append("writer.Set(prefix + ").Append(Literal(member.CountKey)).Append(", (long)").Append(count).Append(");\n");
            }
            else
            {
                code.Append(indent).Append("if (").Append(count).Append(" != ").Append(member.Length).Append(")\n");
                code.Append(indent).Append("    throw new global::System.InvalidOperationException(").Append(Literal($"{member.Name} must have {member.Length} elements, or the state cannot be read back")).Append(");\n");
            }
            code.Append(indent).Append("for (var i = 0; i < ").Append(count).Append("; i++)\n");
            code.Append(indent).Append("    ").Append(WriteValue(member.Value, member.Name + "[i]", ElementKey(member))).Append('\n');
        }
        if (member.When != null)
            code.Append("        }\n");
    }

    private static string ElementKey(Member member) => $"{Text}.Element(prefix, {Literal(member.Key!)}, i)";

    /// <summary>The statement writing <paramref name="access"/> under <paramref name="key"/> (an expression; null: a nested type under the prefix itself).</summary>
    private static string WriteValue(Value value, string access, string? key) => value.Kind switch
    {
        Kind.Bool => $"writer.Set({key}, {access} ? 1L : 0L);",
        Kind.Integer => $"writer.Set({key}, (long){access});",
        Kind.Vector => $"{Text}.Write(writer, {key}, {access});",
        Kind.Enum => $"writer.Set({key}, StateName({access}));",
        Kind.Parsed => $"writer.Set({key}, {access}.ToString());",
        Kind.Nested => key == null ? $"{access}.WriteState(writer, prefix);" : $"{access}.WriteState(writer, {key} + \".\");",
        _ => $"writer.Set({key}, {access});",
    };

    private static string ReadMember(Member member)
    {
        if (member.Collection == Collection.None)
            return ReadValue(member.Value, member.Key == null ? null : "prefix + " + Literal(member.Key));
        var count = member.Length ?? $"{Text}.ReadCount(reader, prefix + {Literal(member.CountKey)}, {member.MaxCount.ToString(CultureInfo.InvariantCulture)})";
        return $"ReadStateItems_{member.Name}(reader, prefix, {count})";
    }

    private static string ReadValue(Value value, string? key) => value.Kind switch
    {
        Kind.Bool => $"{Text}.ReadBool(reader, {key})",
        Kind.Integer => value.Type.SpecialType switch
        {
            SpecialType.System_Int16 => $"reader.GetInt16({key})",
            SpecialType.System_Int32 => $"reader.GetInt32({key})",
            SpecialType.System_Int64 => $"reader.GetInt64({key})",
            _ => $"({value.TypeName}){Text}.ReadInteger(reader, {key}, {value.TypeName}.MinValue, {value.TypeName}.MaxValue)",
        },
        Kind.UInt64 => $"reader.GetUInt64({key})",
        Kind.Float => $"{Text}.ReadFinite(reader, {key})",
        Kind.String => $"reader.GetString({key})",
        Kind.Vector => $"{Text}.Read{value.Type.Name}(reader, {key})",
        Kind.Nested => key == null ? $"{value.TypeName}.ReadState(reader, prefix)" : $"{value.TypeName}.ReadState(reader, {key} + \".\")",
        _ => $"ReadStateValue_{HelperName(value)}(reader, {key})",
    };

    private static void AppendReadItems(StringBuilder code, Member member)
    {
        var element = member.Value.TypeName;
        var (type, create, add, result) = member.Collection switch
        {
            Collection.Array => ($"{element}[]", $"new {element}[count]", "items[i] = ", "items"),
            Collection.List => ($"global::System.Collections.Generic.List<{element}>", $"new global::System.Collections.Generic.List<{element}>(count)", "items.Add(", "items"),
            _ => ($"global::System.Collections.Immutable.ImmutableArray<{element}>", $"global::System.Collections.Immutable.ImmutableArray.CreateBuilder<{element}>(count)", "items.Add(", "items.MoveToImmutable()"),
        };
        code.Append("\n    private static ").Append(type).Append(" ReadStateItems_").Append(member.Name).Append('(').Append(Reader).Append(" reader, string prefix, int count)\n    {\n");
        code.Append("        var items = ").Append(create).Append(";\n        for (var i = 0; i < count; i++)\n");
        code.Append("            ").Append(add).Append(ReadValue(member.Value, ElementKey(member))).Append(member.Collection == Collection.Array ? ";\n" : ");\n");
        code.Append("        return ").Append(result).Append(";\n    }\n");
    }

    private static void AppendValueHelpers(StringBuilder code, Value value)
    {
        var name = HelperName(value);
        if (value.Kind == Kind.Parsed)
        {
            code.Append("\n    private static ").Append(value.TypeName).Append(" ReadStateValue_").Append(name).Append('(').Append(Reader).Append(" reader, string key)\n    {\n");
            code.Append("        if (!").Append(value.TypeName).Append(".TryParse(reader.GetString(key), out var value))\n");
            code.Append("            throw ").Append(Text).Append(".Invalid(reader, key, ").Append(Literal("a " + value.Type.Name)).Append(");\n        return value;\n    }\n");
            return;
        }
        var members = EnumMembers((INamedTypeSymbol)value.Type).Select(member => (Member: value.TypeName + "." + member.Name, Text: Literal(ComponentModel.ToSnakeCase(member.Name)))).ToArray();
        code.Append("\n    private static string StateName(").Append(value.TypeName).Append(" value) => value switch\n    {\n");
        foreach (var member in members)
            code.Append("        ").Append(member.Member).Append(" => ").Append(member.Text).Append(",\n");
        code.Append("        _ => throw new global::System.InvalidOperationException(").Append(Literal($"unnamed {value.Type.Name} value")).Append("),\n    };\n");
        code.Append("\n    private static ").Append(value.TypeName).Append(" ReadStateValue_").Append(name).Append('(').Append(Reader).Append(" reader, string key) => reader.GetString(key) switch\n    {\n");
        foreach (var member in members)
            code.Append("        ").Append(member.Text).Append(" => ").Append(member.Member).Append(",\n");
        var expected = "one of " + string.Join(", ", EnumMembers((INamedTypeSymbol)value.Type).Select(member => ComponentModel.ToSnakeCase(member.Name)));
        code.Append("        _ => throw ").Append(Text).Append(".Invalid(reader, key, ").Append(Literal(expected)).Append("),\n    };\n");
    }

    // The whole name, so two types that only differ in namespace get two helpers.
    private static string HelperName(Value value) => new(value.Type.ToDisplayString().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    private static (string Path, int Start) Position(IFieldSymbol field)
    {
        var location = (field.AssociatedSymbol ?? field).Locations.FirstOrDefault();
        return (location?.SourceTree?.FilePath ?? "", location?.SourceSpan.Start ?? 0);
    }

    /// <summary>Segments of <c>[a-z0-9_]</c> joined by single dots, starting with a letter.</summary>
    private static bool IsKey(string text) => text.Length > 0 && text[0] is >= 'a' and <= 'z' && text.Split('.').All(segment => segment.Length > 0 && segment.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'));

    private static bool IsInt(ISymbol symbol) => symbol switch
    {
        IFieldSymbol field => field.Type.SpecialType == SpecialType.System_Int32,
        IPropertySymbol property => property.Type.SpecialType == SpecialType.System_Int32 && property.GetMethod != null && property.Parameters.Length == 0,
        _ => false,
    };

    private static bool IsBool(ISymbol symbol) => symbol switch
    {
        IFieldSymbol field => field.Type.SpecialType == SpecialType.System_Boolean,
        IPropertySymbol property => property.Type.SpecialType == SpecialType.System_Boolean && property.GetMethod != null && property.Parameters.Length == 0,
        _ => false,
    };

    private static bool IsGeneric(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current != null; current = current.ContainingType)
        {
            if (current.IsGenericType)
                return true;
        }
        return false;
    }

    private static bool IsPartial(INamedTypeSymbol type, CancellationToken cancellation)
    {
        for (INamedTypeSymbol? current = type; current != null; current = current.ContainingType)
        {
            if (!current.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax(cancellation)).OfType<TypeDeclarationSyntax>().Any(declaration => declaration.Modifiers.Any(SyntaxKind.PartialKeyword)))
                return false;
        }
        return true;
    }

    private static bool IsPublic(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current != null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility != Accessibility.Public)
                return false;
        }
        return true;
    }

    private static string Keyword(INamedTypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Struct)
            return type.IsRecord ? "record struct" : "struct";
        if (type.TypeKind == TypeKind.Interface)
            return "interface";
        return type.IsRecord ? "record" : "class";
    }

    private static object? Argument(AttributeData attribute, string name) => attribute.NamedArguments.FirstOrDefault(a => a.Key == name).Value.Value;

    private static string Literal(string text) => SymbolDisplay.FormatLiteral(text, true);
}

/// <summary>Generated members of one state type; compared by value so unchanged types do not regenerate.</summary>
internal sealed record GeneratedState(string Hint, string Code);

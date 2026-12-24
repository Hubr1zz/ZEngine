using System.Text;

namespace ZEngine.Core.Ids;

/// <summary>
/// <c>ids/&lt;module&gt;.ids</c>: the rename records and reserved names of one module (D17, <c>docs/并行开发设计.md</c> 4.3).
/// <see cref="ParamFile"/> syntax, keys in ordinal order, LF. Format: <c>docs/模拟状态与回放格式.md</c> 11.
/// <code>
/// renamed.audio.door = audio.door_open
/// reserved.audio.bell = deleted
/// </code>
/// A record belongs to the module of its old (left-hand) id. A name that is renamed away or reserved must not be declared again.
/// </summary>
public sealed class IdRegistryFile
{
    public const string DirectoryName = "ids";
    public const string Extension = ".ids";
    public const string RenamedPrefix = "renamed.";
    public const string ReservedPrefix = "reserved.";
    public const string Deleted = "deleted";

    /// <summary>Written when a rename record is cleaned up and its old name moves to the reserved list (cleanup not implemented yet).</summary>
    public const string Renamed = "renamed";

    public IdRegistryFile(string module)
    {
        Module = module;
    }

    public string Module { get; }

    /// <summary>Repository-relative path, '/' separated.</summary>
    public string RelativePath => PathFor(Module);

    /// <summary>Old id → new id.</summary>
    public SortedDictionary<string, string> Renames { get; } = new(StringComparer.Ordinal);

    /// <summary>Reserved id → reason (<see cref="Deleted"/> or <see cref="Renamed"/>).</summary>
    public SortedDictionary<string, string> Reserved { get; } = new(StringComparer.Ordinal);

    public static string PathFor(string module) => DirectoryName + "/" + module + Extension;

    /// <summary>Module of a registry path such as <c>ids/creature.ids</c>, or null if the path is not one.</summary>
    public static string? ModuleOfPath(string relativePath)
    {
        if (!relativePath.StartsWith(DirectoryName + "/", StringComparison.Ordinal) || !relativePath.EndsWith(Extension, StringComparison.Ordinal))
            return null;
        var module = relativePath[(DirectoryName.Length + 1)..^Extension.Length];
        return module.Contains('/') ? null : module;
    }

    /// <summary>Strict parse; errors name <paramref name="source"/> and the key.</summary>
    public static IdRegistryFile Parse(string text, string module, string source)
    {
        if (!IdAttribute.IsValid(module + ".x"))
            throw new FormatException($"{source}: '{module}' is not a valid module name");
        if (!ParamFile.TryParse(text, out var file, out var error))
            throw new FormatException($"{source}: {error}");
        var registry = new IdRegistryFile(module);
        foreach (var key in file.Keys.Order(StringComparer.Ordinal))
        {
            file.TryGetString(key, out var value);
            if (key.StartsWith(RenamedPrefix, StringComparison.Ordinal))
            {
                var oldId = CheckId(key[RenamedPrefix.Length..], key, module, source);
                if (!IdAttribute.IsValid(value) || value == oldId)
                    throw new FormatException($"{source}: '{key}' must name the new id, got '{value}'");
                registry.Renames.Add(oldId, value);
                continue;
            }
            if (!key.StartsWith(ReservedPrefix, StringComparison.Ordinal))
                throw new FormatException($"{source}: unknown key '{key}' (expected renamed.<id> or reserved.<id>)");
            var id = CheckId(key[ReservedPrefix.Length..], key, module, source);
            if (value is not Deleted and not Renamed)
                throw new FormatException($"{source}: '{key}' must be '{Deleted}' or '{Renamed}', got '{value}'");
            registry.Reserved.Add(id, value);
        }
        foreach (var id in registry.Renames.Keys)
        {
            if (registry.Reserved.ContainsKey(id))
                throw new FormatException($"{source}: '{id}' is both renamed and reserved");
        }
        return registry;
    }

    public string ToText()
    {
        var writer = new ParamWriter();
        foreach (var (oldId, newId) in Renames)
            writer.Set(RenamedPrefix + oldId, newId);
        foreach (var (id, reason) in Reserved)
            writer.Set(ReservedPrefix + id, reason);
        var builder = new StringBuilder();
        builder.Append("# ZEngine ids of module '").Append(Module).Append("': rename records and reserved names. Written by ZTestbed ids; format: docs/模拟状态与回放格式.md\n");
        writer.AppendTo(builder);
        return builder.ToString();
    }

    private static string CheckId(string id, string key, string module, string source)
    {
        if (!IdAttribute.IsValid(id))
            throw new FormatException($"{source}: '{key}' does not contain a valid id");
        if (IdAttribute.ModuleOf(id) != module)
            throw new FormatException($"{source}: '{key}' belongs to module '{IdAttribute.ModuleOf(id)}', not '{module}'");
        return id;
    }
}

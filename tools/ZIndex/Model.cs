/// <summary>A documented or undocumented member of a type (display text such as <c>Hash(ReadOnlySpan&lt;byte&gt;)</c>).</summary>
sealed record MemberEntry(string Display, string? Summary);

/// <summary>A class, struct, record, interface, enum or delegate with its visible members and nested types.</summary>
sealed class TypeEntry(string signature, string? summary)
{
    public string Signature { get; } = signature;
    public string? Summary { get; } = summary;
    public string? EnumValues { get; init; }
    public List<MemberEntry> Members { get; } = [];
    public List<string> Tests { get; } = [];
    public List<TypeEntry> Nested { get; } = [];

    public int CountTypes() => 1 + Nested.Sum(nested => nested.CountTypes());
}

/// <summary>One indexed .cs file: its types and the .wgsl names its string literals mention.</summary>
sealed record FileEntry(string Path, List<TypeEntry> Types, List<string> Shaders);

sealed record GeneratedDirectory(string Path, int FileCount);

sealed record ShaderFile(string Path, string? Description);

sealed record ProjectEntry(string Name, string Directory, List<string> References, List<string> Packages, List<FileEntry> Files, List<GeneratedDirectory> GeneratedDirectories, List<ShaderFile> ShaderFiles);

sealed record ToolScript(string Path, string? Description);

sealed record CodeIndex(List<ProjectEntry> Projects, List<ToolScript> Tools)
{
    public int FileCount => Projects.Sum(project => project.Files.Count);
    public int TypeCount => Projects.Sum(project => project.Files.Sum(file => file.Types.Sum(type => type.CountTypes())));
}

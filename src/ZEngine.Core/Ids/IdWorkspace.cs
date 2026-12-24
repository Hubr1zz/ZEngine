using System.Text;
using ZEngine.Core.Scenes;

namespace ZEngine.Core.Ids;

/// <summary>Outcome of an id command: success flag and the lines to print.</summary>
public sealed record IdToolResult(bool Success, IReadOnlyList<string> Messages);

/// <summary>
/// The ids of a working tree (D17): declarations in C#, references in C# literals and data files
/// (<see cref="IdScan.DataExtensions"/>, scene and prefab text), and the registries in <c>ids/</c>. Implements rename, delete, apply and the static
/// check. Markdown files are only reported (<see cref="DocumentMentions"/>), never rewritten.
/// The caller supplies the file list (repository-relative, '/' separated), e.g. from <c>git ls-files</c>.
/// </summary>
public sealed class IdWorkspace
{
    private const int MaxRenameChain = 64;

    private readonly string _root;
    private readonly SortedDictionary<string, SourceFile> _files = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, SourceFile> _documents = new(StringComparer.Ordinal);
    private readonly List<string> _registryErrors = [];

    public IdWorkspace(string root, IEnumerable<string> relativePaths)
    {
        _root = root;
        foreach (var path in relativePaths.Select(p => p.Replace('\\', '/')).Distinct(StringComparer.Ordinal))
        {
            var module = IdRegistryFile.ModuleOfPath(path);
            if (module != null)
            {
                LoadRegistry(path, module);
                continue;
            }
            var fullPath = Path.Combine(root, path);
            if (!File.Exists(fullPath))
                continue;
            if (IdScan.IsCSharp(path) || IdScan.IsData(path) || IdScan.IsScene(path))
                _files.Add(path, SourceFile.Load(path, fullPath));
            else if (IdScan.IsDocument(path))
                _documents.Add(path, SourceFile.Load(path, fullPath));
        }
        Declarations = [.. _files.Values.SelectMany(file => file.Declarations).OrderBy(d => d.Path, StringComparer.Ordinal).ThenBy(d => d.Line)];
    }

    public IReadOnlyList<IdDeclaration> Declarations { get; }

    /// <summary>Module → registry file (only modules that have one).</summary>
    public SortedDictionary<string, IdRegistryFile> Registries { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<string> RegistryErrors => _registryErrors;

    public bool IsDeclared(string id) => Declarations.Any(d => d.Id == id);

    /// <summary>"renamed to x" or "reserved (deleted)" for a name that may not be used any more, else null.</summary>
    public string? RetiredReason(string id)
    {
        if (!Registries.TryGetValue(IdAttribute.ModuleOf(id), out var registry))
            return null;
        if (registry.Renames.TryGetValue(id, out var newId))
            return $"renamed to '{newId}' ({registry.RelativePath})";
        if (registry.Reserved.TryGetValue(id, out var reason))
            return $"reserved ({reason}, {registry.RelativePath})";
        return null;
    }

    /// <summary>
    /// Textual references to <paramref name="id"/>: whole-id occurrences in C# string/char literals (comments do not count)
    /// and anywhere in data files. The declaring <c>[Id]</c> and the rest of its member head (e.g. the value of an id
    /// constant) are not references. One entry per line.
    /// </summary>
    public List<IdOccurrence> References(string id)
    {
        var occurrences = new List<IdOccurrence>();
        foreach (var file in _files.Values)
        {
            var lastLine = 0;
            foreach (var (start, _, _) in file.Occurrences(id, includeComments: false))
            {
                var line = file.Lines.LineOf(start);
                if (line == lastLine || file.Declarations.Any(d => d.Id == id && start >= d.LiteralStart && start < d.SpanEnd))
                    continue;
                occurrences.Add(new IdOccurrence(file.Path, line, file.Lines.LineText(start)));
                lastLine = line;
            }
        }
        return occurrences;
    }

    /// <summary>Whole-id occurrences in Markdown files (docs): reported so a person can follow up, never rewritten. One entry per line.</summary>
    public List<IdOccurrence> DocumentMentions(string id)
    {
        var occurrences = new List<IdOccurrence>();
        foreach (var file in _documents.Values)
        {
            foreach (var start in file.Occurrences(id, includeComments: true).Select(span => span.Start).DistinctBy(file.Lines.LineOf))
                occurrences.Add(new IdOccurrence(file.Path, file.Lines.LineOf(start), file.Lines.LineText(start)));
        }
        return occurrences;
    }

    /// <summary>Last id of the rename chain starting at <paramref name="id"/> (<paramref name="id"/> itself if it was not renamed).</summary>
    public string ChainEnd(string id)
    {
        var current = id;
        for (var step = 0; step < MaxRenameChain; step++)
        {
            if (!Registries.TryGetValue(IdAttribute.ModuleOf(current), out var registry) || !registry.Renames.TryGetValue(current, out var next))
                break;
            current = next;
        }
        return current;
    }

    /// <summary>
    /// Rewrites every occurrence of <paramref name="oldId"/> (C# literals and comments, data files) to
    /// <paramref name="newId"/> and appends <c>renamed.old = new</c> to the old module's registry. A component takes its
    /// fields along. An entity (<c>entity.x</c>) is declared by the scene file that has it and leaves no record.
    /// </summary>
    public IdToolResult Rename(string oldId, string newId)
    {
        var refusal = RefuseOnRegistryErrors();
        if (refusal != null)
            return refusal;
        if (oldId.StartsWith(SceneNames.EntityPrefix, StringComparison.Ordinal))
            return RenameEntity(oldId, newId);
        var declarations = Declarations.Where(d => d.Id == oldId).ToList();
        if (declarations.Count == 0)
            return Fail($"'{oldId}' is not declared by any [Id(\"...\")]");
        if (declarations.Count > 1)
            return Fail($"'{oldId}' is declared more than once: {string.Join(", ", declarations.Select(d => d.Location))}");
        if (!IdAttribute.IsValid(newId))
            return Fail($"'{newId}' is not a valid id (lower-case segments joined by '.', at least two; the first is the module)");
        var existing = Declarations.FirstOrDefault(d => d.Id == newId);
        if (existing != null)
            return Fail($"'{newId}' is already declared at {existing.Location}");
        var retired = RetiredReason(newId);
        if (retired != null)
            return Fail($"'{newId}' may not be used: {retired}");
        if (ComponentRenameProblem(oldId, newId) is { } problem)
            return Fail(problem);
        if (IdScan.FindTokens(newId, oldId, 0, newId.Length).Any())
            return Fail($"'{newId}' contains '{oldId}', so the old name could not be told apart from the new one in text");
        var overlapping = Declarations.FirstOrDefault(d => d.Id != oldId && IdScan.FindTokens(d.Id, oldId, 0, d.Id.Length).Any());
        if (overlapping != null)
            return Fail($"'{overlapping.Id}' ({overlapping.Location}) ends with '{oldId}'; rewriting would change it too. Rename that id first");

        var map = new SortedDictionary<string, string>(StringComparer.Ordinal) { [oldId] = newId };
        foreach (var field in FieldsOf(oldId))
            map.Add(field, newId + field[oldId.Length..]);
        var messages = new List<string> { $"renamed '{oldId}' -> '{newId}'" };
        messages.AddRange(Rewrite(map));
        var registry = RegistryFor(IdAttribute.ModuleOf(oldId));
        foreach (var (from, to) in map)
        {
            registry.Renames.Add(from, to);
            messages.Add($"{registry.RelativePath}: renamed.{from} = {to}");
        }
        WriteRegistry(registry);
        AddDocumentMentions(messages, oldId);
        return new IdToolResult(true, messages);
    }

    /// <summary>Ids of the declared fields of a component; empty for any other id.</summary>
    private List<string> FieldsOf(string id) => IdAttribute.ModuleOf(id) != IdScan.ComponentModule ? [] : [.. Declarations.Select(d => d.Id).Where(other => other.StartsWith(id + ".", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal)];

    private static string? ComponentRenameProblem(string oldId, string newId)
    {
        var isComponent = IdAttribute.ModuleOf(oldId) == IdScan.ComponentModule;
        if (isComponent != (IdAttribute.ModuleOf(newId) == IdScan.ComponentModule))
            return $"'{IdScan.ComponentModule}.' ids belong to scene components; '{oldId}' cannot become '{newId}'";
        if (!isComponent)
            return null;
        var from = oldId.Split('.');
        var to = newId.Split('.');
        if (from.Length != to.Length || (from.Length == 3 && from[1] != to[1]))
            return $"a component is renamed to component.<name>, a field to {string.Join('.', from[..^1])}.<name>";
        if (to.Length == 2 && to[1] is SceneNames.ParentKey or SceneNames.PrefabKey or SceneNames.OverrideKey or SceneNames.RemovedKey)
            return $"'{to[1]}' is a keyword of scene text";
        return null;
    }

    private IdToolResult RenameEntity(string oldId, string newId)
    {
        if (!SceneNames.IsFileEntityId(newId))
            return Fail($"'{newId}' is not an entity id (entity.<name>, one segment [a-z][a-z0-9_]*)");
        var scenes = _files.Values.Where(file => IdScan.IsScene(file.Path) && !IdScan.IsPrefab(file.Path)).ToArray();
        if (!scenes.Any(file => file.DefinesEntity(oldId)))
            return Fail($"no .scene file has '{oldId}' (the entities of a prefab are renamed in the prefab file)");
        if (scenes.FirstOrDefault(file => file.DefinesEntity(newId)) is { } existing)
            return Fail($"'{newId}' already exists in {existing.Path}");
        var messages = new List<string> { $"renamed '{oldId}' -> '{newId}'" };
        messages.AddRange(Rewrite(new Dictionary<string, string> { [oldId] = newId }));
        messages.Add("entities are sorted by name: run 'ZTestbed scenes format'");
        AddDocumentMentions(messages, oldId);
        return new IdToolResult(true, messages);
    }

    /// <summary>
    /// Rewrites uses of renamed-away names that are still in the tree (e.g. written on another branch before the rename was
    /// merged, then rebased) to the end of their rename chain. Names whose chain does not end at a declared id are left for
    /// a person, as are Markdown mentions. The merge gate is meant to run this after a rebase.
    /// </summary>
    public IdToolResult ApplyRenames()
    {
        var refusal = RefuseOnRegistryErrors();
        if (refusal != null)
            return refusal;
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var messages = new List<string>();
        foreach (var oldId in Registries.Values.SelectMany(r => r.Renames.Keys))
        {
            var end = ChainEnd(oldId);
            if (!IsDeclared(oldId) && IsDeclared(end))
            {
                map.Add(oldId, end);
                continue;
            }
            if (References(oldId).Count == 0)
                continue;
            if (IsDeclared(oldId))
                messages.Add($"skipped '{oldId}': it is declared again; the check reports it");
            else
                messages.Add($"skipped '{oldId}': its rename chain ends at '{end}', which is not declared; fix its uses by hand");
        }
        var rewritten = Rewrite(map);
        if (rewritten.Count == 0)
            messages.Insert(0, "nothing to rewrite");
        messages.InsertRange(0, rewritten);
        foreach (var oldId in map.Keys)
            AddDocumentMentions(messages, oldId);
        return new IdToolResult(true, messages);
    }

    /// <summary>
    /// Reserves <paramref name="id"/> (<c>reserved.id = deleted</c>) if nothing references it any more. The C# declaration
    /// is left for the caller to remove: the analyzer reports it as reserved (ZE0012) until it is gone, and the compiler
    /// reports the C# uses of the removed member. <paramref name="baselineIds"/> (ids of the base commit) lets an id
    /// whose declaration was already removed be deleted too.
    /// </summary>
    public IdToolResult Delete(string id, IReadOnlySet<string> baselineIds)
    {
        var refusal = RefuseOnRegistryErrors();
        if (refusal != null)
            return refusal;
        var retired = RetiredReason(id);
        if (retired != null)
            return Fail($"'{id}' is already {retired}");
        var declarations = Declarations.Where(d => d.Id == id).ToList();
        if (declarations.Count == 0 && !baselineIds.Contains(id))
            return Fail($"'{id}' is not declared here or on the base commit");
        var references = References(id);
        if (references.Count > 0)
        {
            var lines = new List<string> { $"refused: '{id}' is still referenced in {references.Count} place(s); remove or change them first (how is a design decision, nothing is cleaned up automatically):" };
            lines.AddRange(references.Select(r => "  " + r));
            return new IdToolResult(false, lines);
        }
        var registry = RegistryFor(IdAttribute.ModuleOf(id));
        var messages = new List<string>();
        var fields = FieldsOf(id).Concat(baselineIds.Where(other => id.StartsWith(IdScan.ComponentModule + ".", StringComparison.Ordinal) && other.StartsWith(id + ".", StringComparison.Ordinal)));
        foreach (var gone in fields.Prepend(id).Distinct(StringComparer.Ordinal).Where(gone => RetiredReason(gone) == null).ToArray())
        {
            registry.Reserved.Add(gone, IdRegistryFile.Deleted);
            messages.Add($"deleted '{gone}': {registry.RelativePath}: reserved.{gone} = {IdRegistryFile.Deleted}");
        }
        WriteRegistry(registry);
        messages.AddRange(declarations.Select(d => $"now remove the declaration at {d.Location} (the build reports it as reserved until it is gone; the compiler lists the C# uses)"));
        return new IdToolResult(true, messages);
    }

    /// <summary>
    /// Static check (<c>docs/离线测试与检查入口.md</c> 6.2, stage 2). Returns the problems, empty when all pass:
    /// registries parse; every declaration is valid, unique and not retired; every id of <paramref name="baseline"/> that
    /// is gone was renamed (to an id that still resolves) or reserved; replay actions resolve; no retired name is still used.
    /// </summary>
    public List<string> Check(IEnumerable<IdDeclaration> baseline)
    {
        var problems = new List<string>(_registryErrors);
        var declared = Declarations.GroupBy(d => d.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var declaration in Declarations)
        {
            if (!IdAttribute.IsValid(declaration.Id))
                problems.Add($"{declaration.Location}: '{declaration.Id}' is not a valid id (lower-case segments joined by '.', at least two)");
            var retired = RetiredReason(declaration.Id);
            if (retired != null)
                problems.Add($"{declaration.Location}: '{declaration.Id}' may not be declared: {retired}");
            if (declaration.Conditional)
                problems.Add($"{declaration.Location}: '{declaration.Id}' is declared inside #if; ids must not depend on conditional compilation (ZE0016)");
        }
        foreach (var (id, list) in declared)
        {
            if (list.Count > 1)
                problems.Add($"{list[1].Location}: '{id}' is declared {list.Count} times ({string.Join(", ", list.Select(d => d.Location))})");
        }
        foreach (var gone in baseline.Where(d => !declared.ContainsKey(d.Id)).DistinctBy(d => d.Id))
        {
            var problem = ResolveGone(gone.Id, declared);
            if (problem != null)
                problems.Add($"{gone.Location} (base): '{gone.Id}' {problem}");
        }
        var reported = new HashSet<(string, int)>();
        foreach (var file in _files.Values.Where(f => f.Path.EndsWith(IdScan.ReplayExtension, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var (id, line) in IdScan.ReplayActions(file.Text))
            {
                if (declared.ContainsKey(id))
                    continue;
                var hint = "";
                if (RetiredReason(id) != null)
                    hint = $"; it was {RetiredReason(id)}{ApplyHint(id, declared)}";
                problems.Add($"{file.Path}:{line}: input action '{id}' does not resolve to a declared id{hint}");
                reported.Add((file.Path, line));
            }
        }
        foreach (var file in _files.Values.Where(f => IdScan.IsScene(f.Path)))
        {
            foreach (var (id, span) in file.SceneIds.Where(item => item.Id.StartsWith(IdScan.ComponentModule + ".", StringComparison.Ordinal) && !declared.ContainsKey(item.Id)))
            {
                var line = file.Lines.LineOf(span.Start);
                if (!reported.Add((file.Path, line)))
                    continue;
                var hint = RetiredReason(id) is { } reason ? $"; it was {reason}{ApplyHint(id, declared)}" : "";
                problems.Add($"{file.Path}:{line}: '{id}' is not a declared component or field{hint}");
            }
        }
        foreach (var registry in Registries.Values)
        {
            foreach (var name in registry.Renames.Keys.Concat(registry.Reserved.Keys))
            {
                foreach (var occurrence in References(name).Where(o => reported.Add((o.Path, o.Line))))
                    problems.Add($"{occurrence.Path}:{occurrence.Line}: '{name}' is {RetiredReason(name)}{ApplyHint(name, declared)}: {occurrence.LineText}");
            }
        }
        return problems;
    }

    private string ApplyHint(string id, Dictionary<string, List<IdDeclaration>> declared)
    {
        var end = ChainEnd(id);
        if (end == id || !declared.ContainsKey(end))
            return "";
        return " (run 'ZTestbed ids apply')";
    }

    // Follows the rename records from a vanished id; null when it ends at a declared or reserved id.
    private string? ResolveGone(string id, Dictionary<string, List<IdDeclaration>> declared)
    {
        var current = id;
        for (var step = 0; step < MaxRenameChain; step++)
        {
            if (!Registries.TryGetValue(IdAttribute.ModuleOf(current), out var registry))
                break;
            if (registry.Reserved.ContainsKey(current))
                return null;
            if (!registry.Renames.TryGetValue(current, out var next))
                break;
            if (declared.ContainsKey(next))
                return null;
            current = next;
        }
        if (current == id)
            return "disappeared without a rename or delete record (ids/*.ids). Restore it, then use 'ZTestbed ids rename <old> <new>' or 'ZTestbed ids delete <id>'";
        return $"was renamed to '{current}', which is not declared and not reserved. Change ids only with 'ZTestbed ids rename' or 'ZTestbed ids delete'";
    }

    // One pass per file over all old → new pairs (C# literals and comments, data files); returns "path: N occurrence(s)" lines.
    private List<string> Rewrite(IReadOnlyDictionary<string, string> map)
    {
        var messages = new List<string>();
        foreach (var file in _files.Values)
        {
            var hits = map.SelectMany(pair => file.Occurrences(pair.Key, includeComments: true).Select(span => (Span: span, New: span.LastSegment ? pair.Value[(pair.Value.LastIndexOf('.') + 1)..] : pair.Value))).Where(h => !file.Text.AsSpan(h.Span.Start, h.Span.Length).SequenceEqual(h.New)).OrderBy(h => h.Span.Start).ToList();
            if (hits.Count == 0)
                continue;
            var builder = new StringBuilder(file.Text.Length);
            var position = 0;
            var count = 0;
            foreach (var hit in hits)
            {
                if (hit.Span.Start < position)
                    continue;
                builder.Append(file.Text, position, hit.Span.Start - position).Append(hit.New);
                position = hit.Span.Start + hit.Span.Length;
                count++;
            }
            builder.Append(file.Text, position, file.Text.Length - position);
            file.Write(builder.ToString(), _root);
            messages.Add($"{file.Path}: {count} occurrence(s)");
        }
        return messages;
    }

    private void AddDocumentMentions(List<string> messages, string oldId)
    {
        var mentions = DocumentMentions(oldId);
        if (mentions.Count == 0)
            return;
        messages.Add($"docs still mention '{oldId}' (not rewritten; check by hand):");
        messages.AddRange(mentions.Select(m => "  " + m));
    }

    private IdToolResult? RefuseOnRegistryErrors()
    {
        if (_registryErrors.Count == 0)
            return null;
        return new IdToolResult(false, ["refused: fix the registry files first", .. _registryErrors]);
    }

    private IdRegistryFile RegistryFor(string module)
    {
        if (!Registries.TryGetValue(module, out var registry))
        {
            registry = new IdRegistryFile(module);
            Registries.Add(module, registry);
        }
        return registry;
    }

    private void WriteRegistry(IdRegistryFile registry)
    {
        var path = Path.Combine(_root, registry.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, registry.ToText());
    }

    private void LoadRegistry(string path, string module)
    {
        var fullPath = Path.Combine(_root, path);
        if (!File.Exists(fullPath))
            return;
        try
        {
            Registries.Add(module, IdRegistryFile.Parse(File.ReadAllText(fullPath), module, path));
        }
        catch (FormatException e)
        {
            _registryErrors.Add(e.Message);
        }
    }

    private static IdToolResult Fail(string message) => new(false, ["refused: " + message]);

    private sealed class SourceFile
    {
        private readonly bool _bom;
        private readonly List<CSharpRegion>? _regions;

        private SourceFile(string path, string text, bool bom)
        {
            Path = path;
            Text = text;
            _bom = bom;
            Lines = new LineIndex(text);
            if (IdScan.IsScene(path))
                SceneIds = IdScan.SceneIds(text, IdScan.IsPrefab(path));
            if (!IdScan.IsCSharp(path))
                return;
            _regions = CSharpText.Regions(text);
            Declarations = IdScan.Declarations(path, text, _regions);
        }

        public string Path { get; }

        public string Text { get; }

        public LineIndex Lines { get; }

        public List<IdDeclaration> Declarations { get; } = [];

        /// <summary>Ids found by their place in scene text; empty for other files.</summary>
        public List<(string Id, IdSpan Span)> SceneIds { get; } = [];

        /// <summary>True when a key of this file starts with the entity id (not only a value that refers to it).</summary>
        public bool DefinesEntity(string id) => SceneIds.Any(item => item.Id == id && Text.AsSpan(Text.LastIndexOf('\n', item.Span.Start) + 1, item.Span.Start - Text.LastIndexOf('\n', item.Span.Start) - 1).IsWhiteSpace());

        public static SourceFile Load(string path, string fullPath)
        {
            var bytes = File.ReadAllBytes(fullPath);
            var bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
            var text = Encoding.UTF8.GetString(bom ? bytes.AsSpan(3) : bytes);
            return new SourceFile(path, text, bom);
        }

        /// <summary>
        /// C#: literals (and comments when asked) and the name in a component attribute; scene text: by place in the line for
        /// component, entity and prefab ids; everything else: whole ids anywhere.
        /// </summary>
        public IEnumerable<IdSpan> Occurrences(string id, bool includeComments)
        {
            if (IdScan.IsScene(Path) && IdAttribute.ModuleOf(id) is IdScan.ComponentModule or "entity" or "prefab")
                return SceneIds.Where(item => item.Id == id).Select(item => item.Span);
            if (_regions == null)
                return IdScan.FindTokens(Text, id, 0, Text.Length).Select(start => new IdSpan(start, id.Length));
            var names = Declarations.Where(d => d.Id == id && IdAttribute.ModuleOf(id) == IdScan.ComponentModule).Select(d => new IdSpan(d.LiteralStart + 1, id.Length - id.LastIndexOf('.') - 1, true));
            return names.Concat(_regions.Where(r => includeComments || r.Kind == CSharpRegionKind.Literal).SelectMany(r => IdScan.FindTokens(Text, id, r.Start, r.End)).Select(start => new IdSpan(start, id.Length)));
        }

        public void Write(string text, string root)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            if (_bom)
                bytes = [.. Encoding.UTF8.Preamble, .. bytes];
            File.WriteAllBytes(System.IO.Path.Combine(root, Path), bytes);
        }
    }
}

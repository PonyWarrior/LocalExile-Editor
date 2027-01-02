using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Objects;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Diff;
using LocalExile.Editor.Core.Transactions;

namespace LocalExile.Editor.Core.Services;

public sealed record ObjEntryDto(
    string Kind,
    string? Name = null,
    string? Key = null,
    string? Value = null,
    string? ScriptSource = null,
    int? StatementCount = null,
    IReadOnlyList<ObjEntryDto>? Entries = null);

public sealed record ObjInspectResult(
    string VirtualPath,
    string Source,
    int? Version,
    bool IsAbstract,
    IReadOnlyList<string> Extends,
    IReadOnlyList<ObjEntryDto> Entries,
    bool InheritanceResolved,
    IReadOnlyList<EditorDiagnostic> Diagnostics);

public sealed record ObjEditRequest(
    string Action,
    string? Section = null,
    string? Key = null,
    string? Value = null,
    string? ScriptSource = null,
    string? ParentPath = null);

public sealed record ObjInheritanceStep(
    string VirtualPath,
    bool Loaded,
    IReadOnlyList<string> DirectExtends);

public sealed record ObjInheritanceChainResult(
    string VirtualPath,
    IReadOnlyList<ObjInheritanceStep> Chain,
    bool CycleDetected,
    IReadOnlyList<string> MissingParents,
    ObjInspectResult EffectiveDocument,
    IReadOnlyList<EditorDiagnostic> Diagnostics);

public sealed record GealScriptView(
    string Section,
    string Key,
    int StatementCount,
    int TokenCount,
    IReadOnlyList<string> StatementKinds,
    string FormattedSource,
    IReadOnlyList<EditorDiagnostic> Diagnostics);

public sealed record GealInspectResult(
    string? VirtualPath,
    int ScriptCount,
    IReadOnlyList<GealScriptView> Scripts,
    IReadOnlyList<EditorDiagnostic> Diagnostics);

public sealed record GealValidateResult(
    string? VirtualPath,
    bool Valid,
    int ScriptCount,
    string? FormattedSource,
    IReadOnlyList<EditorDiagnostic> Diagnostics);

public sealed class ObjFileService
{
    private readonly DocumentSession _session;

    public ObjFileService(DocumentSession session) => _session = session;

    public ObjInspectResult Inspect(string virtualPath, bool resolveInheritance = false)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] bytes = _session.Workspace.ReadBytes(canonical, out string source);
        ObjFileDocument doc = ObjFileCodec.Instance.Parse(bytes, canonical);
        var diags = ObjFileCodec.Instance
            .Validate(doc, canonical)
            .Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical))
            .ToList();

        ObjFileDocument effective = doc;
        if (resolveInheritance && doc.Extends.Count > 0)
        {
            ObjFileDocument? resolved = ObjFileCodec.ResolveInheritance(
                canonical,
                path =>
                {
                    try
                    {
                        if (_session.Workspace.TryReadBytes(path, out byte[] raw, out _))
                        {
                            return ObjFileCodec.Instance.Parse(raw, path);
                        }
                    }
                    catch
                    {
                        return null;
                    }

                    return null;
                },
                out IReadOnlyList<AssetDiagnostic> inheritDiags);

            diags.AddRange(inheritDiags
                .Where(static d => !(d.Code == "OBJ003" && IsNothingParentReference(d.AssetPath ?? string.Empty)))
                .Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)));
            if (resolved is not null)
            {
                effective = resolved;
            }
        }

        return new ObjInspectResult(
            canonical,
            source,
            effective.Version,
            effective.IsAbstract,
            effective.Extends,
            ToDtos(effective.Entries),
            resolveInheritance,
            diags);
    }

    public ObjInheritanceChainResult ResolveInheritanceChain(string virtualPath)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        _ = _session.Workspace.ReadBytes(canonical, out _);

        var chain = new List<ObjInheritanceStep>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        bool cycleDetected = false;

        void Walk(string path, HashSet<string> visiting)
        {
            string norm = path.Replace('\\', '/').TrimStart('/');
            if (!visiting.Add(norm))
            {
                cycleDetected = true;
                return;
            }

            if (!visited.Add(norm))
            {
                visiting.Remove(norm);
                return;
            }

            ObjFileDocument? doc = TryLoadObj(norm);
            if (doc is null)
            {
                missing.Add(norm);
                chain.Add(new ObjInheritanceStep(norm, Loaded: false, []));
                visiting.Remove(norm);
                return;
            }

            foreach (string parent in doc.Extends)
            {
                if (IsNothingParentReference(parent))
                {
                    continue;
                }

                string parentPath = ResolveParentPath(norm, parent);
                Walk(parentPath, visiting);
            }

            chain.Add(new ObjInheritanceStep(norm, Loaded: true, doc.Extends));
            visiting.Remove(norm);
        }

        Walk(canonical, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        ObjInspectResult effective = Inspect(canonical, resolveInheritance: true);
        if (effective.Diagnostics.Any(static d => d.Code == "OBJ002"))
        {
            cycleDetected = true;
        }

        return new ObjInheritanceChainResult(
            canonical,
            chain,
            cycleDetected,
            missing,
            effective,
            effective.Diagnostics);
    }

    public GealInspectResult InspectGeal(string? virtualPath = null, string? scriptSource = null)
    {
        if (string.IsNullOrWhiteSpace(virtualPath) && scriptSource is null)
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "Either 'path' or 'scriptSource' is required.");
        }

        if (scriptSource is not null)
        {
            if (string.IsNullOrWhiteSpace(scriptSource))
            {
                var emptyDiag = new EditorDiagnostic(
                    "GEAL000",
                    "error",
                    virtualPath ?? "<inline>",
                    "inline.script",
                    "GEAL snippet is empty. Enter a statement terminated with ';' (e.g. OnLoad();).");
                var emptyView = new GealScriptView("inline", "script", 0, 0, [], string.Empty, [emptyDiag]);
                return new GealInspectResult(virtualPath, 0, [emptyView], [emptyDiag]);
            }

            GealScriptView single = ParseAndAnalyzeGealScript("inline", "script", scriptSource, virtualPath ?? "<inline>");
            return new GealInspectResult(virtualPath, 1, [single], single.Diagnostics);
        }

        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath!);
        byte[] bytes = _session.Workspace.ReadBytes(canonical, out _);
        string ext = Path.GetExtension(canonical).ToLowerInvariant();

        if (ext == ".geal")
        {
            string text = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(bytes));
            GealScriptView single = ParseAndAnalyzeGealScript("root", Path.GetFileNameWithoutExtension(canonical), text, canonical);
            return new GealInspectResult(canonical, 1, [single], single.Diagnostics);
        }

        ObjFileDocument doc = ObjFileCodec.Instance.Parse(bytes, canonical);
        var scripts = new List<GealScriptView>();
        var allDiags = new List<EditorDiagnostic>();
        CollectObjScripts(doc.Entries, "root", canonical, scripts, allDiags);
        return new GealInspectResult(canonical, scripts.Count, scripts, allDiags);
    }

    public GealValidateResult ValidateGeal(string? virtualPath = null, string? scriptSource = null)
    {
        GealInspectResult inspected = InspectGeal(virtualPath, scriptSource);
        bool valid = !inspected.Diagnostics.Any(static d => d.Severity == "error");
        string? formatted = inspected.Scripts.Count == 1
            ? inspected.Scripts[0].FormattedSource
            : inspected.Scripts.Count > 1
                ? string.Join("\n\n", inspected.Scripts.Select(s => $"// {s.Section}.{s.Key}\n{s.FormattedSource}"))
                : null;
        return new GealValidateResult(inspected.VirtualPath, valid, inspected.ScriptCount, formatted, inspected.Diagnostics);
    }

    private ObjFileDocument? TryLoadObj(string path)
    {
        try
        {
            if (_session.Workspace.TryReadBytes(path, out byte[] raw, out _))
            {
                return ObjFileCodec.Instance.Parse(raw, path);
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    private static string ResolveParentPath(string childPath, string parentRef)
    {
        string normalized = parentRef.Replace('\\', '/').Trim().TrimStart('/');
        if (!Path.HasExtension(normalized))
        {
            string childExt = Path.GetExtension(childPath);
            if (!string.IsNullOrEmpty(childExt))
            {
                normalized += childExt;
            }
        }

        return normalized;
    }

    private static GealScriptView ParseAndAnalyzeGealScript(string section, string key, string source, string assetPath)
    {
        var diags = new List<EditorDiagnostic>();
        try
        {
            IReadOnlyList<GealToken> tokens = GealAstCodec.Tokenize(source);
            GealScript script = GealAstCodec.Parse(source);
            diags.AddRange(GealAstCodec.Validate(script, assetPath).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, assetPath)));
            string formatted = GealAstCodec.Format(script).TrimEnd();
            IReadOnlyList<string> kinds = script.Statements.Select(static s => s.GetType().Name).ToList();
            return new GealScriptView(section, key, script.Statements.Count, tokens.Count, kinds, formatted, diags);
        }
        catch (InvalidDataException ex)
        {
            string message = ex.Message.Contains("Expected ';'", StringComparison.Ordinal)
                ? $"{ex.Message} (Hint: GEAL statements must end with ';', e.g. OnLoad();)"
                : ex.Message;
            diags.Add(new EditorDiagnostic("GEAL000", "error", assetPath, $"{section}.{key}", message));
            return new GealScriptView(section, key, 0, 0, [], source.TrimEnd(), diags);
        }
    }

    private static void CollectObjScripts(
        IReadOnlyList<ObjEntry> entries,
        string section,
        string assetPath,
        List<GealScriptView> scripts,
        List<EditorDiagnostic> allDiags)
    {
        foreach (ObjEntry entry in entries)
        {
            switch (entry)
            {
                case ObjSectionEntry sec:
                    CollectObjScripts(sec.Entries, sec.Name, assetPath, scripts, allDiags);
                    break;

                case ObjScriptEntry sc:
                {
                    string formatted = GealAstCodec.Format(sc.Script).TrimEnd();
                    IReadOnlyList<GealToken> tokens = GealAstCodec.Tokenize(formatted);
                    var scriptDiags = GealAstCodec.Validate(sc.Script, assetPath)
                        .Select(d => EditorDiagnostic.FromAssetDiagnostic(d, assetPath))
                        .ToList();
                    allDiags.AddRange(scriptDiags);
                    IReadOnlyList<string> kinds = sc.Script.Statements.Select(static s => s.GetType().Name).ToList();
                    scripts.Add(new GealScriptView(section, sc.Key, sc.Script.Statements.Count, tokens.Count, kinds, formatted, scriptDiags));
                    break;
                }
            }
        }
    }

    public AssetOperationResult<ObjInspectResult> Edit(string virtualPath, ObjEditRequest req, bool dryRun = false)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] beforeBytes = _session.Workspace.ReadBytes(canonical, out _);
        ObjFileDocument doc = ObjFileCodec.Instance.Parse(beforeBytes, canonical);
        string beforeText = ObjFileCodec.Format(doc);

        var extends = doc.Extends.ToList();
        var entries = doc.Entries.ToList();
        string action = (req.Action ?? string.Empty).Trim().ToLowerInvariant();

        switch (action)
        {
            case "set_key":
            {
                string key = RequireNonEmpty(req.Key, "key");
                string val = req.Value ?? throw new EditorException(EditorErrorCodes.InvalidArgument, "'value' is required for set_key.");
                entries = UpsertEntry(entries, req.Section, new ObjKeyValueEntry(key, val), match: e => e is ObjKeyValueEntry kv && string.Equals(kv.Key, key, StringComparison.Ordinal));
                break;
            }

            case "remove_key":
            {
                string key = RequireNonEmpty(req.Key, "key");
                bool removed = false;
                entries = RemoveEntry(
                    entries,
                    req.Section,
                    e => (e is ObjKeyValueEntry kv && string.Equals(kv.Key, key, StringComparison.Ordinal))
                         || (e is ObjScriptEntry sc && string.Equals(sc.Key, key, StringComparison.Ordinal)),
                    out removed);
                if (!removed)
                {
                    string location = string.IsNullOrWhiteSpace(req.Section) ? key : $"{req.Section}.{key}";
                    return AssetOperationResult<ObjInspectResult>.Failure(
                        EditorErrorCodes.NotFound,
                        $"Key '{location}' was not found in '{canonical}'.",
                        dryRun: dryRun);
                }
                break;
            }

            case "set_script":
            {
                string key = RequireNonEmpty(req.Key, "key");
                string scriptSrc = req.ScriptSource ?? req.Value ?? throw new EditorException(EditorErrorCodes.InvalidArgument, "'scriptSource' is required for set_script.");
                GealScript parsed;
                try
                {
                    parsed = GealAstCodec.Parse(scriptSrc);
                }
                catch (InvalidDataException ex)
                {
                    return AssetOperationResult<ObjInspectResult>.Failure(
                        EditorErrorCodes.ValidationFailed,
                        $"Invalid GEAL script: {ex.Message}",
                        [new EditorDiagnostic("GEAL000", "error", canonical, $"{req.Section ?? "root"}.{key}", ex.Message)],
                        dryRun: dryRun);
                }

                entries = UpsertEntry(entries, req.Section, new ObjScriptEntry(key, parsed), match: e => e is ObjScriptEntry sc && string.Equals(sc.Key, key, StringComparison.Ordinal));
                break;
            }

            case "add_section":
            {
                string sectionName = RequireNonEmpty(req.Section, "section");
                string[] pathParts = SplitSectionPath(sectionName);
                if (pathParts.Length == 0)
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "'section' is required.");
                }

                if (SectionExists(entries, pathParts))
                {
                    return AssetOperationResult<ObjInspectResult>.Failure(
                        EditorErrorCodes.Conflict,
                        $"Section '{sectionName}' already exists in '{canonical}'.",
                        dryRun: dryRun);
                }

                entries = EnsureSectionPath(entries, pathParts);
                break;
            }

            case "add_extends":
            {
                string parent = RequireNonEmpty(req.ParentPath, "parentPath");
                if (!extends.Contains(parent, StringComparer.OrdinalIgnoreCase))
                {
                    extends.Add(parent);
                }
                break;
            }

            case "remove_extends":
            {
                string parent = RequireNonEmpty(req.ParentPath, "parentPath");
                int removedCount = extends.RemoveAll(p => string.Equals(p, parent, StringComparison.OrdinalIgnoreCase));
                if (removedCount == 0)
                {
                    return AssetOperationResult<ObjInspectResult>.Failure(
                        EditorErrorCodes.NotFound,
                        $"Parent '{parent}' was not found in extends list of '{canonical}'.",
                        dryRun: dryRun);
                }
                break;
            }

            default:
                throw new EditorException(
                    EditorErrorCodes.InvalidArgument,
                    $"Unsupported obj_edit action '{req.Action}'. Expected: set_key, remove_key, set_script, add_section, add_extends, remove_extends.");
        }

        ObjFileDocument updated = doc with { Extends = extends, Entries = entries };
        IReadOnlyList<EditorDiagnostic> diags = ObjFileCodec.Instance
            .Validate(updated, canonical)
            .Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical))
            .ToList();

        string afterText = ObjFileCodec.Format(updated);
        SemanticDiff diff = SemanticDiffEngine.ComputeTextDiff(canonical, beforeText, afterText);
        byte[] newBytes = ObjFileCodec.Instance.Write(updated);

        var result = new ObjInspectResult(
            canonical,
            "workspace",
            updated.Version,
            updated.IsAbstract,
            updated.Extends,
            ToDtos(updated.Entries),
            InheritanceResolved: false,
            diags);

        return _session.CommitSingleFile(canonical, newBytes, $"obj_edit:{action}", diff, diags, result, dryRun);
    }

    private static List<ObjEntry> UpsertEntry(List<ObjEntry> root, string? sectionName, ObjEntry replacement, Predicate<ObjEntry> match)
    {
        string[] parts = SplitSectionPath(sectionName);
        if (parts.Length == 0)
        {
            int idx = root.FindIndex(match);
            if (idx >= 0) root[idx] = replacement;
            else root.Add(replacement);
            return root;
        }

        return UpsertEntryAtPath(root, parts, 0, replacement, match);
    }

    private static List<ObjEntry> UpsertEntryAtPath(List<ObjEntry> current, string[] parts, int depth, ObjEntry replacement, Predicate<ObjEntry> match)
    {
        string seg = parts[depth];
        int secIdx = current.FindIndex(e => e is ObjSectionEntry s && string.Equals(s.Name, seg, StringComparison.Ordinal));
        bool isLeaf = depth == parts.Length - 1;

        if (secIdx >= 0 && current[secIdx] is ObjSectionEntry existing)
        {
            var children = existing.Entries.ToList();
            if (isLeaf)
            {
                int cIdx = children.FindIndex(match);
                if (cIdx >= 0) children[cIdx] = replacement;
                else children.Add(replacement);
            }
            else
            {
                children = UpsertEntryAtPath(children, parts, depth + 1, replacement, match);
            }

            current[secIdx] = existing with { Entries = children };
        }
        else
        {
            List<ObjEntry> children = isLeaf
                ? [replacement]
                : UpsertEntryAtPath([], parts, depth + 1, replacement, match);
            current.Add(new ObjSectionEntry(seg, children));
        }

        return current;
    }

    private static List<ObjEntry> RemoveEntry(List<ObjEntry> root, string? sectionName, Predicate<ObjEntry> match, out bool removed)
    {
        string[] parts = SplitSectionPath(sectionName);
        if (parts.Length == 0)
        {
            removed = root.RemoveAll(match) > 0;
            return root;
        }

        return RemoveEntryAtPath(root, parts, 0, match, out removed);
    }

    private static List<ObjEntry> RemoveEntryAtPath(List<ObjEntry> current, string[] parts, int depth, Predicate<ObjEntry> match, out bool removed)
    {
        removed = false;
        string seg = parts[depth];
        int secIdx = current.FindIndex(e => e is ObjSectionEntry s && string.Equals(s.Name, seg, StringComparison.Ordinal));
        if (secIdx < 0 || current[secIdx] is not ObjSectionEntry existing)
        {
            return current;
        }

        var children = existing.Entries.ToList();
        if (depth == parts.Length - 1)
        {
            removed = children.RemoveAll(match) > 0;
        }
        else
        {
            children = RemoveEntryAtPath(children, parts, depth + 1, match, out removed);
        }

        if (removed)
        {
            current[secIdx] = existing with { Entries = children };
        }

        return current;
    }

    private static bool SectionExists(IReadOnlyList<ObjEntry> root, string[] parts)
    {
        IReadOnlyList<ObjEntry> current = root;
        foreach (string seg in parts)
        {
            ObjSectionEntry? found = current.OfType<ObjSectionEntry>()
                .FirstOrDefault(s => string.Equals(s.Name, seg, StringComparison.Ordinal));
            if (found is null)
            {
                return false;
            }

            current = found.Entries;
        }

        return true;
    }

    private static List<ObjEntry> EnsureSectionPath(List<ObjEntry> current, string[] parts, int depth = 0)
    {
        string seg = parts[depth];
        int secIdx = current.FindIndex(e => e is ObjSectionEntry s && string.Equals(s.Name, seg, StringComparison.Ordinal));
        bool isLeaf = depth == parts.Length - 1;

        if (secIdx >= 0 && current[secIdx] is ObjSectionEntry existing)
        {
            if (!isLeaf)
            {
                var children = EnsureSectionPath(existing.Entries.ToList(), parts, depth + 1);
                current[secIdx] = existing with { Entries = children };
            }
        }
        else
        {
            List<ObjEntry> children = isLeaf ? [] : EnsureSectionPath([], parts, depth + 1);
            current.Add(new ObjSectionEntry(seg, children));
        }

        return current;
    }

    private static string[] SplitSectionPath(string? sectionName)
    {
        if (string.IsNullOrWhiteSpace(sectionName))
        {
            return [];
        }

        return sectionName.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static bool IsNothingParentReference(string parentRef)
    {
        string normalized = parentRef.Replace('\\', '/').Trim().TrimStart('/');
        string fileName = Path.GetFileNameWithoutExtension(normalized);
        return string.Equals(normalized, "nothing", StringComparison.OrdinalIgnoreCase)
               || string.Equals(fileName, "nothing", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<ObjEntryDto> ToDtos(IReadOnlyList<ObjEntry> entries)
    {
        var list = new List<ObjEntryDto>(entries.Count);
        foreach (ObjEntry entry in entries)
        {
            switch (entry)
            {
                case ObjSectionEntry s:
                    list.Add(new ObjEntryDto("section", Name: s.Name, Entries: ToDtos(s.Entries)));
                    break;
                case ObjKeyValueEntry kv:
                    list.Add(new ObjEntryDto("kv", Key: kv.Key, Value: kv.Value));
                    break;
                case ObjScriptEntry sc:
                    list.Add(new ObjEntryDto("script", Key: sc.Key, ScriptSource: GealAstCodec.Format(sc.Script).TrimEnd(), StatementCount: sc.Script.Statements.Count));
                    break;
                case ObjWordEntry w:
                    list.Add(new ObjEntryDto("word", Value: w.Word));
                    break;
                case ObjCommentEntry c:
                    list.Add(new ObjEntryDto("comment", Value: c.Text));
                    break;
            }
        }

        return list;
    }

    private static string RequireNonEmpty(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"'{name}' is required.");
        }

        return value;
    }
}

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

            diags.AddRange(inheritDiags.Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)));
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
                entries = RemoveEntry(entries, req.Section, e => (e is ObjKeyValueEntry kv && string.Equals(kv.Key, key, StringComparison.Ordinal))
                                                              || (e is ObjScriptEntry sc && string.Equals(sc.Key, key, StringComparison.Ordinal)));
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
                if (!entries.Any(e => e is ObjSectionEntry s && string.Equals(s.Name, sectionName, StringComparison.Ordinal)))
                {
                    entries.Add(new ObjSectionEntry(sectionName, []));
                }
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
                extends.RemoveAll(p => string.Equals(p, parent, StringComparison.OrdinalIgnoreCase));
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
        if (string.IsNullOrWhiteSpace(sectionName))
        {
            int idx = root.FindIndex(match);
            if (idx >= 0) root[idx] = replacement;
            else root.Add(replacement);
            return root;
        }

        int secIdx = root.FindIndex(e => e is ObjSectionEntry s && string.Equals(s.Name, sectionName, StringComparison.Ordinal));
        if (secIdx >= 0 && root[secIdx] is ObjSectionEntry existing)
        {
            var children = existing.Entries.ToList();
            int cIdx = children.FindIndex(match);
            if (cIdx >= 0) children[cIdx] = replacement;
            else children.Add(replacement);
            root[secIdx] = existing with { Entries = children };
        }
        else
        {
            root.Add(new ObjSectionEntry(sectionName, [replacement]));
        }

        return root;
    }

    private static List<ObjEntry> RemoveEntry(List<ObjEntry> root, string? sectionName, Predicate<ObjEntry> match)
    {
        if (string.IsNullOrWhiteSpace(sectionName))
        {
            root.RemoveAll(match);
            return root;
        }

        int secIdx = root.FindIndex(e => e is ObjSectionEntry s && string.Equals(s.Name, sectionName, StringComparison.Ordinal));
        if (secIdx >= 0 && root[secIdx] is ObjSectionEntry existing)
        {
            var children = existing.Entries.ToList();
            children.RemoveAll(match);
            root[secIdx] = existing with { Entries = children };
        }

        return root;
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

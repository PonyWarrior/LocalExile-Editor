using System.Globalization;
using LocalExile.Client.AssetPipeline.UI;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Diff;
using LocalExile.Editor.Core.Transactions;

namespace LocalExile.Editor.Core.Services;

public sealed record UiNodeDto(
    string Kind,
    string? Name = null,
    string? Keyword = null,
    string? TypeName = null,
    string? BasedOn = null,
    string? Key = null,
    string? Value = null,
    IReadOnlyList<UiNodeDto>? Items = null);

public sealed record UiInspectResult(
    string VirtualPath,
    string Source,
    IReadOnlyList<UiNodeDto> Items,
    IReadOnlyList<EditorDiagnostic> Diagnostics);

public sealed record UiEditRequest(
    string Action,
    string? ControlId = null,
    string? ControlType = null,
    string? ParentControlId = null,
    string? Key = null,
    string? Value = null,
    string? ConstName = null,
    bool Force = false);

public sealed class UiService
{
    private static readonly HashSet<string> NumericLayoutProperties = new(StringComparer.Ordinal)
    {
        "x", "y", "width", "height", "font_size", "border", "border_offset",
        "brightness", "zoom", "drop_height", "tab_index",
    };

    private readonly DocumentSession _session;

    public UiService(DocumentSession session) => _session = session;

    public UiInspectResult Inspect(string virtualPath)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] bytes = _session.Workspace.ReadBytes(canonical, out string source);
        UiLayoutDocument doc = ParseOrThrowValidation(bytes, canonical);
        IReadOnlyList<EditorDiagnostic> diags = CollectDiagnostics(doc, canonical);

        return new UiInspectResult(canonical, source, ToDtos(doc.Items), diags);
    }

    public AssetOperationResult<UiInspectResult> Edit(string virtualPath, UiEditRequest req, bool dryRun = false)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] beforeBytes = _session.Workspace.ReadBytes(canonical, out _);
        UiLayoutDocument doc = ParseOrThrowValidation(beforeBytes, canonical);
        string beforeText = UiLayoutCodec.Format(doc);

        var items = doc.Items.ToList();
        string action = (req.Action ?? string.Empty).Trim().ToLowerInvariant();

        switch (action)
        {
            case "set_property":
            {
                string controlId = RequireNonEmpty(req.ControlId, "controlId");
                string key = RequireNonEmpty(req.Key, "key");
                string val = req.Value ?? throw new EditorException(EditorErrorCodes.InvalidArgument, "'value' is required.");
                if (!MutateBlockById(items, controlId, block =>
                {
                    var children = block.Items.ToList();
                    int idx = children.FindIndex(n => n is UiPropertyNode p && string.Equals(p.Key, key, StringComparison.Ordinal));
                    var prop = new UiPropertyNode(key, val);
                    if (idx >= 0) children[idx] = prop;
                    else children.Add(prop);
                    return block with { Items = children };
                }))
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"Control with id '{controlId}' not found in '{canonical}'.");
                }
                break;
            }

            case "remove_property":
            {
                string controlId = RequireNonEmpty(req.ControlId, "controlId");
                string key = RequireNonEmpty(req.Key, "key");
                bool removed = false;
                if (!MutateBlockById(items, controlId, block =>
                {
                    var children = block.Items.ToList();
                    int count = children.RemoveAll(n => n is UiPropertyNode p && string.Equals(p.Key, key, StringComparison.Ordinal));
                    removed = count > 0;
                    return block with { Items = children };
                }))
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"Control with id '{controlId}' not found in '{canonical}'.");
                }

                if (!removed)
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"Property '{key}' not found on control '{controlId}' in '{canonical}'.");
                }
                break;
            }

            case "add_control":
            {
                string typeName = RequireNonEmpty(req.ControlType, "controlType");
                var children = new List<UiNode>();
                if (!string.IsNullOrWhiteSpace(req.ControlId))
                {
                    string idVal = req.ControlId.StartsWith('"') ? req.ControlId : $"\"{req.ControlId}\"";
                    children.Add(new UiPropertyNode("id", idVal));
                }

                var newBlock = new UiBlockNode("begin", typeName, null, children);
                if (string.IsNullOrWhiteSpace(req.ParentControlId))
                {
                    items.Add(newBlock);
                }
                else if (!MutateBlockById(items, req.ParentControlId, parent => parent with { Items = [.. parent.Items, newBlock] }))
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"Parent control '{req.ParentControlId}' not found in '{canonical}'.");
                }
                break;
            }

            case "remove_control":
            {
                string controlId = RequireNonEmpty(req.ControlId, "controlId");
                bool isRootControl = items.OfType<UiBlockNode>().Any(b => HasId(b, controlId));
                if (isRootControl && !req.Force)
                {
                    throw new EditorException(
                        EditorErrorCodes.Conflict,
                        $"Refusing to delete root control '{controlId}' in '{canonical}' without force=true (--force).");
                }

                if (!RemoveBlockById(items, controlId))
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"Control with id '{controlId}' not found in '{canonical}'.");
                }
                break;
            }

            case "set_const":
            {
                string name = RequireNonEmpty(req.ConstName ?? req.Key, "constName");
                if (!name.StartsWith('$')) name = "$" + name;
                string val = req.Value ?? throw new EditorException(EditorErrorCodes.InvalidArgument, "'value' is required.");
                int idx = items.FindIndex(n => n is UiConstNode c && string.Equals(c.Name, name, StringComparison.Ordinal));
                var node = new UiConstNode(name, val);
                if (idx >= 0)
                {
                    items[idx] = node;
                }
                else
                {
                    InsertConstNode(items, node);
                }
                break;
            }

            default:
                throw new EditorException(
                    EditorErrorCodes.InvalidArgument,
                    $"Unsupported ui_edit action '{req.Action}'. Expected: set_property, remove_property, add_control, remove_control, set_const.");
        }

        UiLayoutDocument updated = new(items);
        IReadOnlyList<EditorDiagnostic> diags = CollectDiagnostics(updated, canonical);

        string afterText = UiLayoutCodec.Format(updated);
        SemanticDiff diff = SemanticDiffEngine.ComputeTextDiff(canonical, beforeText, afterText);
        byte[] newBytes = UiLayoutCodec.Instance.Write(updated);

        var result = new UiInspectResult(canonical, "workspace", ToDtos(updated.Items), diags);
        return _session.CommitSingleFile(canonical, newBytes, $"ui_edit:{action}", diff, diags, result, dryRun);
    }

    private static bool MutateBlockById(List<UiNode> nodes, string controlId, Func<UiBlockNode, UiBlockNode> mutator)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] is UiBlockNode block)
            {
                if (HasId(block, controlId))
                {
                    nodes[i] = mutator(block);
                    return true;
                }

                var childList = block.Items.ToList();
                if (MutateBlockById(childList, controlId, mutator))
                {
                    nodes[i] = block with { Items = childList };
                    return true;
                }
            }
        }

        return false;
    }

    private static bool RemoveBlockById(List<UiNode> nodes, string controlId)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] is UiBlockNode block)
            {
                if (HasId(block, controlId))
                {
                    nodes.RemoveAt(i);
                    return true;
                }

                var childList = block.Items.ToList();
                if (RemoveBlockById(childList, controlId))
                {
                    nodes[i] = block with { Items = childList };
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasId(UiBlockNode block, string controlId)
    {
        string target = controlId.Trim().Trim('"');
        foreach (UiNode child in block.Items)
        {
            if (child is UiPropertyNode p && string.Equals(p.Key, "id", StringComparison.Ordinal))
            {
                return string.Equals(p.Value.Trim().Trim('"'), target, StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    private static IReadOnlyList<UiNodeDto> ToDtos(IReadOnlyList<UiNode> nodes)
    {
        var list = new List<UiNodeDto>(nodes.Count);
        foreach (UiNode node in nodes)
        {
            switch (node)
            {
                case UiSectionNode s:
                    list.Add(new UiNodeDto("section", Name: s.Name));
                    break;
                case UiIncludeNode inc:
                    list.Add(new UiNodeDto("include", Value: inc.Path));
                    break;
                case UiConstNode c:
                    list.Add(new UiNodeDto("const", Name: c.Name, Value: c.Value));
                    break;
                case UiPropertyNode p:
                    list.Add(new UiNodeDto("property", Key: p.Key, Value: p.Value));
                    break;
                case UiStatementNode st:
                    list.Add(new UiNodeDto("statement", Value: st.Statement));
                    break;
                case UiCommentNode cm:
                    list.Add(new UiNodeDto("comment", Value: cm.Text));
                    break;
                case UiBlockNode b:
                    list.Add(new UiNodeDto("block", Keyword: b.Keyword, TypeName: b.TypeName, BasedOn: b.BasedOn, Items: ToDtos(b.Items)));
                    break;
            }
        }

        return list;
    }

    private static UiLayoutDocument ParseOrThrowValidation(byte[] bytes, string canonical)
    {
        try
        {
            return UiLayoutCodec.Instance.Parse(bytes, canonical);
        }
        catch (InvalidDataException ex)
        {
            var diag = new EditorDiagnostic("UI001", "error", canonical, "parse", ex.Message);
            throw new EditorException(
                EditorErrorCodes.ValidationFailed,
                $"Malformed .ui file '{canonical}': {ex.Message}",
                [diag]);
        }
    }

    public static IReadOnlyList<EditorDiagnostic> ValidateNumericProperties(UiLayoutDocument doc, string canonical)
    {
        var diags = new List<EditorDiagnostic>();
        ValidateNumericPropertiesRecursive(doc.Items, canonical, "root", diags);
        return diags;
    }

    private static IReadOnlyList<EditorDiagnostic> CollectDiagnostics(UiLayoutDocument doc, string canonical)
    {
        List<EditorDiagnostic> diags = UiLayoutCodec.Instance
            .Validate(doc, canonical)
            .Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical))
            .ToList();
        diags.AddRange(ValidateNumericProperties(doc, canonical));
        return diags;
    }

    private static void ValidateNumericPropertiesRecursive(
        IReadOnlyList<UiNode> nodes,
        string canonical,
        string scope,
        List<EditorDiagnostic> diags)
    {
        foreach (UiNode node in nodes)
        {
            if (node is UiBlockNode block)
            {
                ValidateNumericPropertiesRecursive(block.Items, canonical, $"{scope}.{block.Keyword}[{block.TypeName}]", diags);
            }
            else if (node is UiPropertyNode prop && NumericLayoutProperties.Contains(prop.Key))
            {
                string trimmed = prop.Value.Trim().Trim('"');
                if (string.IsNullOrEmpty(trimmed) || IsValidUiLayoutExpression(trimmed))
                {
                    continue;
                }

                string numericPart = trimmed;
                if (numericPart.EndsWith("px", StringComparison.OrdinalIgnoreCase))
                {
                    numericPart = numericPart[..^2];
                }
                else if (numericPart.EndsWith('%'))
                {
                    numericPart = numericPart[..^1];
                }

                if (!double.TryParse(numericPart, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                {
                    diags.Add(new EditorDiagnostic(
                        "UI007",
                        "warning",
                        canonical,
                        $"{scope}.{prop.Key}",
                        $"Non-numeric value '{prop.Value}' for numeric .ui property '{prop.Key}'."));
                }
            }
        }
    }

    private static bool IsValidUiLayoutExpression(string value)
    {
        if (value.StartsWith('$')
            || value.Contains('$')
            || value.Contains("Sizes[", StringComparison.OrdinalIgnoreCase)
            || value.Contains(":width", StringComparison.OrdinalIgnoreCase)
            || value.Contains(":height", StringComparison.OrdinalIgnoreCase)
            || value.Contains(":x", StringComparison.OrdinalIgnoreCase)
            || value.Contains(":y", StringComparison.OrdinalIgnoreCase)
            || value.Contains('+')
            || value.Contains('-')
            || value.Contains('*')
            || value.Contains('/'))
        {
            return true;
        }

        string lower = value.ToLowerInvariant();
        return lower is "auto" or "fill" or "parent" or "stretch" or "center" or "left" or "right" or "top" or "bottom" or "none" or "inherit"
            || lower.StartsWith("min(", StringComparison.Ordinal)
            || lower.StartsWith("max(", StringComparison.Ordinal)
            || lower.StartsWith("floor(", StringComparison.Ordinal)
            || lower.StartsWith("ceil(", StringComparison.Ordinal)
            || lower.StartsWith("round(", StringComparison.Ordinal)
            || lower.StartsWith("clamp(", StringComparison.Ordinal)
            || lower.StartsWith("abs(", StringComparison.Ordinal);
    }

    private static void InsertConstNode(List<UiNode> items, UiConstNode node)
    {
        int defsIdx = items.FindIndex(n => n is UiSectionNode s && string.Equals(s.Name, "DEFINITIONS", StringComparison.OrdinalIgnoreCase));
        if (defsIdx >= 0)
        {
            int insertAt = defsIdx + 1;
            for (int i = defsIdx + 1; i < items.Count; i++)
            {
                if (items[i] is UiSectionNode)
                {
                    break;
                }

                if (items[i] is UiConstNode)
                {
                    insertAt = i + 1;
                }
            }

            items.Insert(insertAt, node);
            return;
        }

        int lastConstIdx = items.FindLastIndex(n => n is UiConstNode);
        if (lastConstIdx >= 0)
        {
            items.Insert(lastConstIdx + 1, node);
            return;
        }

        int firstBlockOrSection = items.FindIndex(n => n is UiSectionNode or UiBlockNode);
        if (firstBlockOrSection >= 0)
        {
            items.Insert(firstBlockOrSection, node);
            return;
        }

        items.Insert(0, node);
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

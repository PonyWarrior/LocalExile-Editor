using System.Text.Json;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Editor.Core.Diagnostics;

namespace LocalExile.Editor.Core.Services;

/// <summary>Validation and inspection helpers for F3 (Shader/VFX: .fxgraph/.ffx/.mat) and F9 (Mod/Package: mod.json/settings.json/.datpatch.json).</summary>
public static class ShaderAndModValidator
{
    public static IReadOnlyList<EditorDiagnostic> ValidateFxGraph(ReadOnlySpan<byte> bytes, string canonicalPath)
    {
        FxGraphValidationResult res = FxGraphParser.Validate(bytes, new FxGraphValidationOptions(RequireStrictEncoding: false));
        var diags = new List<EditorDiagnostic>();
        foreach (string err in res.Errors)
        {
            diags.Add(new EditorDiagnostic("FXG001", "error", canonicalPath, "fxgraph", err));
        }
        foreach (string warn in res.Warnings)
        {
            diags.Add(new EditorDiagnostic("FXG002", "warning", canonicalPath, "fxgraph", warn));
        }
        return diags;
    }

    public static IReadOnlyList<EditorDiagnostic> ValidateFfx(ReadOnlySpan<byte> bytes, string canonicalPath)
    {
        var diags = new List<EditorDiagnostic>();
        try
        {
            string text = AssetTextEncoding.Decode(bytes);
            IReadOnlyList<ShaderNodeBlock> blocks = ShaderNodeMerger.ParseBlocks(text, canonicalPath);
            if (blocks.Count == 0)
            {
                diags.Add(new EditorDiagnostic("FFX001", "warning", canonicalPath, "root", "No FRAGMENT or DECLARATIONS blocks found in .ffx file."));
            }
        }
        catch (Exception ex)
        {
            diags.Add(new EditorDiagnostic("FFX002", "error", canonicalPath, "root", ex.Message));
        }
        return diags;
    }

    public static IReadOnlyList<EditorDiagnostic> ValidateMat(
        ReadOnlySpan<byte> bytes,
        string canonicalPath,
        Func<string, bool>? virtualFileExists = null)
    {
        var diags = new List<EditorDiagnostic>();
        string text = AssetTextEncoding.Decode(bytes).Trim();
        if (text.Length == 0)
        {
            diags.Add(new EditorDiagnostic("MAT001", "error", canonicalPath, "root", ".mat file is empty."));
            return diags;
        }

        if (text.StartsWith('{'))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    diags.Add(new EditorDiagnostic("MAT002", "error", canonicalPath, "$", ".mat root JSON must be an object."));
                }
                else
                {
                    if (!doc.RootElement.TryGetProperty("version", out _))
                    {
                        diags.Add(new EditorDiagnostic("MAT003", "warning", canonicalPath, "$.version", ".mat JSON is missing a 'version' property."));
                    }

                    if (virtualFileExists is not null)
                    {
                        var checkedGraphs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        CheckMatFxGraphReferences(doc.RootElement, canonicalPath, virtualFileExists, checkedGraphs, diags);
                    }
                }
            }
            catch (JsonException ex)
            {
                diags.Add(new EditorDiagnostic("MAT002", "error", canonicalPath, "$", $"Malformed .mat JSON: {ex.Message}"));
            }
        }

        return diags;
    }

    private static void CheckMatFxGraphReferences(
        JsonElement element,
        string canonicalPath,
        Func<string, bool> virtualFileExists,
        HashSet<string> checkedGraphs,
        List<EditorDiagnostic> diags)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    CheckMatFxGraphReferences(prop.Value, canonicalPath, virtualFileExists, checkedGraphs, diags);
                }
                break;

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    CheckMatFxGraphReferences(item, canonicalPath, virtualFileExists, checkedGraphs, diags);
                }
                break;

            case JsonValueKind.String:
                string? str = element.GetString();
                if (!string.IsNullOrWhiteSpace(str)
                    && str.EndsWith(".fxgraph", StringComparison.OrdinalIgnoreCase)
                    && checkedGraphs.Add(str)
                    && !virtualFileExists(str))
                {
                    diags.Add(new EditorDiagnostic("MAT004", "warning", canonicalPath, str, $"Referenced .fxgraph '{str}' not found in workspace or bundles."));
                }
                break;
        }
    }

    public static IReadOnlyList<EditorDiagnostic> ValidateJsonModAsset(ReadOnlySpan<byte> bytes, string canonicalPath)
    {
        var diags = new List<EditorDiagnostic>();
        string text = AssetTextEncoding.Decode(bytes);
        string fileName = Path.GetFileName(canonicalPath);

        if (fileName.EndsWith(".datpatch.json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                _ = DatPatchDocument.Parse(text);
            }
            catch (Exception ex)
            {
                diags.Add(new EditorDiagnostic("DATPATCH001", "error", canonicalPath, "$", ex.Message));
            }
            return diags;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text, nodeOptions: null, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException ex)
        {
            diags.Add(new EditorDiagnostic("MOD001", "error", canonicalPath, "$", $"Invalid JSON: {ex.Message}"));
            return diags;
        }

        if (node is not JsonObject obj)
        {
            diags.Add(new EditorDiagnostic("MOD002", "error", canonicalPath, "$", "Root JSON value must be an object."));
            return diags;
        }

        if (fileName.Equals("mod.json", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(obj["id"]?.GetValue<string>()) && string.IsNullOrWhiteSpace(obj["name"]?.GetValue<string>()))
            {
                diags.Add(new EditorDiagnostic("MOD003", "error", canonicalPath, "$.id", "mod.json must define a non-empty 'id' or 'name'."));
            }
            if (string.IsNullOrWhiteSpace(obj["version"]?.GetValue<string>()))
            {
                diags.Add(new EditorDiagnostic("MOD004", "warning", canonicalPath, "$.version", "mod.json is missing a 'version' string."));
            }
        }

        return diags;
    }
}

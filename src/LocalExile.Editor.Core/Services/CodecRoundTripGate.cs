using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Client.AssetPipeline.Objects;
using LocalExile.Client.AssetPipeline.Terrain;
using LocalExile.Client.AssetPipeline.UI;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Editor.Core.Diagnostics;

namespace LocalExile.Editor.Core.Services;

/// <summary>
/// Pre-commit round-trip serialization gate: verifies serialized bytes for structured binary/text formats
/// parse back cleanly with their codec and produce zero fatal codec errors before anything touches disk.
/// </summary>
public static class CodecRoundTripGate
{
    public static IReadOnlyList<EditorDiagnostic> Verify(string canonicalPath, ReadOnlyMemory<byte> bytes)
    {
        string ext = Path.GetExtension(canonicalPath).ToLowerInvariant();
        var errors = new List<EditorDiagnostic>();

        try
        {
            switch (ext)
            {
                case ".psg":
                {
                    PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(bytes, canonicalPath);
                    CollectErrors(
                        PassiveSkillGraphCodec.Instance.Validate(doc, canonicalPath),
                        canonicalPath,
                        errors);
                    break;
                }

                case ".datc64":
                case ".datcl64":
                {
                    _ = Dat64Table.Parse(bytes.ToArray(), utf32Strings: ext == ".datcl64");
                    break;
                }

                case ".fxgraph":
                {
                    FxGraphDocument doc = FxGraphParser.Parse(bytes.Span, requireStrictEncoding: false);
                    FxGraphValidationResult val = FxGraphParser.ValidateDocument(
                        doc,
                        new FxGraphValidationOptions(RequireStrictEncoding: false));
                    foreach (string err in val.Errors)
                    {
                        errors.Add(new EditorDiagnostic("RT_FXGRAPH", "error", canonicalPath, "fxgraph", err));
                    }

                    break;
                }

                case ".dgr":
                case ".tgr":
                {
                    TerrainGraphDocument doc = TerrainGraphCodec.Instance.Parse(bytes, canonicalPath);
                    CollectErrors(
                        TerrainGraphCodec.Instance.Validate(doc, canonicalPath),
                        canonicalPath,
                        errors);
                    break;
                }

                case ".mat":
                {
                    foreach (EditorDiagnostic d in ShaderAndModValidator.ValidateMat(bytes.Span, canonicalPath))
                    {
                        if (string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase))
                        {
                            errors.Add(d);
                        }
                    }

                    break;
                }

                case ".ao":
                case ".aoc":
                case ".ot":
                case ".otc":
                case ".it":
                case ".itc":
                {
                    ObjFileDocument doc = ObjFileCodec.Instance.Parse(bytes, canonicalPath);
                    CollectErrors(
                        ObjFileCodec.Instance.Validate(doc, canonicalPath),
                        canonicalPath,
                        errors);
                    break;
                }

                case ".ui":
                {
                    UiLayoutDocument doc = UiLayoutCodec.Instance.Parse(bytes, canonicalPath);
                    CollectErrors(
                        UiLayoutCodec.Instance.Validate(doc, canonicalPath),
                        canonicalPath,
                        errors);
                    break;
                }

                case ".env":
                {
                    EnvFileDocument doc = EnvFileCodec.Instance.Parse(bytes, canonicalPath);
                    CollectErrors(
                        EnvFileCodec.Instance.Validate(doc, canonicalPath),
                        canonicalPath,
                        errors);
                    break;
                }

                case ".geal":
                {
                    string gealText = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(bytes.Span));
                    GealScript script = GealAstCodec.Parse(gealText);
                    CollectErrors(
                        GealAstCodec.Validate(script, canonicalPath),
                        canonicalPath,
                        errors);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            errors.Add(new EditorDiagnostic(
                "RT_PARSE_FAIL",
                "error",
                canonicalPath,
                "root",
                $"Round-trip parse failed for '{canonicalPath}': {ex.Message}"));
        }

        return errors;
    }

    private static void CollectErrors(
        IReadOnlyList<AssetDiagnostic> diagnostics,
        string canonicalPath,
        List<EditorDiagnostic> target)
    {
        foreach (AssetDiagnostic d in diagnostics)
        {
            if (d.Severity == AssetDiagnosticSeverity.Error)
            {
                target.Add(EditorDiagnostic.FromAssetDiagnostic(d, canonicalPath));
            }
        }
    }
}

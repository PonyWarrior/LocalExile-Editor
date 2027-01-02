using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Transactions;

namespace LocalExile.Editor.Core.Services;

public static class AssetScaffoldKind
{
    public const string UniqueItem = "unique_item";
    public const string BaseItem = "base_item";
    public const string ActiveSkillGem = "active_skill_gem";
    public const string ModAffix = "mod_affix";
    public const string EntityOtAo = "entity_ot_ao";
    public const string LeceCSharpMod = "lece_csharp_mod";
}

public sealed record AssetScaffoldTemplateInfo(
    string Kind,
    string DisplayName,
    string Description,
    IReadOnlyList<string> DefaultOutputPatterns);

public sealed record AssetScaffoldRequest(
    string Kind,
    string Id,
    string DisplayName,
    string? Description = null,
    string? Author = null,
    string? BaseType = null,
    string? TargetDirectory = null);

public sealed record ScaffoldedFilePreview(
    string VirtualPath,
    string Content);

public sealed record AssetScaffoldResult(
    string Kind,
    string Id,
    string DisplayName,
    IReadOnlyList<string> CreatedPaths,
    IReadOnlyList<ScaffoldedFilePreview> Files);

/// <summary>
/// Template-driven asset &amp; mod project scaffolding service supporting Unique Items,
/// Base Items, Active Skill Gems, Mod/Affixes, <c>.ot</c>/<c>.ao</c> entities, and C# LECE mod projects.
/// </summary>
public sealed class AssetScaffoldService
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
    };

    private static readonly IReadOnlyList<AssetScaffoldTemplateInfo> Templates =
    [
        new(
            AssetScaffoldKind.UniqueItem,
            "Unique Item",
            "Creates a Unique Item .ot metadata stub and minimal LECE .datpatch.json template.",
            ["metadata/items/uniques/<slug>.ot", "patches/<slug>_unique.datpatch.json"]),
        new(
            AssetScaffoldKind.BaseItem,
            "Base Item",
            "Creates a Base Item .it definition and BaseItemTypes .datpatch.json template.",
            ["metadata/items/<slug>.it", "patches/<slug>_baseitem.datpatch.json"]),
        new(
            AssetScaffoldKind.ActiveSkillGem,
            "Active Skill Gem",
            "Creates an Active Skill Gem .ot definition and SkillGems/ActiveSkills .datpatch.json template.",
            ["metadata/items/gems/skillgem<slug>.ot", "patches/<slug>_skillgem.datpatch.json"]),
        new(
            AssetScaffoldKind.ModAffix,
            "Mod / Affix",
            "Creates a Mods.datc64 LECE .datpatch.json entry with stat slot placeholders.",
            ["patches/<slug>_mod.datpatch.json"]),
        new(
            AssetScaffoldKind.EntityOtAo,
            "Entity (.ot + .ao)",
            "Creates a matched .ot object template and .ao animated object file pair.",
            ["metadata/monsters/<slug>.ot", "metadata/monsters/<slug>.ao"]),
        new(
            AssetScaffoldKind.LeceCSharpMod,
            "C# LECE Mod Project",
            "Creates a ready-to-build C# LECE mod folder with mod.json, .csproj, and entry point .cs.",
            ["mods/<slug>/mod.json", "mods/<slug>/<PascalId>.csproj", "mods/<slug>/<PascalId>Mod.cs"]),
    ];

    private readonly DocumentSession _session;

    public AssetScaffoldService(DocumentSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    public IReadOnlyList<AssetScaffoldTemplateInfo> ListTemplates() => Templates;

    public AssetOperationResult<AssetScaffoldResult> CreateScaffold(AssetScaffoldRequest request, bool dryRun = false, bool force = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Kind))
        {
            return AssetOperationResult<AssetScaffoldResult>.Failure(
                EditorErrorCodes.InvalidArgument,
                "Scaffold kind must not be empty.",
                dryRun: dryRun);
        }

        if (string.IsNullOrWhiteSpace(request.Id))
        {
            return AssetOperationResult<AssetScaffoldResult>.Failure(
                EditorErrorCodes.InvalidArgument,
                "Asset/Mod ID must not be empty.",
                dryRun: dryRun);
        }

        string kind = request.Kind.Trim().ToLowerInvariant();
        string slug = SanitizeSlug(request.Id);
        string pascalId = ToPascalIdentifier(request.Id);
        string displayName = string.IsNullOrWhiteSpace(request.DisplayName) ? request.Id.Trim() : request.DisplayName.Trim();
        string description = string.IsNullOrWhiteSpace(request.Description) ? $"Custom {displayName} scaffolded by LocalExile Editor." : request.Description.Trim();
        string author = string.IsNullOrWhiteSpace(request.Author) ? "Modder" : request.Author.Trim();
        string baseType = string.IsNullOrWhiteSpace(request.BaseType) ? "Metadata/Items/Weapons/OneHandWeapons/OneHandSwords/OneHandSword1" : request.BaseType.Trim();
        string? customDir = string.IsNullOrWhiteSpace(request.TargetDirectory)
            ? null
            : request.TargetDirectory.Trim().Replace('\\', '/').Trim('/');

        List<ScaffoldedFilePreview> files;
        try
        {
            files = kind switch
            {
                AssetScaffoldKind.UniqueItem => BuildUniqueItemFiles(slug, request.Id.Trim(), displayName, description, baseType, customDir),
                AssetScaffoldKind.BaseItem => BuildBaseItemFiles(slug, request.Id.Trim(), displayName, baseType, customDir),
                AssetScaffoldKind.ActiveSkillGem => BuildActiveSkillGemFiles(slug, request.Id.Trim(), displayName, customDir),
                AssetScaffoldKind.ModAffix => BuildModAffixFiles(slug, request.Id.Trim(), displayName, customDir),
                AssetScaffoldKind.EntityOtAo => BuildEntityOtAoFiles(slug, displayName, customDir),
                AssetScaffoldKind.LeceCSharpMod => BuildLeceCSharpModFiles(slug, pascalId, request.Id.Trim(), displayName, description, author, customDir),
                _ => throw new EditorException(EditorErrorCodes.InvalidArgument, $"Unknown scaffold kind '{request.Kind}'."),
            };
        }
        catch (EditorException ex)
        {
            return AssetOperationResult<AssetScaffoldResult>.Failure(ex.ErrorCode, ex.Message, dryRun: dryRun);
        }

        List<string> canonicalPaths = files.Select(f => _session.Workspace.NormalizeVirtualPath(f.VirtualPath)).ToList();
        if (!force)
        {
            List<string> existing = canonicalPaths.Where(p => _session.Workspace.WorkspaceFileExists(p)).ToList();
            if (existing.Count > 0)
            {
                return AssetOperationResult<AssetScaffoldResult>.Failure(
                    EditorErrorCodes.Conflict,
                    $"Refusing to overwrite existing workspace file(s) without force: {string.Join(", ", existing)}. Pass force/--force to overwrite.",
                    dryRun: dryRun);
            }
        }

        var diffEntries = canonicalPaths.Select(p => new SemanticDiffEntry("added", p, null, "scaffolded")).ToList();
        var diff = new SemanticDiff($"Scaffolded {kind} '{displayName}' ({canonicalPaths.Count} file(s)).", diffEntries);
        var result = new AssetScaffoldResult(kind, request.Id.Trim(), displayName, canonicalPaths, files);

        if (dryRun)
        {
            return AssetOperationResult<AssetScaffoldResult>.Success(
                result,
                transactionId: null,
                dryRun: true,
                mutated: canonicalPaths,
                diff: diff);
        }

        _session.Workspace.EnsureWritesAllowed();
        string txId;
        _session.Transactions.MutationSemaphore.Wait();
        try
        {
            var changes = new List<FileChangeRecord>(files.Count);
            for (int i = 0; i < files.Count; i++)
            {
                string canonical = canonicalPaths[i];
                bool existed = _session.Workspace.WorkspaceFileExists(canonical);
                byte[]? beforeBytes = existed ? File.ReadAllBytes(_session.Workspace.ResolveWorkspaceFullPath(canonical)) : null;
                byte[] afterBytes = AssetTextEncoding.EncodeForPath(canonical, files[i].Content);
                _session.Workspace.WriteAtomic(canonical, afterBytes);
                _session.Revisions.RecordAutomaticSave(canonical, beforeBytes, afterBytes, $"scaffold:{kind}:{slug}");
                changes.Add(new FileChangeRecord(canonical, beforeBytes, afterBytes, existed));
            }

            txId = _session.Transactions.NextId();
            var record = new TransactionRecord(txId, $"scaffold:{kind}:{slug}", DateTimeOffset.UtcNow, changes, diff);
            _session.Transactions.Push(record);
            _session.Revisions.RecordTransactionMetadata(new TransactionSummary(
                record.Id,
                record.Description,
                record.TimestampUtc,
                canonicalPaths,
                diff.Summary));
        }
        finally
        {
            _session.Transactions.MutationSemaphore.Release();
        }

        return AssetOperationResult<AssetScaffoldResult>.Success(
            result,
            transactionId: txId,
            dryRun: false,
            mutated: canonicalPaths,
            diff: diff);
    }

    private static List<ScaffoldedFilePreview> BuildUniqueItemFiles(string slug, string id, string displayName, string description, string baseType, string? dir)
    {
        string otPath = dir is not null ? $"{dir}/{slug}.ot" : $"metadata/items/uniques/{slug}.ot";
        string patchPath = dir is not null ? $"{dir}/{slug}_unique.datpatch.json" : $"patches/{slug}_unique.datpatch.json";

        string ot = $$"""
            version 2
            extends "{{baseType}}"

            Base
            {
                base_item_type = "{{baseType}}"
                unique_id = "{{id}}"
            }
            """;

        string patch = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            modId = slug,
            tables = new Dictionary<string, object>
            {
                ["Words"] = new
                {
                    append = new[]
                    {
                        new { Wordlist = 6, Text = displayName, Text2 = displayName },
                    },
                },
                ["FlavourText"] = new
                {
                    append = new[]
                    {
                        new { Id = id, Text = description },
                    },
                },
            },
        }, PrettyJson);

        return [new(otPath, ot), new(patchPath, patch)];
    }

    private static List<ScaffoldedFilePreview> BuildBaseItemFiles(string slug, string id, string displayName, string baseType, string? dir)
    {
        string itPath = dir is not null ? $"{dir}/{slug}.it" : $"metadata/items/{slug}.it";
        string patchPath = dir is not null ? $"{dir}/{slug}_baseitem.datpatch.json" : $"patches/{slug}_baseitem.datpatch.json";

        string it = $$"""
            version 2
            extends "{{baseType}}"

            Base
            {
                tag = "custom_base_item"
            }
            """;

        string patch = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            modId = slug,
            tables = new Dictionary<string, object>
            {
                ["BaseItemTypes"] = new
                {
                    append = new[]
                    {
                        new
                        {
                            Id = id,
                            Name = displayName,
                            Width = 1,
                            Height = 2,
                            DropLevel = 1,
                        },
                    },
                },
            },
        }, PrettyJson);

        return [new(itPath, it), new(patchPath, patch)];
    }

    private static List<ScaffoldedFilePreview> BuildActiveSkillGemFiles(string slug, string id, string displayName, string? dir)
    {
        string otPath = dir is not null ? $"{dir}/skillgem{slug}.ot" : $"metadata/items/gems/skillgem{slug}.ot";
        string patchPath = dir is not null ? $"{dir}/{slug}_skillgem.datpatch.json" : $"patches/{slug}_skillgem.datpatch.json";

        string ot = """
            version 2
            extends "Metadata/Items/Gems/AbstractSkillGem"

            SkillGem
            {
                gem_color = "red"
            }
            """;

        string patch = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            modId = slug,
            tables = new Dictionary<string, object>
            {
                ["ActiveSkills"] = new
                {
                    append = new[]
                    {
                        new
                        {
                            Id = id,
                            DisplayedName = displayName,
                            Description = $"Casts {displayName}.",
                        },
                    },
                },
            },
        }, PrettyJson);

        return [new(otPath, ot), new(patchPath, patch)];
    }

    private static List<ScaffoldedFilePreview> BuildModAffixFiles(string slug, string id, string displayName, string? dir)
    {
        string patchPath = dir is not null ? $"{dir}/{slug}_mod.datpatch.json" : $"patches/{slug}_mod.datpatch.json";
        string patch = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            modId = slug,
            tables = new Dictionary<string, object>
            {
                ["Mods"] = new
                {
                    append = new[]
                    {
                        new
                        {
                            Id = id,
                            Name = displayName,
                            Level = 1,
                            Stat1Min = 10,
                            Stat1Max = 20,
                        },
                    },
                },
            },
        }, PrettyJson);

        return [new(patchPath, patch)];
    }

    private static List<ScaffoldedFilePreview> BuildEntityOtAoFiles(string slug, string displayName, string? dir)
    {
        string folder = dir ?? "metadata/monsters";
        string otPath = $"{folder}/{slug}.ot";
        string aoPath = $"{folder}/{slug}.ao";

        string ot = $$"""
            version 2
            extends "Metadata/Monsters/Monster"

            Render
            {
                animated_object = "{{aoPath}}"
            }

            ObjectMagicProperties
            {
                name = "{{displayName}}"
            }
            """;

        string ao = """
            version 2
            extends "Metadata/Monsters/Monster"

            ClientAnimationController
            {
                skeleton = "Art/Models/Monsters/Humanoid/rig.ast"
            }
            """;

        return [new(otPath, ot), new(aoPath, ao)];
    }

    private static List<ScaffoldedFilePreview> BuildLeceCSharpModFiles(string slug, string pascalId, string id, string displayName, string description, string author, string? dir)
    {
        string folder = dir ?? $"mods/{slug}";
        string manifestPath = $"{folder}/mod.json";
        string csprojPath = $"{folder}/{pascalId}.csproj";
        string csPath = $"{folder}/{pascalId}Mod.cs";

        string manifest = JsonSerializer.Serialize(new
        {
            id,
            name = displayName,
            version = "1.0.0",
            author,
            description,
            minClientVersion = "0.5.0",
            assembly = $"{pascalId}.dll",
            entryType = $"{pascalId}.{pascalId}Mod",
        }, PrettyJson);

        string csproj = $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <AssemblyName>{pascalId}</AssemblyName>
              </PropertyGroup>
            </Project>
            """;

        string cs = $$"""
            namespace {{pascalId}};

            public sealed class {{pascalId}}Mod
            {
                public string Id => "{{id}}";
                public string Name => "{{displayName}}";

                public void Initialize()
                {
                    // Register LECE hooks, overlay patches, or runtime handlers here.
                }
            }
            """;

        return [new(manifestPath, manifest), new(csprojPath, csproj), new(csPath, cs)];
    }

    private static string SanitizeSlug(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw.Trim())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
            else if (ch is '-' or '_' or ' ')
            {
                sb.Append('_');
            }
        }

        string s = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(s) ? "custom_asset" : s;
    }

    private static string ToPascalIdentifier(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        bool upperNext = true;
        foreach (char ch in raw.Trim())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(upperNext ? char.ToUpperInvariant(ch) : ch);
                upperNext = false;
            }
            else
            {
                upperNext = true;
            }
        }

        string result = sb.ToString();
        if (result.Length == 0 || char.IsDigit(result[0]))
        {
            return "CustomMod" + result;
        }

        return result;
    }
}

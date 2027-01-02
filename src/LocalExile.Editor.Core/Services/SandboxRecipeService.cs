using System.Text.Json;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.Core.Services;

public sealed record CustomKeystoneRequest(
    string Name,
    string StatId,
    int StatValue,
    string PsgPath = "metadata/passiveskillgraph.psg",
    float? GroupX = null,
    float? GroupY = null,
    uint? ConnectToNodeId = null);

public sealed record BuffPassiveSkillRequest(
    uint PassiveSkillGraphId,
    double Multiplier = 1.0,
    int FlatBonus = 0,
    string? ExtraStatId = null,
    int ExtraStatValue = 0);

public sealed record SwapLoadingScreenRequest(
    string TargetVirtualPath = "art/textures/interface/loadingscreens/loadingscreen.dds",
    byte[]? ImageBytes = null,
    string? ModName = null,
    string? Notes = null);

public sealed record SandboxRecipeResult(
    bool Ok,
    string RecipeId,
    string Summary,
    IReadOnlyList<string> MutatedPaths,
    uint? AllocatedPassiveSkillGraphId = null,
    string? ErrorMessage = null);

/// <summary>
/// One-click player-friendly starter recipes that compose validated M1 Core services
/// (<see cref="DataTableService"/>, <see cref="PsgService"/>, <see cref="IAssetService"/>, and
/// <see cref="ServerPassiveSyncService"/>) so every recipe output passes round-trip and preflight checks.
/// </summary>
public sealed class SandboxRecipeService
{
    private readonly IAssetService _assets;

    public SandboxRecipeService(IAssetService assets)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
    }

    /// <summary>
    /// Allocates a free <c>PassiveSkillGraphId</c>, creates a Keystone row in <c>PassiveSkills.datc64</c>
    /// with the chosen Name + Stat + Value, adds a new group and node to <c>.psg</c> (optionally connected
    /// to an existing node), and syncs to <c>client.db</c> / <c>game.db</c> if configured.
    /// </summary>
    public SandboxRecipeResult CreateCustomKeystone(
        CustomKeystoneRequest request,
        ServerPassiveSyncService? serverPassiveSync = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            _assets.Workspace.EnsureWritesAllowed();

            string name = InputSanitizer.EnsureRequiredId(request.Name, nameof(request.Name));
            string statId = InputSanitizer.EnsureRequiredId(request.StatId, nameof(request.StatId));
            string psgPath = _assets.Workspace.NormalizeVirtualPath(
                string.IsNullOrWhiteSpace(request.PsgPath) ? "metadata/passiveskillgraph.psg" : request.PsgPath);

            if (request.GroupX.HasValue)
            {
                InputSanitizer.EnsureFinite(request.GroupX.Value, nameof(request.GroupX));
            }

            if (request.GroupY.HasValue)
            {
                InputSanitizer.EnsureFinite(request.GroupY.Value, nameof(request.GroupY));
            }

            if (_assets.Data.FindStatById(statId) is null)
            {
                return new SandboxRecipeResult(
                    Ok: false,
                    RecipeId: "create_custom_keystone",
                    Summary: $"Unknown stat ID '{statId}'.",
                    MutatedPaths: [],
                    ErrorMessage: $"Unknown stat ID '{statId}' (not found in Stats.datc64).");
            }

            byte[] psgBytes = _assets.Workspace.ReadBytes(psgPath, out _);
            PassiveSkillGraphDocument psgDoc = PassiveSkillGraphCodec.Instance.Parse(psgBytes, psgPath);
            var existingNodeIds = psgDoc.Groups
                .SelectMany(static g => g.Nodes)
                .Select(static n => n.Id)
                .ToHashSet();

            ushort newGraphId = _assets.Data.AllocateFreePassiveSkillGraphId(existingNodeIds);
            bool isAtlas = psgPath.Contains("atlas", StringComparison.OrdinalIgnoreCase);

            // Capture undo watermark so all edits (PassiveSkills.datc64 + .psg) collapse into
            // a single atomic undoable transaction and roll back completely if any step fails.
            int startUndoCount = _assets.Session.Transactions.UndoCount;

            // 1. Create Keystone row in Data/PassiveSkills.datc64
            AssetOperationResult<PassiveSkillEffectInfo?> ensureRes = _assets.Data.EnsurePassiveSkillRowExists(
                newGraphId,
                isAtlasSkill: isAtlas,
                customName: name,
                dryRun: false,
                isKeystone: true);
            if (!ensureRes.Ok)
            {
                _assets.Session.Transactions.RollbackSince(_assets.Workspace, startUndoCount);
                return new SandboxRecipeResult(
                    Ok: false,
                    RecipeId: "create_custom_keystone",
                    Summary: $"Failed to create PassiveSkills row: {ensureRes.ErrorMessage}",
                    MutatedPaths: [],
                    ErrorMessage: ensureRes.ErrorMessage);
            }

            // 2. Apply chosen Name + Stat + Value via DataTableService
            AssetOperationResult<PassiveSkillEffectInfo> updateRes = _assets.Data.UpdatePassiveSkillEffect(
                new PassiveSkillEffectUpdateRequest(
                    newGraphId,
                    name,
                    [new PassiveStatEditItem(statId, request.StatValue)]));
            if (!updateRes.Ok || updateRes.Data is null)
            {
                _assets.Session.Transactions.RollbackSince(_assets.Workspace, startUndoCount);
                _assets.Graph.InvalidatePassiveSkillMetadataCache();
                return new SandboxRecipeResult(
                    Ok: false,
                    RecipeId: "create_custom_keystone",
                    Summary: $"Failed to apply keystone stat: {updateRes.ErrorMessage}",
                    MutatedPaths: [],
                    ErrorMessage: updateRes.ErrorMessage);
            }

            // 3. Add group + node to PassiveSkillGraph.psg (and optional bidirectional edge)
            float gx = request.GroupX ?? 0f;
            float gy = request.GroupY ?? 0f;
            if (!request.GroupX.HasValue && !request.GroupY.HasValue && psgDoc.Groups.Count > 0)
            {
                PassiveSkillGraphGroup anchor = request.ConnectToNodeId.HasValue
                    ? psgDoc.Groups.FirstOrDefault(g => g.Nodes.Any(n => n.Id == request.ConnectToNodeId.Value)) ?? psgDoc.Groups[^1]
                    : psgDoc.Groups[^1];
                gx = anchor.X + 240f;
                gy = anchor.Y;
            }

            var groups = psgDoc.Groups.ToList();
            var newNodeConnections = new List<uint>();
            if (request.ConnectToNodeId.HasValue && existingNodeIds.Contains(request.ConnectToNodeId.Value))
            {
                uint targetId = request.ConnectToNodeId.Value;
                newNodeConnections.Add(targetId);
                for (int gi = 0; gi < groups.Count; gi++)
                {
                    var nodes = groups[gi].Nodes;
                    for (int ni = 0; ni < nodes.Count; ni++)
                    {
                        if (nodes[ni].Id == targetId && !nodes[ni].Connections.Contains(newGraphId))
                        {
                            var copy = nodes.ToList();
                            copy[ni] = nodes[ni] with { Connections = [.. nodes[ni].Connections, newGraphId] };
                            groups[gi] = groups[gi] with { Nodes = copy };
                            break;
                        }
                    }
                }
            }

            var newNode = new PassiveSkillGraphNode(newGraphId, Orbit: 0u, OrbitIndex: 0u, newNodeConnections);
            groups.Add(new PassiveSkillGraphGroup(gx, gy, Association: 0u, BackgroundOverride: 0u, JewelPositionReference: 0, [newNode]));

            PassiveSkillGraphDocument updatedDoc = psgDoc with { Groups = groups };
            var psgDiff = new SemanticDiff(
                $"Recipe: Created custom keystone '{name}' (#{newGraphId}) in {psgPath}.",
                [
                    new SemanticDiffEntry("added", $"{DataTableService.PassiveSkillsDatPath}:#{newGraphId}", null, $"{name} ({statId}={request.StatValue})"),
                    new SemanticDiffEntry("added", $"node:{newGraphId}", null, $"{name} ({statId}={request.StatValue})"),
                ]);

            AssetOperationResult<PsgInspectResult> psgRes = _assets.Psg.Save(
                psgPath,
                updatedDoc,
                description: $"recipe_custom_keystone:{newGraphId}",
                diff: psgDiff,
                dryRun: false);
            if (!psgRes.Ok)
            {
                _assets.Session.Transactions.RollbackSince(_assets.Workspace, startUndoCount);
                _assets.Graph.InvalidatePassiveSkillMetadataCache();
                return new SandboxRecipeResult(
                    Ok: false,
                    RecipeId: "create_custom_keystone",
                    Summary: $"Failed to update '{psgPath}': {psgRes.ErrorMessage}",
                    MutatedPaths: [],
                    AllocatedPassiveSkillGraphId: newGraphId,
                    ErrorMessage: psgRes.ErrorMessage);
            }

            // Squash PassiveSkills + PSG writes into one atomic undoable transaction (persisted to transactions.json).
            _assets.Session.SquashSince(
                startUndoCount,
                $"recipe_custom_keystone:{newGraphId}",
                psgDiff);

            _assets.Graph.InvalidatePassiveSkillMetadataCache();

            // 4. Optional server DB sync (PassiveSkills row + passive_graph_* topology tables)
            string syncNote = string.Empty;
            if (serverPassiveSync is { IsConfigured: true })
            {
                ServerPassiveSyncResult sync = serverPassiveSync.SyncPassiveSkillEffect(updateRes.Data, allowInsert: true);
                byte[] updatedPsgBytes = _assets.Workspace.ReadBytes(psgPath, out _);
                PassiveSkillGraphDocument updatedPsg = PassiveSkillGraphCodec.Instance.Parse(updatedPsgBytes, psgPath);
                ServerPassiveGraphSyncResult graphSync = serverPassiveSync.SyncGraphToServerDb(
                    psgPath,
                    updatedPsg,
                    updatedPsgBytes,
                    id => _assets.Data.GetPassiveSkillEffect(id));

                syncNote = sync.Synced && graphSync.Synced
                    ? " Synced passive skill & graph to server client.db."
                    : sync.Synced
                        ? " Synced to server DB."
                        : $" Server DB sync skipped: {sync.Message}";
            }

            string statLine = _assets.StatDescriptions.FormatStat(statId, request.StatValue);
            return new SandboxRecipeResult(
                Ok: true,
                RecipeId: "create_custom_keystone",
                Summary: $"Created Keystone '{name}' (#{newGraphId}): {statLine}.{syncNote}",
                MutatedPaths: [DataTableService.PassiveSkillsDatPath, psgPath],
                AllocatedPassiveSkillGraphId: newGraphId);
        }
        catch (Exception ex)
        {
            return new SandboxRecipeResult(
                Ok: false,
                RecipeId: "create_custom_keystone",
                Summary: $"Create Custom Keystone failed: {ex.Message}",
                MutatedPaths: [],
                ErrorMessage: ex.Message);
        }
    }

    /// <summary>
    /// Scales an existing passive skill's stats by <see cref="BuffPassiveSkillRequest.Multiplier"/>
    /// and adds <see cref="BuffPassiveSkillRequest.FlatBonus"/> (plus an optional extra stat),
    /// persisting cleanly through <see cref="DataTableService"/> and optional <see cref="ServerPassiveSyncService"/>.
    /// </summary>
    public SandboxRecipeResult BuffPassiveSkill(
        BuffPassiveSkillRequest request,
        ServerPassiveSyncService? serverPassiveSync = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            _assets.Workspace.EnsureWritesAllowed();
            if (!double.IsFinite(request.Multiplier) || request.Multiplier <= 0)
            {
                return new SandboxRecipeResult(
                    Ok: false,
                    RecipeId: "buff_passive_skill",
                    Summary: $"Invalid multiplier '{request.Multiplier}': must be a finite number greater than 0.",
                    MutatedPaths: [],
                    ErrorMessage: $"Multiplier must be finite and > 0 (got {request.Multiplier}).");
            }

            PassiveSkillEffectInfo? existing = _assets.Data.GetPassiveSkillEffect(request.PassiveSkillGraphId);
            if (existing is null)
            {
                return new SandboxRecipeResult(
                    Ok: false,
                    RecipeId: "buff_passive_skill",
                    Summary: $"Passive skill #{request.PassiveSkillGraphId} not found.",
                    MutatedPaths: [],
                    ErrorMessage: $"No PassiveSkills.datc64 row matches PassiveSkillGraphId {request.PassiveSkillGraphId}.");
            }

            var updatedStats = new List<PassiveStatEditItem>(existing.Stats.Count + 1);
            foreach (PassiveStatValue stat in existing.Stats)
            {
                double scaled = Math.Round(stat.Value * request.Multiplier) + request.FlatBonus;
                if (!double.IsFinite(scaled) || scaled > int.MaxValue || scaled < int.MinValue)
                {
                    return new SandboxRecipeResult(
                        Ok: false,
                        RecipeId: "buff_passive_skill",
                        Summary: $"Scaled value for stat '{stat.StatId}' overflows Int32 ({scaled}).",
                        MutatedPaths: [],
                        ErrorMessage: $"Stat '{stat.StatId}' scaled value {scaled} exceeds Int32 range [{int.MinValue}, {int.MaxValue}].");
                }

                updatedStats.Add(new PassiveStatEditItem(stat.StatId, (int)scaled));
            }

            if (!string.IsNullOrWhiteSpace(request.ExtraStatId) && updatedStats.Count < existing.MaxStatSlots)
            {
                string extraId = InputSanitizer.EnsureRequiredId(request.ExtraStatId, nameof(request.ExtraStatId));
                updatedStats.Add(new PassiveStatEditItem(extraId, request.ExtraStatValue));
            }

            AssetOperationResult<PassiveSkillEffectInfo> res = _assets.Data.UpdatePassiveSkillEffect(
                new PassiveSkillEffectUpdateRequest(existing.PassiveSkillGraphId, existing.Name, updatedStats));
            if (!res.Ok || res.Data is null)
            {
                return new SandboxRecipeResult(
                    Ok: false,
                    RecipeId: "buff_passive_skill",
                    Summary: $"Buff Passive failed: {res.ErrorMessage}",
                    MutatedPaths: [],
                    ErrorMessage: res.ErrorMessage);
            }

            _assets.Graph.InvalidatePassiveSkillMetadataCache();

            string syncNote = string.Empty;
            if (serverPassiveSync is { IsConfigured: true })
            {
                ServerPassiveSyncResult sync = serverPassiveSync.SyncPassiveSkillEffect(res.Data);
                syncNote = sync.Synced ? " Synced to server DB." : $" Server DB sync note: {sync.Message}";
            }

            return new SandboxRecipeResult(
                Ok: true,
                RecipeId: "buff_passive_skill",
                Summary: $"Buffed '{res.Data.Name}' (#{res.Data.PassiveSkillGraphId}) ({res.Data.Stats.Count} stat(s)).{syncNote}",
                MutatedPaths: [DataTableService.PassiveSkillsDatPath],
                AllocatedPassiveSkillGraphId: res.Data.PassiveSkillGraphId);
        }
        catch (Exception ex)
        {
            return new SandboxRecipeResult(
                Ok: false,
                RecipeId: "buff_passive_skill",
                Summary: $"Buff Passive failed: {ex.Message}",
                MutatedPaths: [],
                ErrorMessage: ex.Message);
        }
    }

    /// <summary>
    /// Stages a custom loading screen override (optional raw DDS/image bytes) and records a valid
    /// <c>mod.json</c> entry so the override is immediately tracked and passes preflight.
    /// </summary>
    public SandboxRecipeResult SwapLoadingScreen(SwapLoadingScreenRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            _assets.Workspace.EnsureWritesAllowed();
            string targetPath = _assets.Workspace.NormalizeVirtualPath(
                string.IsNullOrWhiteSpace(request.TargetVirtualPath)
                    ? "art/textures/interface/loadingscreens/loadingscreen.dds"
                    : request.TargetVirtualPath);

            string modName = string.IsNullOrWhiteSpace(request.ModName)
                ? "Custom Loading Screen"
                : InputSanitizer.EnsureRequiredId(request.ModName, nameof(request.ModName));

            string targetExt = Path.GetExtension(targetPath).ToLowerInvariant();
            if (request.ImageBytes is { Length: > 0 } && targetExt == ".dds")
            {
                DdsDetailedInfo ddsInfo = DdsInspectionService.Inspect(request.ImageBytes);
                if (!ddsInfo.Header.IsValid)
                {
                    return new SandboxRecipeResult(
                        Ok: false,
                        RecipeId: "swap_loading_screen",
                        Summary: $"Invalid DDS payload for '{targetPath}' ({request.ImageBytes.Length} byte(s)).",
                        MutatedPaths: [],
                        ErrorMessage: $"DDS001: Invalid DDS header for '{targetPath}' ({request.ImageBytes.Length} byte(s)).");
                }
            }

            int startUndoCount = _assets.Session.Transactions.UndoCount;
            var mutated = new List<string>();
            var diffChanges = new List<SemanticDiffEntry>();

            if (request.ImageBytes is { Length: > 0 })
            {
                var binDiff = new SemanticDiff(
                    $"Staged custom loading screen override '{targetPath}' ({request.ImageBytes.Length} bytes).",
                    [new SemanticDiffEntry("modified", targetPath, null, $"{request.ImageBytes.Length} bytes")]);
                AssetOperationResult<string> binRes = _assets.Session.CommitSingleFile(
                    targetPath,
                    request.ImageBytes,
                    "recipe_swap_loading_screen",
                    binDiff,
                    [],
                    targetPath,
                    dryRun: false);
                if (!binRes.Ok)
                {
                    return new SandboxRecipeResult(
                        Ok: false,
                        RecipeId: "swap_loading_screen",
                        Summary: $"Failed to stage loading screen asset: {binRes.ErrorMessage}",
                        MutatedPaths: [],
                        ErrorMessage: binRes.ErrorMessage);
                }

                mutated.Add(targetPath);
                diffChanges.AddRange(binDiff.Changes);
            }

            // Update or create mod.json with a clean loadingScreenOverrides entry.
            const string modJsonPath = "mod.json";
            JsonObject rootObj;
            if (_assets.Workspace.TryReadBytes(modJsonPath, out byte[] existingJson, out _))
            {
                string raw = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(existingJson));
                rootObj = JsonNode.Parse(raw) as JsonObject ?? new JsonObject();
            }
            else
            {
                rootObj = new JsonObject
                {
                    ["name"] = modName,
                    ["version"] = "1.0.0",
                };
            }

            if (rootObj["loadingScreenOverrides"] is not JsonArray overridesArr)
            {
                overridesArr = new JsonArray();
                rootObj["loadingScreenOverrides"] = overridesArr;
            }

            // Replace existing entry for the same target path if present.
            for (int i = overridesArr.Count - 1; i >= 0; i--)
            {
                if (overridesArr[i] is JsonObject existingEntry
                    && string.Equals(existingEntry["target"]?.GetValue<string>(), targetPath, StringComparison.OrdinalIgnoreCase))
                {
                    overridesArr.RemoveAt(i);
                }
            }

            var entryObj = new JsonObject
            {
                ["target"] = targetPath,
                ["stagedAsset"] = request.ImageBytes is { Length: > 0 },
                ["notes"] = string.IsNullOrWhiteSpace(request.Notes) ? "Created via Sandbox Recipe" : request.Notes.Trim(),
            };
            overridesArr.Add(entryObj);

            string formattedJson = rootObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            AssetOperationResult<AssetReadResult> patchRes = _assets.PatchAsset(
                modJsonPath,
                new AssetPatchRequest(Text: formattedJson),
                dryRun: false);
            if (!patchRes.Ok)
            {
                _assets.Session.Transactions.RollbackSince(_assets.Workspace, startUndoCount);
                return new SandboxRecipeResult(
                    Ok: false,
                    RecipeId: "swap_loading_screen",
                    Summary: $"Failed to update mod.json: {patchRes.ErrorMessage}",
                    MutatedPaths: [],
                    ErrorMessage: patchRes.ErrorMessage);
            }

            mutated.Add(modJsonPath);
            if (patchRes.Diff is not null)
            {
                diffChanges.AddRange(patchRes.Diff.Changes);
            }

            if (_assets.Session.Transactions.UndoCount > startUndoCount + 1)
            {
                var combinedDiff = new SemanticDiff(
                    $"Recipe: Swapped loading screen '{targetPath}' and updated mod.json.",
                    diffChanges);
                _assets.Session.SquashSince(startUndoCount, "recipe_swap_loading_screen", combinedDiff);
            }

            return new SandboxRecipeResult(
                Ok: true,
                RecipeId: "swap_loading_screen",
                Summary: request.ImageBytes is { Length: > 0 }
                    ? $"Staged loading screen override '{targetPath}' and updated mod.json."
                    : $"Added loading screen override entry for '{targetPath}' to mod.json.",
                MutatedPaths: mutated);
        }
        catch (Exception ex)
        {
            return new SandboxRecipeResult(
                Ok: false,
                RecipeId: "swap_loading_screen",
                Summary: $"Swap Loading Screen failed: {ex.Message}",
                MutatedPaths: [],
                ErrorMessage: ex.Message);
        }
    }
}

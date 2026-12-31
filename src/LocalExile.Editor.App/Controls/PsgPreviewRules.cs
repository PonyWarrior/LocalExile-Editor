using LocalExile.Editor.App.ViewModels;

namespace LocalExile.Editor.App.Controls;

/// <summary>
/// Pure-logic rules for authentic 1:1 PoE In-Game Passive Tree &amp; Atlas Tree preview rendering:
/// node visibility, connector filtering, group background tier resolution, and sprite lookup.
/// </summary>
public static class PsgPreviewRules
{
    public const string AtlasBackgroundPath = "Art/Textures/Interface/2D/2DArt/UIImages/InGame/AtlasScreen/AtlasPassiveBackground.dds";
    public const string AtlasStartSprite = "Art/2DArt/UIImages/InGame/AtlasScreen/AtlasPassiveSkillScreenStart";

    // Fixed stock PoE Atlas passive tree world bounds so adding peripheral nodes never shifts/stretches the backdrop.
    public const double AtlasBackdropWorldMinX = -6000.0;
    public const double AtlasBackdropWorldMaxX = 6000.0;
    public const double AtlasBackdropWorldMinY = -10250.0;
    public const double AtlasBackdropWorldMaxY = 250.0;

    /// <summary>
    /// Computes the world-space rectangle for the Atlas tree backdrop anchored to fixed stock Atlas bounds.
    /// </summary>
    public static (double WorldX, double WorldY, double WorldWidth, double WorldHeight) ComputeAtlasBackdropWorldRect(
        int bitmapPixelWidth,
        int bitmapPixelHeight)
    {
        double aspect = (double)Math.Max(1, bitmapPixelWidth) / Math.Max(1, bitmapPixelHeight);
        double spanW = AtlasBackdropWorldMaxX - AtlasBackdropWorldMinX;
        double spanH = AtlasBackdropWorldMaxY - AtlasBackdropWorldMinY;
        double bgW = Math.Max(spanW, spanH * aspect);
        double bgH = bgW / aspect;
        double centerX = (AtlasBackdropWorldMinX + AtlasBackdropWorldMaxX) * 0.5;
        double centerY = (AtlasBackdropWorldMinY + AtlasBackdropWorldMaxY) * 0.5;
        return (centerX - (bgW * 0.5), centerY - (bgH * 0.5), bgW, bgH);
    }

    public const string PassiveGroupSmallSprite = "Art/2DArt/UIImages/InGame/PassiveSkillScreenGroupBackgroundSmall";
    public const string PassiveGroupMediumSprite = "Art/2DArt/UIImages/InGame/PassiveSkillScreenGroupBackgroundMedium";
    public const string PassiveGroupLargeHalfSprite = "Art/2DArt/UIImages/InGame/PassiveSkillScreenGroupBackgroundLargeHalf";

    public const string AtlasGroupSmallSprite = "Art/2DArt/UIImages/InGame/AtlasScreen/AtlasPassiveSkillScreenGroupBackgroundSmall";
    public const string AtlasGroupMediumSprite = "Art/2DArt/UIImages/InGame/AtlasScreen/AtlasPassiveSkillScreenGroupBackgroundMedium";
    public const string AtlasGroupLargeSprite = "Art/2DArt/UIImages/InGame/AtlasScreen/AtlasPassiveSkillScreenGroupBackgroundLarge";
    public const string AtlasGroupSmallBlankSprite = "Art/2DArt/UIImages/InGame/AtlasScreen/AtlasPassiveSkillScreenGroupBackgroundSmallBlank";
    public const string AtlasGroupMediumBlankSprite = "Art/2DArt/UIImages/InGame/AtlasScreen/AtlasPassiveSkillScreenGroupBackgroundMediumBlank";
    public const string AtlasGroupLargeBlankSprite = "Art/2DArt/UIImages/InGame/AtlasScreen/AtlasPassiveSkillScreenGroupBackgroundLargeBlank";

    public const string StartNodeInactiveSprite = "Art/2DArt/UIImages/InGame/PassiveSkillScreenStartNodeBackgroundInactive";

    public const string PassiveFrameSmallNormal = "Art/2DArt/UIImages/InGame/PassiveSkillScreenPassiveFrameNormal";
    public const string PassiveFrameSmallActive = "Art/2DArt/UIImages/InGame/PassiveSkillScreenPassiveFrameActive";
    public const string PassiveFrameNotableNormal = "Art/2DArt/UIImages/InGame/PassiveSkillScreenNotableFrameNormal";
    public const string PassiveFrameNotableActive = "Art/2DArt/UIImages/InGame/PassiveSkillScreenNotableFrameActive";
    public const string PassiveFrameKeystoneNormal = "Art/2DArt/UIImages/InGame/PassiveSkillScreenKeystoneFrameNormal";
    public const string PassiveFrameKeystoneActive = "Art/2DArt/UIImages/InGame/PassiveSkillScreenKeystoneFrameActive";
    public const string PassiveFrameJewelNormal = "Art/2DArt/UIImages/InGame/PassiveSkillScreenJewelSocketNormal";
    public const string PassiveFrameJewelActive = "Art/2DArt/UIImages/InGame/PassiveSkillScreenJewelSocketActive";

    public const string AscendancyFrameSmallNormal = "Art/2DArt/UIImages/InGame/PassiveSkillScreenAscendancyFrameSmallNormal";
    public const string AscendancyFrameSmallActive = "Art/2DArt/UIImages/InGame/PassiveSkillScreenAscendancyFrameSmallAllocated";
    public const string AscendancyFrameLargeNormal = "Art/2DArt/UIImages/InGame/PassiveSkillScreenAscendancyFrameLargeNormal";
    public const string AscendancyFrameLargeActive = "Art/2DArt/UIImages/InGame/PassiveSkillScreenAscendancyFrameLargeAllocated";

    public const string AtlasFrameSmallNormal = "Art/2DArt/UIImages/InGame/AtlasScreen/PassiveSkillScreenPassiveFrameNormal";
    public const string AtlasFrameSmallActive = "Art/2DArt/UIImages/InGame/AtlasScreen/PassiveSkillScreenPassiveFrameActive";
    public const string AtlasFrameNotableNormal = "Art/2DArt/UIImages/InGame/AtlasScreen/AtlasPassiveSkillScreenNotableFrameNormal";
    public const string AtlasFrameNotableActive = "Art/2DArt/UIImages/InGame/AtlasScreen/AtlasPassiveSkillScreenNotableFrameActive";
    public const string AtlasFrameKeystoneNormal = "Art/2DArt/UIImages/InGame/AtlasScreen/AtlasPassiveSkillScreenKeystoneFrameNormal";
    public const string AtlasFrameKeystoneActive = "Art/2DArt/UIImages/InGame/AtlasScreen/AtlasPassiveSkillScreenKeystoneFrameActive";

    /// <summary>
    /// Maps a PoE class display name (from toolbar selector) to its <c>Classes/{Key}</c> folder key.
    /// </summary>
    public static string? MapPreviewClassToKey(string? className) => className?.Trim().ToLowerInvariant() switch
    {
        "witch" or "int" => "Int",
        "marauder" or "str" => "Str",
        "ranger" or "dex" => "Dex",
        "duelist" or "strdex" => "StrDex",
        "templar" or "strint" => "StrInt",
        "shadow" or "dexint" or "six" => "DexInt",
        "scion" or "strdexint" or "seven" => "StrDexInt",
        _ => null,
    };

    /// <summary>
    /// Returns the UI sprite path for an active class start portrait medallion.
    /// </summary>
    public static string? GetClassStartActiveSprite(string? classStartKey)
        => string.IsNullOrWhiteSpace(classStartKey)
            ? null
            : $"Art/2DArt/UIImages/InGame/Classes/{classStartKey}/PassiveSkillScreenStartNodeBackground";

    /// <summary>
    /// Determines whether a node should be rendered in In-Game Preview mode.
    /// Hides anoint-only Blight nodes and cluster-jewel proxy/expansion placeholders that PoE hides on the normal tree.
    /// </summary>
    public static bool ShouldShowNodeInGamePreview(GraphNodeViewModel node)
    {
        if (node.IsAnointmentOnly || node.IsProxy || node.IsExpansion)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Determines whether a connector between two nodes should be rendered in In-Game Preview mode.
    /// Matches PoE's renderer: no connectors to hidden nodes, no connectors through Mastery centers,
    /// and no cross-boundary connectors between main tree (e.g. Class Start) and Ascendancy nodes.
    /// </summary>
    public static bool ShouldDrawConnectorInGamePreview(GraphNodeViewModel src, GraphNodeViewModel dst)
    {
        if (!ShouldShowNodeInGamePreview(src) || !ShouldShowNodeInGamePreview(dst))
        {
            return false;
        }

        if (src.IsMastery || dst.IsMastery)
        {
            return false;
        }

        if (src.IsAscendancy != dst.IsAscendancy)
        {
            return false;
        }

        if (src.IsAscendancy
            && !string.IsNullOrWhiteSpace(src.AscendancyId)
            && !string.IsNullOrWhiteSpace(dst.AscendancyId)
            && !string.Equals(src.AscendancyId, dst.AscendancyId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Resolves the PoE group background medallion tier (0 = none, 1 = Small, 2 = Medium, 3 = Large/LargeHalf,
    /// 4..6 = Atlas extended backgrounds).
    /// When <c>BackgroundOverride == 0</c>, PoE auto-infers tier 1/2/3 from the group's max orbit in {1, 2, 3},
    /// skipping Class Start and Ascendancy groups.
    /// </summary>
    public static int ResolveGroupBackgroundTier(
        GraphGroupViewModel group,
        IReadOnlyList<GraphNodeViewModel> groupNodes)
    {
        if (groupNodes.Count == 0)
        {
            return 0;
        }

        bool hasVisibleNode = false;
        bool allAscendancy = true;
        int maxWheelOrbit = 0;

        for (int i = 0; i < groupNodes.Count; i++)
        {
            GraphNodeViewModel n = groupNodes[i];
            if (!ShouldShowNodeInGamePreview(n))
            {
                continue;
            }

            hasVisibleNode = true;

            // Class Start groups render their Class Start medallion instead of PSGroupBackground1/2/3.
            if (n.IsClassStart)
            {
                return 0;
            }

            if (!n.IsAscendancy)
            {
                allAscendancy = false;
            }

            if (n.Orbit is >= 1 and <= 3 && n.Orbit > maxWheelOrbit)
            {
                maxWheelOrbit = n.Orbit;
            }
        }

        if (!hasVisibleNode || allAscendancy)
        {
            return 0;
        }

        if (group.BackgroundOverride > 0)
        {
            return (int)group.BackgroundOverride;
        }

        return maxWheelOrbit;
    }

    /// <summary>
    /// Resolves the UI sprite name and mirror flag for a group background tier.
    /// Passive LargeHalf is vertically mirrored to form a full circle; Atlas Large is already a full circle.
    /// </summary>
    public static (string? SpriteName, bool MirrorBottom) ResolveGroupBackgroundSpriteSpec(int bgTier, bool isAtlas)
    {
        if (bgTier <= 0)
        {
            return (null, false);
        }

        if (isAtlas)
        {
            return bgTier switch
            {
                1 => (AtlasGroupSmallSprite, false),
                2 => (AtlasGroupMediumSprite, false),
                3 => (AtlasGroupLargeSprite, false),
                4 => (AtlasGroupSmallBlankSprite, false),
                5 => (AtlasGroupMediumBlankSprite, false),
                6 => (AtlasGroupLargeBlankSprite, false),
                _ => (AtlasGroupLargeSprite, false),
            };
        }

        return bgTier switch
        {
            1 => (PassiveGroupSmallSprite, false),
            2 => (PassiveGroupMediumSprite, false),
            _ => (PassiveGroupLargeHalfSprite, true),
        };
    }

    /// <summary>
    /// Resolves the UI frame sprite name for a node in In-Game Preview mode.
    /// Mastery centers and Class Start nodes return null (they render their own dedicated art).
    /// </summary>
    public static string? ResolveNodeFrameSpriteName(GraphNodeViewModel node, bool isAtlas)
    {
        if (node.IsMastery || node.IsClassStart)
        {
            return null;
        }

        bool active = node.IsSelected;

        if (node.IsAscendancy)
        {
            bool isLarge = node.IsNotable || node.IsKeystone || node.IsAscendancyStartingNode;
            return isLarge
                ? (active ? AscendancyFrameLargeActive : AscendancyFrameLargeNormal)
                : (active ? AscendancyFrameSmallActive : AscendancyFrameSmallNormal);
        }

        if (isAtlas)
        {
            if (node.IsKeystone) return active ? AtlasFrameKeystoneActive : AtlasFrameKeystoneNormal;
            if (node.IsNotable) return active ? AtlasFrameNotableActive : AtlasFrameNotableNormal;
            if (node.IsJewelSocket) return active ? PassiveFrameJewelActive : PassiveFrameJewelNormal;
            return active ? AtlasFrameSmallActive : AtlasFrameSmallNormal;
        }

        if (node.IsKeystone) return active ? PassiveFrameKeystoneActive : PassiveFrameKeystoneNormal;
        if (node.IsNotable) return active ? PassiveFrameNotableActive : PassiveFrameNotableNormal;
        if (node.IsJewelSocket) return active ? PassiveFrameJewelActive : PassiveFrameJewelNormal;
        return active ? PassiveFrameSmallActive : PassiveFrameSmallNormal;
    }

    /// <summary>
    /// Returns the PoE 1:1 world-space icon clip radius and fallback outer radius for each node type.
    /// Matched to PoE's non-4K <c>uiimages1.txt</c> frame dimensions (Small 103px, Notable/Jewel 152px, Keystone 218px).
    /// </summary>
    public static (double IconWorldRadius, double OuterWorldRadius) GetNodeWorldRadii(GraphNodeViewModel node)
    {
        if (node.IsClassStart)
        {
            return (180.0, 263.5);
        }

        if (node.IsMastery)
        {
            return (78.0, 82.0);
        }

        if (node.IsKeystone)
        {
            return (74.0, 109.0);
        }

        if (node.IsNotable || node.IsJewelSocket)
        {
            return (53.0, 76.0);
        }

        if (node.IsAscendancy && node.IsAscendancyStartingNode)
        {
            return (53.0, 76.0);
        }

        return (37.0, 51.5);
    }
}

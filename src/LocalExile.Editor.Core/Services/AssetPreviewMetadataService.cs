using System.Buffers.Binary;
using System.Text;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Client.AssetPipeline.Terrain;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.Core.Services;

public sealed record DdsHeaderInfo(
    bool IsValid,
    uint Width,
    uint Height,
    uint MipCount,
    string FormatName,
    string? FourCc,
    uint? DxgiFormat,
    uint ArraySize,
    int SizeBytes);

public sealed record PngHeaderInfo(
    bool IsValid,
    uint Width,
    uint Height,
    byte BitDepth,
    byte ColorType,
    string FormatName,
    int SizeBytes);

public sealed record GraphAssetPreviewSummary(
    string VirtualPath,
    string Format,
    int NodeCount,
    int EdgeCount,
    int GroupCount,
    string HeaderLine,
    string SummaryText);

/// <summary>
/// Rich asset preview helpers: DDS &amp; PNG header metadata parsing, line-numbered text formatting
/// for <c>.ot</c>/<c>.ao</c>/<c>.act</c>/<c>.txt</c>, and graph node/edge summaries for
/// <c>.psg</c>/<c>.dgr</c>/<c>.tgr</c>.
/// </summary>
public static class AssetPreviewMetadataService
{
    public const uint DdsMagic = 0x20534444u; // "DDS "
    private const uint Dx10FourCc = 0x30315844u; // "DX10"

    public static DdsHeaderInfo ParseDdsHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 128 || BinaryPrimitives.ReadUInt32LittleEndian(bytes[..4]) != DdsMagic)
        {
            return new DdsHeaderInfo(false, 0, 0, 0, "Unknown", null, null, 1, bytes.Length);
        }

        uint height = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4));
        uint width = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(16, 4));
        uint mipCount = Math.Max(1u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4)));
        uint fourCcRaw = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(84, 4));
        uint? dxgi = null;
        uint arraySize = 1u;
        string? fourCcStr = null;
        string formatName;

        if (fourCcRaw == Dx10FourCc && bytes.Length >= 148)
        {
            fourCcStr = "DX10";
            uint dxgiVal = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(128, 4));
            dxgi = dxgiVal;
            arraySize = Math.Max(1u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(140, 4)));
            formatName = $"DXGI {dxgiVal} ({DescribeDxgiFormat(dxgiVal)})";
        }
        else if (fourCcRaw != 0)
        {
            fourCcStr = Encoding.ASCII.GetString(bytes.Slice(84, 4));
            formatName = fourCcStr;
        }
        else
        {
            uint bitCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(88, 4));
            formatName = $"Uncompressed {bitCount}-bit";
        }

        return new DdsHeaderInfo(true, width, height, mipCount, formatName, fourCcStr, dxgi, arraySize, bytes.Length);
    }

    public static PngHeaderInfo ParsePngHeader(ReadOnlySpan<byte> bytes)
    {
        // PNG signature (8 bytes) + IHDR length/type (8 bytes) + IHDR data (13 bytes) = 29 bytes min
        if (bytes.Length < 29
            || bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47
            || bytes[4] != 0x0D || bytes[5] != 0x0A || bytes[6] != 0x1A || bytes[7] != 0x0A
            || bytes[12] != (byte)'I' || bytes[13] != (byte)'H' || bytes[14] != (byte)'D' || bytes[15] != (byte)'R')
        {
            return new PngHeaderInfo(false, 0, 0, 0, 0, "Unknown", bytes.Length);
        }

        uint width = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
        uint height = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
        byte bitDepth = bytes[24];
        byte colorType = bytes[25];
        string colorLabel = colorType switch
        {
            0 => "Grayscale",
            2 => "RGB",
            3 => "Indexed",
            4 => "Grayscale+Alpha",
            6 => "RGBA",
            _ => $"ColorType {colorType}",
        };

        return new PngHeaderInfo(true, width, height, bitDepth, colorType, $"PNG {colorLabel} {bitDepth}-bit", bytes.Length);
    }

    public static string FormatDdsSummary(DdsHeaderInfo info, string source)
    {
        if (!info.IsValid)
        {
            return $"DDS Texture  •  {info.SizeBytes:N0} bytes  •  source={source} (unrecognized header)";
        }

        string arrayPart = info.ArraySize > 1 ? $"  •  Array: {info.ArraySize}" : string.Empty;
        return $"DDS Texture  •  {info.Width}×{info.Height}  •  {info.FormatName}  •  Mips: {info.MipCount}{arrayPart}  •  {info.SizeBytes:N0} bytes  •  source={source}";
    }

    public static string FormatPngSummary(PngHeaderInfo info, string source)
    {
        if (!info.IsValid)
        {
            return $"PNG Image  •  {info.SizeBytes:N0} bytes  •  source={source}";
        }

        return $"PNG Image  •  {info.Width}×{info.Height}  •  {info.FormatName}  •  {info.SizeBytes:N0} bytes  •  source={source}";
    }

    public static string FormatWithLineNumbers(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        string[] lines = normalized.Split('\n');
        int width = Math.Max(3, lines.Length.ToString().Length);
        var sb = new StringBuilder(normalized.Length + (lines.Length * (width + 4)));
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                sb.Append('\n');
            }

            sb.Append((i + 1).ToString().PadLeft(width));
            sb.Append(" | ");
            sb.Append(lines[i]);
        }

        return sb.ToString();
    }

    public static GraphAssetPreviewSummary? TryBuildGraphPreviewSummary(EditorWorkspace workspace, string virtualPath)
    {
        string ext = Path.GetExtension(virtualPath).ToLowerInvariant();
        if (ext is not (".psg" or ".dgr" or ".tgr"))
        {
            return null;
        }

        if (!workspace.TryReadBytes(virtualPath, out byte[] bytes, out string source))
        {
            return null;
        }

        try
        {
            if (ext == ".psg")
            {
                PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(bytes, virtualPath);
                int nodeCount = doc.Groups.Sum(static g => g.Nodes.Count);
                int edgeCount = doc.Groups.Sum(static g => g.Nodes.Sum(static n => n.Connections.Count));
                string header = $"PSG Passive Tree  •  {nodeCount:N0} nodes  •  {edgeCount:N0} edges  •  {doc.Groups.Count:N0} groups  •  {bytes.Length:N0} bytes  •  source={source}";
                var sb = new StringBuilder();
                sb.AppendLine($"Passive Skill Graph (.psg): {virtualPath}");
                sb.AppendLine($"  Source:        {source}");
                sb.AppendLine($"  File Size:     {bytes.Length:N0} bytes");
                sb.AppendLine($"  Groups:        {doc.Groups.Count:N0}");
                sb.AppendLine($"  Nodes:         {nodeCount:N0}");
                sb.AppendLine($"  Connections:   {edgeCount:N0}");
                sb.AppendLine($"  Root Nodes:    {doc.Roots.Count:N0}");
                sb.AppendLine();
                sb.Append("Click 'Open in Graph Editor' to view and edit this passive tree interactively.");
                return new GraphAssetPreviewSummary(virtualPath, "psg", nodeCount, edgeCount, doc.Groups.Count, header, sb.ToString());
            }

            string text = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.DecodeForPath(bytes, virtualPath));
            if (ext is ".dgr" or ".tgr")
            {
                TerrainGraphDocument doc = TerrainGraphCodec.Instance.Parse(bytes, virtualPath);
                int nodeCount = doc.Nodes.Count;
                int edgeCount = doc.Edges.Count;
                string label = ext == ".dgr" ? "DGR Room Graph" : "TGR Topology Graph";
                string fullTitle = ext == ".dgr" ? "Dungeon Room Graph (.dgr)" : "Topology Graph (.tgr)";
                string header = $"{label}  •  {nodeCount:N0} nodes  •  {edgeCount:N0} edges  •  {bytes.Length:N0} bytes  •  source={source}";
                var sb = new StringBuilder();
                sb.AppendLine($"{fullTitle}: {virtualPath}");
                sb.AppendLine($"  Source:        {source}");
                sb.AppendLine($"  File Size:     {bytes.Length:N0} bytes");
                sb.AppendLine($"  Nodes:         {nodeCount:N0}");
                sb.AppendLine($"  Edges:         {edgeCount:N0}");
                sb.AppendLine();
                sb.AppendLine("Click 'Open in Graph Editor' to inspect layout visually.");
                sb.AppendLine();
                sb.Append(FormatWithLineNumbers(text));
                return new GraphAssetPreviewSummary(virtualPath, ext.TrimStart('.'), nodeCount, edgeCount, 0, header, sb.ToString());
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    public static string DescribeDxgiFormat(uint dxgi) => dxgi switch
    {
        28 => "R8G8B8A8_UNORM",
        29 => "R8G8B8A8_UNORM_SRGB",
        71 => "BC1_UNORM",
        72 => "BC1_UNORM_SRGB",
        74 => "BC2_UNORM",
        75 => "BC2_UNORM_SRGB",
        77 => "BC3_UNORM",
        78 => "BC3_UNORM_SRGB",
        80 => "BC4_UNORM",
        83 => "BC5_UNORM",
        87 => "B8G8R8A8_UNORM",
        95 => "BC6H_UF16",
        98 => "BC7_UNORM",
        99 => "BC7_UNORM_SRGB",
        _ => "Other",
    };
}

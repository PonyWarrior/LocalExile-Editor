using System.Text;
using LocalExile.Client.AssetPipeline.Terrain;

namespace LocalExile.Editor.Core.Services;

public sealed record ArmGridCellModel(
    int Row,
    int Col,
    string Kind,
    int? TagIndex,
    string? DictionaryEntry,
    char Glyph);

public sealed record ArmGridPreviewModel(
    string VirtualPath,
    int? Version,
    int Width,
    int Height,
    IReadOnlyList<string> Dictionary,
    IReadOnlyList<ArmGridCellModel> Cells,
    IReadOnlyDictionary<string, int> CellCountsByKind,
    string AsciiPreview);

/// <summary>
/// Builds a 2D room tile grid model and ASCII preview from Path of Exile <c>.arm</c> room layout files.
/// </summary>
public static class ArmGridPreviewService
{
    public static ArmGridPreviewModel BuildPreview(ReadOnlySpan<byte> bytes, string virtualPath)
    {
        RoomFileDocument doc = RoomFileCodec.Instance.Parse(bytes.ToArray(), virtualPath);
        return BuildPreview(doc, virtualPath);
    }

    public static ArmGridPreviewModel BuildPreview(RoomFileDocument doc, string virtualPath)
    {
        ArgumentNullException.ThrowIfNull(doc);
        int height = doc.GridRows.Count;
        int width = doc.GridRows.Count > 0 ? doc.GridRows.Max(static r => r.Cells.Count) : doc.ExpectedWidth;

        var cells = new List<ArmGridCellModel>(width * height);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var ascii = new StringBuilder();

        for (int r = 0; r < doc.GridRows.Count; r++)
        {
            if (r > 0)
            {
                ascii.Append('\n');
            }

            IReadOnlyList<RoomSlotCell> rowCells = doc.GridRows[r].Cells;
            for (int c = 0; c < rowCells.Count; c++)
            {
                RoomSlotCell cell = rowCells[c];
                string kind;
                int? tagIdx = null;
                string? dictEntry = null;
                char glyph;

                switch (cell)
                {
                    case RoomFillSlotCell fill:
                        kind = "f";
                        tagIdx = fill.TagIndex;
                        dictEntry = fill.TagIndex >= 0 && fill.TagIndex < doc.Dictionary.Count
                            ? doc.Dictionary[fill.TagIndex]
                            : null;
                        glyph = fill.TagIndex is >= 0 and <= 9 ? (char)('0' + fill.TagIndex) : '#';
                        break;
                    case RoomSimpleSlotCell simple:
                        kind = simple.Kind;
                        glyph = simple.Kind.ToLowerInvariant() switch
                        {
                            "n" => '.',
                            "s" => 'S',
                            "o" => 'O',
                            _ => '?',
                        };
                        break;
                    default:
                        kind = "k";
                        glyph = 'K';
                        break;
                }

                counts[kind] = counts.TryGetValue(kind, out int existing) ? existing + 1 : 1;
                cells.Add(new ArmGridCellModel(r, c, kind, tagIdx, dictEntry, glyph));
                ascii.Append(glyph);
            }
        }

        return new ArmGridPreviewModel(
            virtualPath,
            doc.Version,
            width,
            height,
            doc.Dictionary,
            cells,
            counts,
            ascii.ToString());
    }
}

using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using LocalExile.Editor.App.ViewModels;

namespace LocalExile.Editor.App.Controls;

/// <summary>
/// High-performance retained-drawing Avalonia graph canvas using <see cref="DrawingContext"/>.
/// Renders full 1,400+ node PoE Passive/Atlas trees (.psg) with arbitrary negative/positive world
/// coordinates, wide zoom (0.02x..8.0x), viewport culling, color-coded node kinds, and crisp
/// zoomed-in labels, as well as box-and-port graphs (.mat, .fxgraph, .dgr, .tgr).
/// </summary>
public sealed class GraphCanvasControl : Control
{
    private const double BoxWidth = 168.0;
    private const double BoxHeight = 56.0;
    private const double BoxHalfHeight = BoxHeight / 2.0;
    private const double SpatialWidth = GraphViewModel.SpatialCardWidth;
    private const double SpatialHeight = GraphViewModel.SpatialCardHeight;
    private const double SpatialHalfWidth = SpatialWidth / 2.0;
    private const double SpatialHalfHeight = SpatialHeight / 2.0;

    private static readonly Typeface UiTypeface = new("Inter, Segoe UI, Arial, sans-serif");
    private static readonly Typeface UiBoldTypeface = new("Inter, Segoe UI, Arial, sans-serif", FontStyle.Normal, FontWeight.SemiBold);

    private static readonly IBrush CanvasBackgroundBrush = new SolidColorBrush(Color.Parse("#0D1117"));
    private static readonly IPen GridPen = new Pen(new SolidColorBrush(Color.Parse("#161D27")), 1.0);
    private static readonly IPen AxisPen = new Pen(new SolidColorBrush(Color.Parse("#212A38")), 1.2);

    // PSG node palettes
    private static readonly IBrush KeystoneFill = new SolidColorBrush(Color.Parse("#D4A017"));
    private static readonly IPen KeystoneStroke = new Pen(new SolidColorBrush(Color.Parse("#FFE680")), 1.8);
    private static readonly IBrush NotableFill = new SolidColorBrush(Color.Parse("#D97706"));
    private static readonly IPen NotableStroke = new Pen(new SolidColorBrush(Color.Parse("#FDE68A")), 1.5);
    private static readonly IBrush JewelFill = new SolidColorBrush(Color.Parse("#0891B2"));
    private static readonly IPen JewelStroke = new Pen(new SolidColorBrush(Color.Parse("#67E8F9")), 1.5);
    private static readonly IBrush MasteryFill = new SolidColorBrush(Color.Parse("#7C3AED"));
    private static readonly IPen MasteryStroke = new Pen(new SolidColorBrush(Color.Parse("#C4B5FD")), 1.5);
    private static readonly IBrush RootFill = new SolidColorBrush(Color.Parse("#16A34A"));
    private static readonly IPen RootStroke = new Pen(new SolidColorBrush(Color.Parse("#86EFAC")), 2.0);
    private static readonly IBrush SmallFill = new SolidColorBrush(Color.Parse("#475569"));
    private static readonly IPen SmallStroke = new Pen(new SolidColorBrush(Color.Parse("#94A3B8")), 1.1);

    // Box node palettes (.mat, .fxgraph, .dgr, .tgr)
    private static readonly IBrush BoxFill = new SolidColorBrush(Color.Parse("#1F2630"));
    private static readonly IBrush BoxSelectedFill = new SolidColorBrush(Color.Parse("#273447"));
    private static readonly IPen BoxBorderPen = new Pen(new SolidColorBrush(Color.Parse("#58A6FF")), 1.6);
    private static readonly IPen BoxMatBorderPen = new Pen(new SolidColorBrush(Color.Parse("#D2A8FF")), 1.8);
    private static readonly IPen BoxTexBorderPen = new Pen(new SolidColorBrush(Color.Parse("#81C995")), 1.6);
    private static readonly IBrush InputPortBrush = new SolidColorBrush(Color.Parse("#58A6FF"));
    private static readonly IBrush OutputPortBrush = new SolidColorBrush(Color.Parse("#81C995"));
    private static readonly IPen PortOutlinePen = new Pen(new SolidColorBrush(Color.Parse("#0D1117")), 1.4);

    // Spatial room-graph palettes (.dgr = teal, .tgr = emerald)
    private static readonly IBrush DgrCardFill = new SolidColorBrush(Color.Parse("#152429"));
    private static readonly IBrush DgrCardSelectedFill = new SolidColorBrush(Color.Parse("#1B363E"));
    private static readonly IBrush DgrAccentBrush = new SolidColorBrush(Color.Parse("#2DD4BF"));
    private static readonly IPen DgrCardBorderPen = new Pen(new SolidColorBrush(Color.Parse("#14B8A6")), 1.6);
    private static readonly IBrush DgrEdgeBrush = new SolidColorBrush(Color.Parse("#38989A"));

    private static readonly IBrush TgrCardFill = new SolidColorBrush(Color.Parse("#14251E"));
    private static readonly IBrush TgrCardSelectedFill = new SolidColorBrush(Color.Parse("#1B392C"));
    private static readonly IBrush TgrAccentBrush = new SolidColorBrush(Color.Parse("#34D399"));
    private static readonly IPen TgrCardBorderPen = new Pen(new SolidColorBrush(Color.Parse("#10B981")), 1.6);
    private static readonly IBrush TgrEdgeBrush = new SolidColorBrush(Color.Parse("#3B9B74"));

    // Selection, search, edge & label brushes
    private static readonly IPen SelectedRingPen = new Pen(new SolidColorBrush(Color.Parse("#F2CC60")), 3.0);
    private static readonly IPen SearchMatchRingPen = new Pen(new SolidColorBrush(Color.Parse("#38BDF8")), 2.4);
    private static readonly IBrush EdgeBrush = new SolidColorBrush(Color.Parse("#4E6E91"));
    private static readonly IBrush SelectedEdgeBrush = new SolidColorBrush(Color.Parse("#F2CC60"));
    private static readonly IBrush BoxEdgeBrush = new SolidColorBrush(Color.Parse("#58A6FF"));
    private static readonly IBrush LabelBgBrush = new SolidColorBrush(Color.Parse("#D8101620"));
    private static readonly IBrush LabelTextBrush = new SolidColorBrush(Color.Parse("#F0F6FC"));
    private static readonly IBrush SubLabelTextBrush = new SolidColorBrush(Color.Parse("#8B949E"));
    private static readonly IBrush EdgeLabelTextBrush = new SolidColorBrush(Color.Parse("#93C5FD"));

    private GraphViewModel? _vm;
    private bool _isPanning;
    private bool _panStartedWithLeftButton;
    private bool _panStartedWithRightButton;
    private bool _panMoved;
    private Point _panStartPointer;
    private Point _lastPanPoint;
    private GraphNodeViewModel? _draggingNode;
    private Point _dragStartPointer;
    private double _dragStartNodeX;
    private double _dragStartNodeY;
    private bool _nodeMoved;

    public GraphCanvasControl()
    {
        ClipToBounds = true;
        Focusable = true;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        AttachViewModel(DataContext as GraphViewModel);
    }

    private void AttachViewModel(GraphViewModel? vm)
    {
        if (ReferenceEquals(_vm, vm))
        {
            return;
        }

        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.VisualChanged -= OnVmVisualChanged;
        }

        _vm = vm;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnVmPropertyChanged;
            _vm.VisualChanged += OnVmVisualChanged;
            if (Bounds.Width > 32 && Bounds.Height > 32)
            {
                _vm.UpdateViewportSize(Bounds.Width, Bounds.Height);
            }
        }

        InvalidateVisual();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(GraphViewModel.PanX)
            or nameof(GraphViewModel.PanY)
            or nameof(GraphViewModel.Zoom)
            or nameof(GraphViewModel.SelectedNode)
            or nameof(GraphViewModel.LoadedFormat))
        {
            InvalidateVisual();
        }
    }

    private void OnVmVisualChanged(object? sender, EventArgs e)
    {
        InvalidateVisual();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_vm is not null && e.NewSize.Width > 32 && e.NewSize.Height > 32)
        {
            _vm.UpdateViewportSize(e.NewSize.Width, e.NewSize.Height);
        }

        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        context.FillRectangle(CanvasBackgroundBrush, new Rect(0, 0, w, h));

        GraphViewModel? vm = _vm;
        if (vm is null)
        {
            return;
        }

        double zoom = vm.Zoom;
        double panX = vm.PanX;
        double panY = vm.PanY;

        DrawAdaptiveGrid(context, w, h, panX, panY, zoom);

        if (vm.Nodes.Count == 0)
        {
            return;
        }

        bool isPsg = string.Equals(vm.LoadedFormat, "psg", StringComparison.OrdinalIgnoreCase);
        bool isSpatial = string.Equals(vm.LoadedFormat, "dgr", StringComparison.OrdinalIgnoreCase)
            || string.Equals(vm.LoadedFormat, "tgr", StringComparison.OrdinalIgnoreCase);
        if (isPsg)
        {
            RenderPsgGraph(context, vm, w, h, panX, panY, zoom);
        }
        else if (isSpatial)
        {
            RenderSpatialRoomGraph(context, vm, w, h, panX, panY, zoom);
        }
        else
        {
            RenderBoxGraph(context, vm, w, h, panX, panY, zoom);
        }
    }

    private static void DrawAdaptiveGrid(DrawingContext context, double w, double h, double panX, double panY, double zoom)
    {
        // Choose a world grid step so screen spacing stays comfortably between 32 and 160 px.
        double rawStep = 80.0 / Math.Max(zoom, 0.005);
        double mag = Math.Pow(10.0, Math.Floor(Math.Log10(rawStep)));
        double norm = rawStep / mag;
        double worldStep = norm < 2.0 ? mag : norm < 5.0 ? 2.0 * mag : 5.0 * mag;
        double screenStep = worldStep * zoom;
        if (screenStep < 16.0)
        {
            return;
        }

        double startX = panX % screenStep;
        if (startX < 0) startX += screenStep;
        for (double x = startX; x < w; x += screenStep)
        {
            context.DrawLine(GridPen, new Point(x, 0), new Point(x, h));
        }

        double startY = panY % screenStep;
        if (startY < 0) startY += screenStep;
        for (double y = startY; y < h; y += screenStep)
        {
            context.DrawLine(GridPen, new Point(0, y), new Point(w, y));
        }

        // Subtle world origin axes
        if (panX >= 0 && panX <= w)
        {
            context.DrawLine(AxisPen, new Point(panX, 0), new Point(panX, h));
        }

        if (panY >= 0 && panY <= h)
        {
            context.DrawLine(AxisPen, new Point(0, panY), new Point(w, panY));
        }
    }

    private static void RenderPsgGraph(
        DrawingContext context,
        GraphViewModel vm,
        double w,
        double h,
        double panX,
        double panY,
        double zoom)
    {
        string? selectedId = vm.SelectedNode?.Id;
        double edgeThickness = Math.Clamp(2.6 * zoom, 1.0, 3.0);
        var normalEdgePen = new Pen(EdgeBrush, edgeThickness);
        var selectedEdgePen = new Pen(SelectedEdgeBrush, Math.Max(edgeThickness + 1.0, 2.2));

        // 1. Edges (with viewport culling)
        var edges = vm.Edges;
        for (int i = 0; i < edges.Count; i++)
        {
            GraphEdgeViewModel edge = edges[i];
            double sx1 = edge.StartX * zoom + panX;
            double sy1 = edge.StartY * zoom + panY;
            double sx2 = edge.EndX * zoom + panX;
            double sy2 = edge.EndY * zoom + panY;

            if ((sx1 < -20 && sx2 < -20) || (sx1 > w + 20 && sx2 > w + 20)
                || (sy1 < -20 && sy2 < -20) || (sy1 > h + 20 && sy2 > h + 20))
            {
                continue;
            }

            bool isSelectedEdge = selectedId is not null
                && (string.Equals(edge.SourceId, selectedId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(edge.TargetId, selectedId, StringComparison.OrdinalIgnoreCase));

            context.DrawLine(isSelectedEdge ? selectedEdgePen : normalEdgePen, new Point(sx1, sy1), new Point(sx2, sy2));
        }

        // 2. Nodes (small passives first, special nodes on top, selected node last)
        var nodes = vm.Nodes;
        var labeledNodes = new List<(GraphNodeViewModel Node, double Sx, double Sy, double Radius)>();

        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < nodes.Count; i++)
            {
                GraphNodeViewModel node = nodes[i];
                bool isSpecial = !string.Equals(node.Kind, "psg_node", StringComparison.OrdinalIgnoreCase)
                    || node.IsSelected || node.IsSearchMatch;
                if ((pass == 0 && isSpecial) || (pass == 1 && !isSpecial))
                {
                    continue;
                }

                double sx = node.X * zoom + panX;
                double sy = node.Y * zoom + panY;
                double r = GetPsgScreenRadius(node.Kind, zoom);

                if (sx + r < -24 || sx - r > w + 24 || sy + r < -24 || sy - r > h + 24)
                {
                    continue;
                }

                (IBrush fill, IPen stroke) = GetPsgNodeStyle(node.Kind);
                var center = new Point(sx, sy);

                if (node.IsSearchMatch)
                {
                    context.DrawEllipse(null, SearchMatchRingPen, center, r + 5.0, r + 5.0);
                }

                context.DrawEllipse(fill, r >= 3.0 ? stroke : null, center, r, r);

                if (node.IsSelected)
                {
                    context.DrawEllipse(null, SelectedRingPen, center, r + 3.5, r + 3.5);
                }

                bool shouldLabel = node.IsSelected || (node.IsSearchMatch && zoom >= 0.14)
                    || (isSpecial && zoom >= 0.28)
                    || (!isSpecial && zoom >= 0.50);

                if (shouldLabel && labeledNodes.Count < 160)
                {
                    labeledNodes.Add((node, sx, sy, r));
                }
            }
        }

        // 3. Crisp Labels (drawn on top with subtle dark pill backgrounds)
        if (labeledNodes.Count > 0)
        {
            double fontSize = Math.Clamp(11.0 * Math.Sqrt(Math.Max(zoom, 0.35)), 10.0, 14.0);
            for (int i = 0; i < labeledNodes.Count; i++)
            {
                (GraphNodeViewModel node, double sx, double sy, double r) = labeledNodes[i];
                string text = node.Label;
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                if (text.Length > 34)
                {
                    text = text[..33] + "…";
                }

                bool bold = node.IsSelected || node.Kind is "psg_keystone" or "psg_notable" or "psg_root";
                var ft = new FormattedText(
                    text,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    bold ? UiBoldTypeface : UiTypeface,
                    fontSize,
                    node.IsSelected ? SelectedEdgeBrush : LabelTextBrush);

                double tx = sx - (ft.Width / 2.0);
                double ty = sy + r + 4.0;
                var pill = new Rect(tx - 4.0, ty - 1.5, ft.Width + 8.0, ft.Height + 3.0);
                context.FillRectangle(LabelBgBrush, pill, 3.0f);
                context.DrawText(ft, new Point(tx, ty));
            }
        }
    }

    private static void RenderSpatialRoomGraph(
        DrawingContext context,
        GraphViewModel vm,
        double w,
        double h,
        double panX,
        double panY,
        double zoom)
    {
        bool isTgr = string.Equals(vm.LoadedFormat, "tgr", StringComparison.OrdinalIgnoreCase);
        IBrush cardFill = isTgr ? TgrCardFill : DgrCardFill;
        IBrush cardSelectedFill = isTgr ? TgrCardSelectedFill : DgrCardSelectedFill;
        IBrush accentBrush = isTgr ? TgrAccentBrush : DgrAccentBrush;
        IPen cardBorderPen = isTgr ? TgrCardBorderPen : DgrCardBorderPen;
        IBrush spatialEdgeBrush = isTgr ? TgrEdgeBrush : DgrEdgeBrush;
        string formatTag = isTgr ? "TGR" : "DGR";

        double cardW = SpatialWidth * zoom;
        double cardH = SpatialHeight * zoom;
        double edgeThickness = Math.Clamp(2.2 * zoom, 1.3, 3.2);
        var edgePen = new Pen(spatialEdgeBrush, edgeThickness);
        var selectedEdgePen = new Pen(SelectedEdgeBrush, edgeThickness + 1.0);
        string? selectedId = vm.SelectedNode?.Id;

        var nodeLookup = new Dictionary<string, GraphNodeViewModel>(vm.Nodes.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < vm.Nodes.Count; i++)
        {
            nodeLookup[vm.Nodes[i].Id] = vm.Nodes[i];
        }

        // 1. Straight center-to-center lines between spatial room nodes
        for (int i = 0; i < vm.Edges.Count; i++)
        {
            GraphEdgeViewModel edge = vm.Edges[i];
            if (!nodeLookup.TryGetValue(edge.SourceId, out GraphNodeViewModel? src)
                || !nodeLookup.TryGetValue(edge.TargetId, out GraphNodeViewModel? dst))
            {
                continue;
            }

            Point p0 = new((src.X + SpatialHalfWidth) * zoom + panX, (src.Y + SpatialHalfHeight) * zoom + panY);
            Point p1 = new((dst.X + SpatialHalfWidth) * zoom + panX, (dst.Y + SpatialHalfHeight) * zoom + panY);

            if ((p0.X < -24 && p1.X < -24) || (p0.X > w + 24 && p1.X > w + 24)
                || (p0.Y < -24 && p1.Y < -24) || (p0.Y > h + 24 && p1.Y > h + 24))
            {
                continue;
            }

            bool isSelectedEdge = selectedId is not null
                && (string.Equals(edge.SourceId, selectedId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(edge.TargetId, selectedId, StringComparison.OrdinalIgnoreCase));

            context.DrawLine(isSelectedEdge ? selectedEdgePen : edgePen, p0, p1);
        }

        // 2. Spatial room cards (room ID badge, tag/label, and raw world (x, y) coords)
        double cornerR = Math.Clamp(6.0 * zoom, 2.5, 8.0);
        double accentBarW = Math.Clamp(4.0 * zoom, 2.0, 5.0);
        double titleFont = Math.Clamp(12.0 * zoom, 8.5, 14.5);
        double subFont = Math.Clamp(10.0 * zoom, 7.5, 11.5);
        double badgeFont = Math.Clamp(10.0 * zoom, 7.5, 11.5);

        for (int i = 0; i < vm.Nodes.Count; i++)
        {
            GraphNodeViewModel node = vm.Nodes[i];
            double sx = node.X * zoom + panX;
            double sy = node.Y * zoom + panY;

            if (sx + cardW < -24 || sx > w + 24 || sy + cardH < -24 || sy > h + 24)
            {
                continue;
            }

            var rect = new Rect(sx, sy, cardW, cardH);
            IBrush fill = node.IsSelected ? cardSelectedFill : cardFill;
            IPen border = node.IsSelected
                ? SelectedRingPen
                : node.IsSearchMatch
                    ? SearchMatchRingPen
                    : cardBorderPen;

            context.DrawRectangle(fill, border, rect, cornerR, cornerR);

            // Left accent stripe
            var barRect = new Rect(sx + 1.0, sy + 2.0, accentBarW, Math.Max(2.0, cardH - 4.0));
            context.FillRectangle(accentBrush, barRect, 2.0f);

            if (zoom >= 0.22)
            {
                double padLeft = accentBarW + Math.Max(7.0 * zoom, 4.0);
                double padRight = Math.Max(7.0 * zoom, 4.0);

                string idText = $"#{node.Id}";
                var idFt = new FormattedText(
                    idText,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    UiBoldTypeface,
                    badgeFont,
                    accentBrush);

                double idX = sx + cardW - padRight - idFt.Width;
                double topY = sy + Math.Max(7.0 * zoom, 4.0);
                if (idX > sx + padLeft + 24.0)
                {
                    context.DrawText(idFt, new Point(idX, topY));
                }

                double maxTitleW = Math.Max(12.0, (idX - 4.0) - (sx + padLeft));
                var titleFt = new FormattedText(
                    node.Label,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    UiBoldTypeface,
                    titleFont,
                    LabelTextBrush)
                {
                    MaxTextWidth = maxTitleW,
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis,
                };
                context.DrawText(titleFt, new Point(sx + padLeft, topY));

                string coordText = node.HasRawCoords
                    ? $"{formatTag}  •  ({node.RawX.ToString("0", CultureInfo.InvariantCulture)}, {node.RawY.ToString("0", CultureInfo.InvariantCulture)})"
                    : formatTag;
                var subFt = new FormattedText(
                    coordText,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    UiTypeface,
                    subFont,
                    SubLabelTextBrush)
                {
                    MaxTextWidth = Math.Max(12.0, cardW - padLeft - padRight),
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis,
                };
                context.DrawText(subFt, new Point(sx + padLeft, sy + Math.Max(27.0 * zoom, 16.0)));
            }
        }
    }

    private static void RenderBoxGraph(
        DrawingContext context,
        GraphViewModel vm,
        double w,
        double h,
        double panX,
        double panY,
        double zoom)
    {
        double boxW = BoxWidth * zoom;
        double boxH = BoxHeight * zoom;
        double portR = Math.Clamp(5.0 * zoom, 2.5, 6.5);
        double edgeThickness = Math.Clamp(2.2 * zoom, 1.2, 3.2);
        var edgePen = new Pen(BoxEdgeBrush, edgeThickness);
        var selectedEdgePen = new Pen(SelectedEdgeBrush, edgeThickness + 0.8);
        string? selectedId = vm.SelectedNode?.Id;

        // 1. Edges (smooth cubic Bézier between output port on right and input port on left)
        var nodeLookup = new Dictionary<string, GraphNodeViewModel>(vm.Nodes.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < vm.Nodes.Count; i++)
        {
            nodeLookup[vm.Nodes[i].Id] = vm.Nodes[i];
        }

        for (int i = 0; i < vm.Edges.Count; i++)
        {
            GraphEdgeViewModel edge = vm.Edges[i];
            if (!nodeLookup.TryGetValue(edge.SourceId, out GraphNodeViewModel? src)
                || !nodeLookup.TryGetValue(edge.TargetId, out GraphNodeViewModel? dst))
            {
                continue;
            }

            Point p0 = new((src.X + BoxWidth) * zoom + panX, (src.Y + BoxHalfHeight) * zoom + panY);
            Point p3 = new(dst.X * zoom + panX, (dst.Y + BoxHalfHeight) * zoom + panY);

            double dx = Math.Max(40.0 * zoom, Math.Abs(p3.X - p0.X) * 0.45);
            var geom = new StreamGeometry();
            using (StreamGeometryContext sgc = geom.Open())
            {
                sgc.BeginFigure(p0, isFilled: false);
                sgc.CubicBezierTo(new Point(p0.X + dx, p0.Y), new Point(p3.X - dx, p3.Y), p3);
                sgc.EndFigure(isClosed: false);
            }

            bool isSelectedEdge = selectedId is not null
                && (string.Equals(edge.SourceId, selectedId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(edge.TargetId, selectedId, StringComparison.OrdinalIgnoreCase));

            context.DrawGeometry(null, isSelectedEdge ? selectedEdgePen : edgePen, geom);

            if (!string.IsNullOrWhiteSpace(edge.Label) && zoom >= 0.45)
            {
                Point mid = new((p0.X + p3.X) / 2.0, (p0.Y + p3.Y) / 2.0 - 12.0);
                var ft = new FormattedText(
                    edge.Label,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    UiTypeface,
                    Math.Clamp(10.0 * zoom, 9.0, 12.0),
                    EdgeLabelTextBrush);
                context.FillRectangle(LabelBgBrush, new Rect(mid.X - ft.Width / 2.0 - 3, mid.Y - 1, ft.Width + 6, ft.Height + 2), 2.5f);
                context.DrawText(ft, new Point(mid.X - ft.Width / 2.0, mid.Y));
            }
        }

        // 2. Nodes
        double cornerR = Math.Clamp(6.0 * zoom, 2.0, 8.0);
        double titleFont = Math.Clamp(12.0 * zoom, 8.0, 15.0);
        double subFont = Math.Clamp(10.0 * zoom, 7.0, 12.0);

        for (int i = 0; i < vm.Nodes.Count; i++)
        {
            GraphNodeViewModel node = vm.Nodes[i];
            double sx = node.X * zoom + panX;
            double sy = node.Y * zoom + panY;

            if (sx + boxW < -20 || sx > w + 20 || sy + boxH < -20 || sy > h + 20)
            {
                continue;
            }

            var rect = new Rect(sx, sy, boxW, boxH);
            IBrush fill = node.IsSelected ? BoxSelectedFill : BoxFill;
            IPen border = node.IsSelected
                ? SelectedRingPen
                : node.IsSearchMatch
                    ? SearchMatchRingPen
                    : node.Kind switch
                    {
                        "material" => BoxMatBorderPen,
                        "texture_ref" => BoxTexBorderPen,
                        _ => BoxBorderPen,
                    };

            context.DrawRectangle(fill, border, rect, cornerR, cornerR);

            // Left input port & right output port
            context.DrawEllipse(InputPortBrush, PortOutlinePen, new Point(sx, sy + boxH / 2.0), portR, portR);
            context.DrawEllipse(OutputPortBrush, PortOutlinePen, new Point(sx + boxW, sy + boxH / 2.0), portR, portR);

            if (zoom >= 0.30)
            {
                double padX = Math.Max(8.0 * zoom, 5.0);
                double maxTextW = Math.Max(10.0, boxW - (padX * 2.0));
                var titleFt = new FormattedText(
                    node.Label,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    UiBoldTypeface,
                    titleFont,
                    LabelTextBrush)
                {
                    MaxTextWidth = maxTextW,
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis,
                };
                context.DrawText(titleFt, new Point(sx + padX, sy + Math.Max(6.0 * zoom, 4.0)));

                var kindFt = new FormattedText(
                    node.Kind,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    UiTypeface,
                    subFont,
                    SubLabelTextBrush)
                {
                    MaxTextWidth = maxTextW,
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis,
                };
                context.DrawText(kindFt, new Point(sx + padX, sy + Math.Max(26.0 * zoom, 16.0)));
            }
        }
    }

    private static double GetPsgScreenRadius(string kind, double zoom)
    {
        (double worldR, double minR) = kind switch
        {
            "psg_root" => (48.0, 5.5),
            "psg_keystone" => (42.0, 4.6),
            "psg_mastery" => (38.0, 4.0),
            "psg_notable" => (32.0, 3.5),
            "psg_jewel" => (30.0, 3.5),
            _ => (20.0, 2.2),
        };
        return Math.Clamp(worldR * zoom, minR, 44.0);
    }

    private static (IBrush Fill, IPen Stroke) GetPsgNodeStyle(string kind) => kind switch
    {
        "psg_keystone" => (KeystoneFill, KeystoneStroke),
        "psg_notable" => (NotableFill, NotableStroke),
        "psg_jewel" => (JewelFill, JewelStroke),
        "psg_mastery" => (MasteryFill, MasteryStroke),
        "psg_root" => (RootFill, RootStroke),
        _ => (SmallFill, SmallStroke),
    };

    private GraphNodeViewModel? HitTestNode(Point screenPt)
    {
        GraphViewModel? vm = _vm;
        if (vm is null || vm.Nodes.Count == 0)
        {
            return null;
        }

        double zoom = vm.Zoom;
        double panX = vm.PanX;
        double panY = vm.PanY;

        if (string.Equals(vm.LoadedFormat, "psg", StringComparison.OrdinalIgnoreCase))
        {
            GraphNodeViewModel? best = null;
            double bestDistSq = double.MaxValue;
            for (int i = vm.Nodes.Count - 1; i >= 0; i--)
            {
                GraphNodeViewModel node = vm.Nodes[i];
                double sx = node.X * zoom + panX;
                double sy = node.Y * zoom + panY;
                double hitR = Math.Max(GetPsgScreenRadius(node.Kind, zoom) + 5.0, 9.0);
                double dx = screenPt.X - sx;
                double dy = screenPt.Y - sy;
                double d2 = (dx * dx) + (dy * dy);
                if (d2 <= hitR * hitR && d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    best = node;
                }
            }

            return best;
        }

        bool isSpatial = string.Equals(vm.LoadedFormat, "dgr", StringComparison.OrdinalIgnoreCase)
            || string.Equals(vm.LoadedFormat, "tgr", StringComparison.OrdinalIgnoreCase);
        double boxW = (isSpatial ? SpatialWidth : BoxWidth) * zoom;
        double boxH = (isSpatial ? SpatialHeight : BoxHeight) * zoom;
        for (int i = vm.Nodes.Count - 1; i >= 0; i--)
        {
            GraphNodeViewModel node = vm.Nodes[i];
            double sx = node.X * zoom + panX;
            double sy = node.Y * zoom + panY;
            if (screenPt.X >= sx && screenPt.X <= sx + boxW && screenPt.Y >= sy && screenPt.Y <= sy + boxH)
            {
                return node;
            }
        }

        return null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_vm is null)
        {
            return;
        }

        Focus();
        Point pt = e.GetPosition(this);
        PointerPointProperties props = e.GetCurrentPoint(this).Properties;

        if (props.IsMiddleButtonPressed || props.IsRightButtonPressed)
        {
            _isPanning = true;
            _panStartedWithLeftButton = false;
            _panStartedWithRightButton = props.IsRightButtonPressed;
            _panMoved = false;
            _panStartPointer = pt;
            _lastPanPoint = pt;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (props.IsLeftButtonPressed)
        {
            GraphNodeViewModel? hit = HitTestNode(pt);
            if (hit is not null)
            {
                _vm.SelectedNode = hit;
                _draggingNode = hit;
                _dragStartPointer = pt;
                _dragStartNodeX = hit.X;
                _dragStartNodeY = hit.Y;
                _nodeMoved = false;
                e.Pointer.Capture(this);
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            _isPanning = true;
            _panStartedWithLeftButton = true;
            _panMoved = false;
            _panStartPointer = pt;
            _lastPanPoint = pt;
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_vm is null)
        {
            return;
        }

        Point current = e.GetPosition(this);

        if (_draggingNode is not null)
        {
            double dx = (current.X - _dragStartPointer.X) / Math.Max(0.01, _vm.Zoom);
            double dy = (current.Y - _dragStartPointer.Y) / Math.Max(0.01, _vm.Zoom);
            if (Math.Abs(current.X - _dragStartPointer.X) > 2.0 || Math.Abs(current.Y - _dragStartPointer.Y) > 2.0)
            {
                _nodeMoved = true;
                _vm.DragNodeTo(_draggingNode, _dragStartNodeX + dx, _dragStartNodeY + dy);
                InvalidateVisual();
            }

            e.Handled = true;
            return;
        }

        if (_isPanning)
        {
            if (!_panMoved && (Math.Abs(current.X - _panStartPointer.X) > 3.0 || Math.Abs(current.Y - _panStartPointer.Y) > 3.0))
            {
                _panMoved = true;
            }

            _vm.PanBy(current.X - _lastPanPoint.X, current.Y - _lastPanPoint.Y);
            _lastPanPoint = current;
            e.Handled = true;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_draggingNode is not null)
        {
            GraphNodeViewModel node = _draggingNode;
            _draggingNode = null;
            e.Pointer.Capture(null);
            if (_nodeMoved && _vm is not null)
            {
                _vm.CommitNodeMove(node);
            }

            _nodeMoved = false;
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_isPanning)
        {
            bool shouldClearSelection = _panStartedWithLeftButton && !_panMoved;
            bool shouldOpenContextMenu = _panStartedWithRightButton && !_panMoved;
            Point releasePt = e.GetPosition(this);
            _isPanning = false;
            _panStartedWithLeftButton = false;
            _panStartedWithRightButton = false;
            _panMoved = false;
            e.Pointer.Capture(null);
            if (shouldOpenContextMenu && _vm is not null)
            {
                GraphNodeViewModel? hit = HitTestNode(releasePt);
                double worldX = (releasePt.X - _vm.PanX) / Math.Max(0.01, _vm.Zoom);
                double worldY = (releasePt.Y - _vm.PanY) / Math.Max(0.01, _vm.Zoom);
                _vm.PrepareContextMenu(hit, worldX, worldY);
                ContextMenu?.Open(this);
            }
            else if (shouldClearSelection && _vm is not null)
            {
                _vm.ClearSelection();
                InvalidateVisual();
            }

            e.Handled = true;
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _isPanning = false;
        _panStartedWithLeftButton = false;
        _panStartedWithRightButton = false;
        _panMoved = false;
        if (_draggingNode is not null)
        {
            if (_nodeMoved && _vm is not null)
            {
                _vm.DragNodeTo(_draggingNode, _dragStartNodeX, _dragStartNodeY);
            }

            _draggingNode = null;
            _nodeMoved = false;
            InvalidateVisual();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape || _vm is null)
        {
            return;
        }

        if (_draggingNode is not null)
        {
            if (_nodeMoved)
            {
                _vm.DragNodeTo(_draggingNode, _dragStartNodeX, _dragStartNodeY);
            }

            _draggingNode = null;
            _nodeMoved = false;
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_vm.SelectedNode is not null)
        {
            _vm.ClearSelection();
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_vm is null)
        {
            return;
        }

        Point pt = e.GetPosition(this);
        double factor = e.Delta.Y > 0 ? 1.18 : 1.0 / 1.18;
        _vm.ZoomAt(pt.X, pt.Y, factor);
        e.Handled = true;
    }
}

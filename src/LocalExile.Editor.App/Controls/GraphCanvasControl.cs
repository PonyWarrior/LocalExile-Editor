using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Services;

namespace LocalExile.Editor.App.Controls;

/// <summary>
/// High-performance retained-drawing Avalonia graph canvas using <see cref="DrawingContext"/>.
/// Renders full 1,400+ node PoE Passive/Atlas trees (.psg) with arbitrary negative/positive world
/// coordinates, wide zoom (0.02x..8.0x), viewport culling, color-coded node kinds, and crisp
/// zoomed-in labels, as well as ComfyUI/LiteGraph-inspired node-card graphs (.mat, .fxgraph, .dgr, .tgr)
/// with live drag-to-connect wires, smooth cubic Bezier links, edge hit-testing, mini-map, and marquee select.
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
    private const double MiniMapWidth = 180.0;
    private const double MiniMapHeight = 130.0;
    private const double MiniMapMargin = 10.0;
    private const double EdgeHitTolerance = 6.5;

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

    // Box node palettes (.mat, .fxgraph)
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

    // Selection, hover, wire, marquee, mini-map, edge & label brushes
    private static readonly IPen SelectedRingPen = new Pen(new SolidColorBrush(Color.Parse("#F2CC60")), 3.0);
    private static readonly IPen HoveredRingPen = new Pen(new SolidColorBrush(Color.Parse("#38BDF8")), 2.0);
    private static readonly IPen SnapTargetRingPen = new Pen(new SolidColorBrush(Color.Parse("#38BDF8")), 3.2);
    private static readonly IPen SearchMatchRingPen = new Pen(new SolidColorBrush(Color.Parse("#38BDF8")), 2.4);
    private static readonly IBrush EdgeBrush = new SolidColorBrush(Color.Parse("#4E6E91"));
    private static readonly IBrush SelectedEdgeBrush = new SolidColorBrush(Color.Parse("#F2CC60"));
    private static readonly IBrush HoveredEdgeBrush = new SolidColorBrush(Color.Parse("#38BDF8"));
    private static readonly IBrush EdgeGlowBrush = new SolidColorBrush(Color.Parse("#40F2CC60"));
    private static readonly IBrush HoverEdgeGlowBrush = new SolidColorBrush(Color.Parse("#4038BDF8"));
    private static readonly IBrush BoxEdgeBrush = new SolidColorBrush(Color.Parse("#58A6FF"));
    private static readonly IBrush LabelBgBrush = new SolidColorBrush(Color.Parse("#D8101620"));
    private static readonly IBrush LabelTextBrush = new SolidColorBrush(Color.Parse("#F0F6FC"));
    private static readonly IBrush SubLabelTextBrush = new SolidColorBrush(Color.Parse("#8B949E"));
    private static readonly IBrush EdgeLabelTextBrush = new SolidColorBrush(Color.Parse("#93C5FD"));

    private static readonly IBrush HandleGlowBrush = new SolidColorBrush(Color.Parse("#5538BDF8"));
    private static readonly IBrush HandleFillBrush = new SolidColorBrush(Color.Parse("#38BDF8"));
    private static readonly IPen WireGlowPen = new Pen(new SolidColorBrush(Color.Parse("#4438BDF8")), 6.5);
    private static readonly IPen WirePreviewPen = new Pen(new SolidColorBrush(Color.Parse("#38BDF8")), 2.4);
    private static readonly IPen WireSnapGlowPen = new Pen(new SolidColorBrush(Color.Parse("#55F2CC60")), 7.0);
    private static readonly IPen WireSnapPen = new Pen(new SolidColorBrush(Color.Parse("#F2CC60")), 2.8);
    private static readonly IBrush DropBadgeBgBrush = new SolidColorBrush(Color.Parse("#E614202E"));
    private static readonly IPen DropBadgeBorderPen = new Pen(new SolidColorBrush(Color.Parse("#38BDF8")), 1.5);

    private static readonly IBrush MarqueeFillBrush = new SolidColorBrush(Color.Parse("#2238BDF8"));
    private static readonly IPen MarqueeBorderPen = new Pen(new SolidColorBrush(Color.Parse("#38BDF8")), 1.4, DashStyle.Dash);

    private static readonly IBrush MiniMapBgBrush = new SolidColorBrush(Color.Parse("#D80B0F15"));
    private static readonly IPen MiniMapBorderPen = new Pen(new SolidColorBrush(Color.Parse("#303B4B")), 1.0);
    private static readonly IBrush MiniMapViewportFill = new SolidColorBrush(Color.Parse("#2438BDF8"));
    private static readonly IPen MiniMapViewportPen = new Pen(new SolidColorBrush(Color.Parse("#38BDF8")), 1.3);
    private static readonly IBrush MiniMapSelectedDotBrush = new SolidColorBrush(Color.Parse("#F2CC60"));
    private static readonly IBrush MiniMapDefaultDotBrush = new SolidColorBrush(Color.Parse("#64748B"));

    // In-Game Preview palettes & PoE virtual asset paths
    private static readonly IBrush InGameBackdropBrush = new SolidColorBrush(Color.Parse("#080A0E"));
    private static readonly IBrush InGameMedallionBgBrush = new SolidColorBrush(Color.Parse("#141210"));
    private static readonly IBrush InGameEdgeOuterBrush = new SolidColorBrush(Color.Parse("#15110C"));
    private static readonly IBrush InGameEdgeBronzeBrush = new SolidColorBrush(Color.Parse("#5F5342"));
    private static readonly IBrush InGameEdgeGrooveBrush = new SolidColorBrush(Color.Parse("#2A241C"));
    private static readonly IBrush InGameAllocatedGoldBrush = new SolidColorBrush(Color.Parse("#E6B84C"));
    private static readonly IBrush InGameAllocatedGlowBrush = new SolidColorBrush(Color.Parse("#55E6B84C"));
    private static readonly IBrush InGameHoverGoldBrush = new SolidColorBrush(Color.Parse("#F7DF8B"));
    private static readonly IBrush InGameHoverGlowBrush = new SolidColorBrush(Color.Parse("#44F7DF8B"));
    private static readonly IPen InGameSelectedHaloOuterPen = new Pen(new SolidColorBrush(Color.Parse("#55E6B84C")), 7.0);
    private static readonly IPen InGameSelectedHaloPen = new Pen(new SolidColorBrush(Color.Parse("#E6B84C")), 2.6);
    private static readonly IPen InGameFrameBronzePen = new Pen(new SolidColorBrush(Color.Parse("#8C7352")), 2.0);
    private static readonly IPen InGameFrameGoldPen = new Pen(new SolidColorBrush(Color.Parse("#C9A255")), 2.4);
    private static readonly IPen InGameFrameKeystonePen = new Pen(new SolidColorBrush(Color.Parse("#DFB864")), 3.0);
    private static readonly IPen InGameFrameJewelPen = new Pen(new SolidColorBrush(Color.Parse("#5EB5C4")), 2.4);
    private static readonly IPen InGameFrameMasteryPen = new Pen(new SolidColorBrush(Color.Parse("#A78BFA")), 2.2);
    private static readonly IPen InGameFrameRootPen = new Pen(new SolidColorBrush(Color.Parse("#74C69D")), 2.8);
    private static readonly IPen AlignmentGuideRingPen = new Pen(new SolidColorBrush(Color.Parse("#4438BDF8")), 1.1, DashStyle.Dash);
    private static readonly IPen AlignmentGuideCrossPen = new Pen(new SolidColorBrush(Color.Parse("#66F2CC60")), 1.2);
    private static readonly IBrush TooltipBgBrush = new SolidColorBrush(Color.Parse("#EE0D1016"));
    private static readonly IPen TooltipBorderPen = new Pen(new SolidColorBrush(Color.Parse("#B59352")), 1.2);
    private static readonly IBrush TooltipHeaderBrush = new SolidColorBrush(Color.Parse("#F3D283"));
    private static readonly IBrush TooltipMetaBrush = new SolidColorBrush(Color.Parse("#9AA5B4"));

    private const string PassiveBgPath = "Art/Textures/Interface/2D/2DArt/UIImages/InGame/PassiveSkillScreen/Background2.dds";
    private const string PassiveBgFallbackPath = "Art/Textures/Interface/2D/2DArt/UIImages/InGame/PassiveSkillScreen/Background1.dds";

    private GraphViewModel? _vm;
    private GameTextureCache? _textureCache;
    private int _textureInvalidateScheduled;
    private bool _isPanning;
    private bool _panStartedWithLeftButton;
    private bool _panStartedWithRightButton;
    private bool _panMoved;
    private Point _panStartPointer;
    private Point _lastPanPoint;

    private GraphNodeViewModel? _draggingNode;
    private readonly List<(GraphNodeViewModel Node, double StartX, double StartY)> _draggingNodesSnapshot = [];
    private Point _dragStartPointer;
    private bool _nodeMoved;

    private GraphNodeViewModel? _hoveredNode;
    private GraphEdgeViewModel? _hoveredEdge;

    private GraphNodeViewModel? _connectingSourceNode;
    private Point _connectStartScreen;
    private Point _connectPointerScreen;
    private GraphNodeViewModel? _connectTargetNode;

    private bool _isMarqueeSelecting;
    private Point _marqueeStart;
    private Point _marqueeCurrent;

    private bool _isDraggingMiniMap;
    private Rect _miniMapRect;
    private bool _hasMiniMapTransform;
    private double _miniMapWorldMinX;
    private double _miniMapWorldMinY;
    private double _miniMapScale = 1.0;
    private double _miniMapOffsetX;
    private double _miniMapOffsetY;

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

        DisposeTextureCache();

        _vm = vm;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnVmPropertyChanged;
            _vm.VisualChanged += OnVmVisualChanged;
            _textureCache = new GameTextureCache(
                _vm.TryReadAssetBytes,
                ScheduleTextureInvalidate,
                GameTextureCache.DefaultMaxEntries);
            if (Bounds.Width > 32 && Bounds.Height > 32)
            {
                _vm.UpdateViewportSize(Bounds.Width, Bounds.Height);
            }
        }

        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DisposeTextureCache();
    }

    private void DisposeTextureCache()
    {
        GameTextureCache? cache = Interlocked.Exchange(ref _textureCache, null);
        cache?.Dispose();
    }

    private void ScheduleTextureInvalidate()
    {
        if (Interlocked.Exchange(ref _textureInvalidateScheduled, 1) != 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _textureInvalidateScheduled, 0);
            InvalidateVisual();
        }, DispatcherPriority.Render);
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(GraphViewModel.PanX)
            or nameof(GraphViewModel.PanY)
            or nameof(GraphViewModel.Zoom)
            or nameof(GraphViewModel.SelectedNode)
            or nameof(GraphViewModel.SelectedEdge)
            or nameof(GraphViewModel.IsMiniMapVisible)
            or nameof(GraphViewModel.IsInGamePreview)
            or nameof(GraphViewModel.IsInGamePreviewActive)
            or nameof(GraphViewModel.ShowAlignmentGuides)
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

        GraphViewModel? vm = _vm;
        if (vm is null)
        {
            context.FillRectangle(CanvasBackgroundBrush, new Rect(0, 0, w, h));
            return;
        }

        double zoom = vm.Zoom;
        double panX = vm.PanX;
        double panY = vm.PanY;
        bool isPsg = string.Equals(vm.LoadedFormat, "psg", StringComparison.OrdinalIgnoreCase);
        bool inGamePreview = isPsg && vm.IsInGamePreviewActive;

        if (inGamePreview)
        {
            _textureCache ??= new GameTextureCache(
                vm.TryReadAssetBytes,
                ScheduleTextureInvalidate,
                GameTextureCache.DefaultMaxEntries);
            _textureCache.DrainCompleted();
            DrawInGameBackdrop(context, vm, w, h, panX, panY, zoom);
        }
        else
        {
            context.FillRectangle(CanvasBackgroundBrush, new Rect(0, 0, w, h));
            DrawAdaptiveGrid(context, w, h, panX, panY, zoom);
        }

        _hasMiniMapTransform = false;
        if (vm.Nodes.Count == 0)
        {
            return;
        }

        bool isSpatial = string.Equals(vm.LoadedFormat, "dgr", StringComparison.OrdinalIgnoreCase)
            || string.Equals(vm.LoadedFormat, "tgr", StringComparison.OrdinalIgnoreCase);
        if (inGamePreview)
        {
            RenderPsgInGamePreview(context, vm, w, h, panX, panY, zoom);
        }
        else if (isPsg)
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

        if (_connectingSourceNode is not null)
        {
            RenderLiveConnectionWire(context, vm, panX, panY, zoom, isPsg, isSpatial);
        }

        if (_isMarqueeSelecting)
        {
            Rect marquee = NormalizeRect(_marqueeStart, _marqueeCurrent);
            context.DrawRectangle(MarqueeFillBrush, MarqueeBorderPen, marquee);
        }

        if (vm.IsMiniMapVisible && w >= 320.0 && h >= 220.0)
        {
            RenderMiniMap(context, vm, w, h, panX, panY, zoom, isPsg, isSpatial);
        }
    }

    private static void DrawAdaptiveGrid(DrawingContext context, double w, double h, double panX, double panY, double zoom)
    {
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

        if (panX >= 0 && panX <= w)
        {
            context.DrawLine(AxisPen, new Point(panX, 0), new Point(panX, h));
        }

        if (panY >= 0 && panY <= h)
        {
            context.DrawLine(AxisPen, new Point(0, panY), new Point(w, panY));
        }
    }

    private void DrawInGameBackdrop(
        DrawingContext context,
        GraphViewModel vm,
        double w,
        double h,
        double panX,
        double panY,
        double zoom)
    {
        context.FillRectangle(InGameBackdropBrush, new Rect(0, 0, w, h));

        if (_textureCache is null)
        {
            return;
        }

        if (vm.IsAtlasPsg)
        {
            Bitmap? atlasBg = _textureCache.TryGetBitmap(PsgPreviewRules.AtlasBackgroundPath);
            if (atlasBg is not null && vm.Nodes.Count > 0)
            {
                double minX = double.PositiveInfinity;
                double maxX = double.NegativeInfinity;
                double minY = double.PositiveInfinity;
                double maxY = double.NegativeInfinity;
                for (int i = 0; i < vm.Nodes.Count; i++)
                {
                    GraphNodeViewModel n = vm.Nodes[i];
                    if (n.X < minX) minX = n.X;
                    if (n.X > maxX) maxX = n.X;
                    if (n.Y < minY) minY = n.Y;
                    if (n.Y > maxY) maxY = n.Y;
                }

                double spanW = Math.Max(4000.0, (maxX - minX) * 1.18);
                double spanH = Math.Max(4000.0, (maxY - minY) * 1.18);
                double aspect = (double)atlasBg.PixelSize.Width / Math.Max(1, atlasBg.PixelSize.Height);
                double bgW = Math.Max(spanW, spanH * aspect);
                double bgH = bgW / aspect;
                double centerX = (minX + maxX) * 0.5;
                double centerY = (minY + maxY) * 0.5;

                double sx = (centerX - (bgW * 0.5)) * zoom + panX;
                double sy = (centerY - (bgH * 0.5)) * zoom + panY;
                context.DrawImage(atlasBg, new Rect(sx, sy, bgW * zoom, bgH * zoom));
            }

            return;
        }

        Bitmap? tile = _textureCache.TryGetBitmap(PassiveBgPath)
            ?? _textureCache.TryGetBitmap(PassiveBgFallbackPath);
        if (tile is null)
        {
            return;
        }

        double baseTileW = Math.Max(128.0, tile.PixelSize.Width);
        double baseTileH = Math.Max(128.0, tile.PixelSize.Height);
        double tileW = baseTileW * Math.Max(zoom, 0.25);
        double tileH = baseTileH * Math.Max(zoom, 0.25);
        while (tileW < 180.0 || tileH < 180.0)
        {
            tileW *= 2.0;
            tileH *= 2.0;
        }

        double startX = (panX % tileW);
        if (startX > 0) startX -= tileW;
        double startY = (panY % tileH);
        if (startY > 0) startY -= tileH;

        for (double y = startY; y < h; y += tileH)
        {
            for (double x = startX; x < w; x += tileW)
            {
                context.DrawImage(tile, new Rect(x, y, tileW, tileH));
            }
        }
    }

    private void RenderPsgInGamePreview(
        DrawingContext context,
        GraphViewModel vm,
        double w,
        double h,
        double panX,
        double panY,
        double zoom)
    {
        var groupLookup = new Dictionary<int, GraphGroupViewModel>(vm.Groups.Count);
        for (int i = 0; i < vm.Groups.Count; i++)
        {
            GraphGroupViewModel g = vm.Groups[i];
            groupLookup[g.GroupIndex] = g;
        }

        var nodeLookup = new Dictionary<string, GraphNodeViewModel>(vm.Nodes.Count, StringComparer.OrdinalIgnoreCase);
        var groupNodesMap = new Dictionary<int, List<GraphNodeViewModel>>(vm.Groups.Count);
        for (int i = 0; i < vm.Nodes.Count; i++)
        {
            GraphNodeViewModel n = vm.Nodes[i];
            nodeLookup[n.Id] = n;
            if (n.GroupIndex >= 0)
            {
                if (!groupNodesMap.TryGetValue(n.GroupIndex, out List<GraphNodeViewModel>? list))
                {
                    list = [];
                    groupNodesMap[n.GroupIndex] = list;
                }

                list.Add(n);
            }
        }

        // 1. Ascendancy circular backgrounds (behind Ascendancy clusters)
        if (!vm.IsAtlasPsg)
        {
            RenderInGameAscendancyArt(context, vm, groupLookup, w, h, panX, panY, zoom);
        }

        // 2. Group background medallions (rendered BEFORE connectors and nodes at 1:1 PoE world scale)
        RenderInGameGroupArt(context, vm, groupNodesMap, w, h, panX, panY, zoom);

        // 3. Optional translucent orbit rings & group center crosshairs
        bool showGuides = vm.ShowAlignmentGuides || _draggingNode is not null;
        if (showGuides)
        {
            RenderInGameAlignmentGuides(context, vm, w, h, panX, panY, zoom);
        }

        // 4. PoE double-rail metallic connectors (above medallions, behind Class Start art and node frames)
        string? hoveredNodeId = _hoveredNode?.Id;
        GraphEdgeViewModel? selectedEdge = vm.SelectedEdge;
        GraphEdgeViewModel? hoveredEdge = _hoveredEdge;

        double outerWidth = Math.Clamp(15.0 * zoom, 2.0, 16.0);
        double railWidth = Math.Clamp(10.5 * zoom, 1.3, 11.0);
        double grooveWidth = Math.Clamp(4.0 * zoom, 0.7, 4.4);
        var outerCasingPen = new Pen(InGameEdgeOuterBrush, outerWidth, lineCap: PenLineCap.Round);
        var normalRailPen = new Pen(InGameEdgeBronzeBrush, railWidth, lineCap: PenLineCap.Round);
        var innerGroovePen = new Pen(InGameEdgeGrooveBrush, grooveWidth, lineCap: PenLineCap.Round);
        var selectedGlowPen = new Pen(InGameAllocatedGlowBrush, Math.Max(outerWidth + 6.0, 7.0), lineCap: PenLineCap.Round);
        var selectedEdgePen = new Pen(InGameAllocatedGoldBrush, Math.Max(railWidth + 1.5, 2.6), lineCap: PenLineCap.Round);
        var hoverGlowPen = new Pen(InGameHoverGlowBrush, Math.Max(outerWidth + 5.0, 6.0), lineCap: PenLineCap.Round);
        var hoverEdgePen = new Pen(InGameHoverGoldBrush, Math.Max(railWidth + 1.0, 2.2), lineCap: PenLineCap.Round);

        var edges = vm.Edges;
        for (int i = 0; i < edges.Count; i++)
        {
            GraphEdgeViewModel edge = edges[i];
            if (!nodeLookup.TryGetValue(edge.SourceId, out GraphNodeViewModel? srcNode)
                || !nodeLookup.TryGetValue(edge.TargetId, out GraphNodeViewModel? dstNode))
            {
                continue;
            }

            if (!PsgPreviewRules.ShouldDrawConnectorInGamePreview(srcNode, dstNode))
            {
                continue;
            }

            double sx1 = edge.StartX * zoom + panX;
            double sy1 = edge.StartY * zoom + panY;
            double sx2 = edge.EndX * zoom + panX;
            double sy2 = edge.EndY * zoom + panY;

            // Generous margin for curved orbit arcs
            if ((sx1 < -260 && sx2 < -260) || (sx1 > w + 260 && sx2 > w + 260)
                || (sy1 < -260 && sy2 < -260) || (sy1 > h + 260 && sy2 > h + 260))
            {
                continue;
            }

            bool isDirectlySelected = ReferenceEquals(edge, selectedEdge);
            bool isDirectlyHovered = ReferenceEquals(edge, hoveredEdge);
            bool isConnectedToSelected = vm.SelectedNodeIds.Contains(edge.SourceId) || vm.SelectedNodeIds.Contains(edge.TargetId);
            bool isConnectedToHover = hoveredNodeId is not null
                && (string.Equals(edge.SourceId, hoveredNodeId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(edge.TargetId, hoveredNodeId, StringComparison.OrdinalIgnoreCase));

            StreamGeometry? arcGeom = null;
            if (srcNode.GroupIndex >= 0
                && srcNode.GroupIndex == dstNode.GroupIndex
                && srcNode.Orbit > 0
                && srcNode.Orbit == dstNode.Orbit
                && groupLookup.TryGetValue(srcNode.GroupIndex, out GraphGroupViewModel? group)
                && PsgArcGeometry.TryComputeOrbitArc(
                    srcNode.GroupIndex, srcNode.Orbit, srcNode.X, srcNode.Y,
                    dstNode.GroupIndex, dstNode.Orbit, dstNode.X, dstNode.Y,
                    group.X, group.Y,
                    out PsgOrbitArc arc))
            {
                arcGeom = BuildOrbitArcGeometry(arc, sx1, sy1, sx2, sy2, zoom);
            }

            var p0 = new Point(sx1, sy1);
            var p1 = new Point(sx2, sy2);

            if (arcGeom is not null)
            {
                if (isDirectlySelected || isConnectedToSelected)
                {
                    context.DrawGeometry(null, selectedGlowPen, arcGeom);
                    context.DrawGeometry(null, selectedEdgePen, arcGeom);
                }
                else if (isDirectlyHovered || isConnectedToHover)
                {
                    context.DrawGeometry(null, hoverGlowPen, arcGeom);
                    context.DrawGeometry(null, hoverEdgePen, arcGeom);
                }
                else
                {
                    if (zoom >= 0.14)
                    {
                        context.DrawGeometry(null, outerCasingPen, arcGeom);
                    }

                    context.DrawGeometry(null, normalRailPen, arcGeom);
                    if (zoom >= 0.18)
                    {
                        context.DrawGeometry(null, innerGroovePen, arcGeom);
                    }
                }
            }
            else
            {
                if (isDirectlySelected || isConnectedToSelected)
                {
                    context.DrawLine(selectedGlowPen, p0, p1);
                    context.DrawLine(selectedEdgePen, p0, p1);
                }
                else if (isDirectlyHovered || isConnectedToHover)
                {
                    context.DrawLine(hoverGlowPen, p0, p1);
                    context.DrawLine(hoverEdgePen, p0, p1);
                }
                else
                {
                    if (zoom >= 0.14)
                    {
                        context.DrawLine(outerCasingPen, p0, p1);
                    }

                    context.DrawLine(normalRailPen, p0, p1);
                    if (zoom >= 0.18)
                    {
                        context.DrawLine(innerGroovePen, p0, p1);
                    }
                }
            }
        }

        // 5. Class Start / Atlas Start origin medallions (above connectors so stubs tuck cleanly behind portrait, below starting nodes)
        RenderInGameStartMedallions(context, vm, w, h, panX, panY, zoom);

        // 6. Nodes (masteries & small passives first, notables/keystones/jewels/selected/hovered on top)
        var nodes = vm.Nodes;
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < nodes.Count; i++)
            {
                GraphNodeViewModel node = nodes[i];
                if (!PsgPreviewRules.ShouldShowNodeInGamePreview(node))
                {
                    continue;
                }

                bool isHovered = ReferenceEquals(node, _hoveredNode);
                bool isSnapTarget = ReferenceEquals(node, _connectTargetNode);
                bool isSpecial = !string.Equals(node.Kind, "psg_node", StringComparison.OrdinalIgnoreCase)
                    || node.IsSelected || node.IsSearchMatch || isHovered || isSnapTarget;
                if ((pass == 0 && isSpecial) || (pass == 1 && !isSpecial))
                {
                    continue;
                }

                double sx = node.X * zoom + panX;
                double sy = node.Y * zoom + panY;
                double outerR = GetPsgInGameScreenRadius(node, zoom);

                if (sx + outerR * 1.6 < -24 || sx - outerR * 1.6 > w + 24
                    || sy + outerR * 1.6 < -24 || sy - outerR * 1.6 > h + 24)
                {
                    continue;
                }

                if (node.IsClassStart)
                {
                    DrawInGameClassStartOverlay(context, node, sx, sy, outerR, isHovered, isSnapTarget);
                }
                else if (node.IsMastery)
                {
                    DrawInGameMasteryNode(context, node, sx, sy, outerR, zoom, isHovered, isSnapTarget);
                }
                else
                {
                    DrawInGameNode(context, node, vm.IsAtlasPsg, sx, sy, outerR, zoom, isHovered, isSnapTarget);
                }
            }
        }

        // 7. PoE-style hover tooltip with Name + node type + ID/Group/Orbit
        if (_hoveredNode is not null && _draggingNode is null)
        {
            DrawInGameHoverTooltip(context, _hoveredNode, w, h, panX, panY, zoom);
        }
    }

    private void RenderInGameAscendancyArt(
        DrawingContext context,
        GraphViewModel vm,
        Dictionary<int, GraphGroupViewModel> groupLookup,
        double w,
        double h,
        double panX,
        double panY,
        double zoom)
    {
        if (_textureCache is null)
        {
            return;
        }

        // Find each Ascendancy's origin group center (from its starting node) and its BackgroundImage sprite.
        var drawn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < vm.Nodes.Count; i++)
        {
            GraphNodeViewModel n = vm.Nodes[i];
            if (!n.IsAscendancyStartingNode
                || string.IsNullOrWhiteSpace(n.AscendancyId)
                || string.IsNullOrWhiteSpace(n.AscendancyBackground)
                || !drawn.Add(n.AscendancyId))
            {
                continue;
            }

            double worldX = groupLookup.TryGetValue(n.GroupIndex, out GraphGroupViewModel? g) ? g.X : n.X;
            double worldY = g is not null ? g.Y : n.Y;
            double cx = worldX * zoom + panX;
            double cy = worldY * zoom + panY;

            // Ascendancy circular backgrounds are ~1300-1531px wide; cull before requesting texture decode.
            double cullHalf = 800.0 * zoom;
            if (cx + cullHalf < -24 || cx - cullHalf > w + 24 || cy + cullHalf < -24 || cy - cullHalf > h + 24)
            {
                continue;
            }

            Bitmap? bgBmp = _textureCache.TryGetUiSprite(n.AscendancyBackground);
            if (bgBmp is null)
            {
                continue;
            }

            double screenW = bgBmp.PixelSize.Width * zoom;
            double screenH = bgBmp.PixelSize.Height * zoom;
            context.DrawImage(bgBmp, new Rect(cx - (screenW * 0.5), cy - (screenH * 0.5), screenW, screenH));
        }
    }

    private void RenderInGameStartMedallions(
        DrawingContext context,
        GraphViewModel vm,
        double w,
        double h,
        double panX,
        double panY,
        double zoom)
    {
        if (_textureCache is null)
        {
            return;
        }

        if (vm.IsAtlasPsg)
        {
            for (int i = 0; i < vm.Nodes.Count; i++)
            {
                GraphNodeViewModel n = vm.Nodes[i];
                if (!n.IsRoot || n.IsAscendancy)
                {
                    continue;
                }

                double cx = n.X * zoom + panX;
                double cy = n.Y * zoom + panY;
                double cullHalf = 650.0 * zoom;
                if (cx + cullHalf < -24 || cx - cullHalf > w + 24 || cy + cullHalf < -24 || cy - cullHalf > h + 24)
                {
                    continue;
                }

                Bitmap? startBmp = _textureCache.TryGetUiSprite(PsgPreviewRules.AtlasStartSprite);
                if (startBmp is not null)
                {
                    double sw = startBmp.PixelSize.Width * zoom;
                    double sh = startBmp.PixelSize.Height * zoom;
                    context.DrawImage(startBmp, new Rect(cx - (sw * 0.5), cy - (sh * 0.5), sw, sh));
                }
            }

            return;
        }

        string? activeClassKey = PsgPreviewRules.MapPreviewClassToKey(vm.PreviewClass);
        for (int i = 0; i < vm.Nodes.Count; i++)
        {
            GraphNodeViewModel n = vm.Nodes[i];
            if (!n.IsClassStart)
            {
                continue;
            }

            double cx = n.X * zoom + panX;
            double cy = n.Y * zoom + panY;
            double cullHalf = 340.0 * zoom;
            if (cx + cullHalf < -24 || cx - cullHalf > w + 24 || cy + cullHalf < -24 || cy - cullHalf > h + 24)
            {
                continue;
            }

            bool isActiveClass = !string.IsNullOrWhiteSpace(activeClassKey)
                && string.Equals(n.ClassStartKey, activeClassKey, StringComparison.OrdinalIgnoreCase);

            Bitmap? startBmp = isActiveClass
                ? (_textureCache.TryGetUiSprite(PsgPreviewRules.GetClassStartActiveSprite(n.ClassStartKey))
                    ?? _textureCache.TryGetUiSprite(PsgPreviewRules.StartNodeInactiveSprite))
                : _textureCache.TryGetUiSprite(PsgPreviewRules.StartNodeInactiveSprite);

            if (startBmp is not null)
            {
                double sw = startBmp.PixelSize.Width * zoom;
                double sh = startBmp.PixelSize.Height * zoom;
                context.DrawImage(startBmp, new Rect(cx - (sw * 0.5), cy - (sh * 0.5), sw, sh));
            }
        }
    }

    private void RenderInGameGroupArt(
        DrawingContext context,
        GraphViewModel vm,
        Dictionary<int, List<GraphNodeViewModel>> groupNodesMap,
        double w,
        double h,
        double panX,
        double panY,
        double zoom)
    {
        if (_textureCache is null || vm.Groups.Count == 0)
        {
            return;
        }

        bool isAtlas = vm.IsAtlasPsg;
        for (int i = 0; i < vm.Groups.Count; i++)
        {
            GraphGroupViewModel group = vm.Groups[i];
            if (!groupNodesMap.TryGetValue(group.GroupIndex, out List<GraphNodeViewModel>? gNodes))
            {
                continue;
            }

            int bgTier = PsgPreviewRules.ResolveGroupBackgroundTier(group, gNodes);
            if (bgTier <= 0)
            {
                continue;
            }

            (string? spriteName, bool mirrorBottom) = PsgPreviewRules.ResolveGroupBackgroundSpriteSpec(bgTier, isAtlas);
            if (string.IsNullOrWhiteSpace(spriteName))
            {
                continue;
            }

            double cx = group.X * zoom + panX;
            double cy = group.Y * zoom + panY;

            // Coarse cull before requesting texture decode
            double cullHalf = (bgTier >= 3 ? 520.0 : bgTier == 2 ? 400.0 : 240.0) * zoom;
            if (cx + cullHalf < -24 || cx - cullHalf > w + 24
                || cy + cullHalf < -24 || cy - cullHalf > h + 24)
            {
                continue;
            }

            Bitmap? sprite = _textureCache.TryGetUiSprite(spriteName);
            if (sprite is null)
            {
                continue;
            }

            double screenW = sprite.PixelSize.Width * zoom;
            double screenH = sprite.PixelSize.Height * zoom;
            double screenHalfW = screenW * 0.5;

            if (mirrorBottom)
            {
                // PassiveSkillScreenGroupBackgroundLargeHalf (740x375) is a top half-circle:
                // draw top half above group center and vertically mirrored bottom half below.
                var topRect = new Rect(cx - screenHalfW, cy - screenH, screenW, screenH);
                context.DrawImage(sprite, topRect);

                Matrix mirror = Matrix.CreateTranslation(0.0, -cy)
                    * Matrix.CreateScale(1.0, -1.0)
                    * Matrix.CreateTranslation(0.0, cy);
                using (context.PushTransform(mirror))
                {
                    context.DrawImage(sprite, topRect);
                }
            }
            else
            {
                var fullRect = new Rect(cx - screenHalfW, cy - (screenH * 0.5), screenW, screenH);
                context.DrawImage(sprite, fullRect);
            }
        }
    }

    private static void RenderInGameAlignmentGuides(
        DrawingContext context,
        GraphViewModel vm,
        double w,
        double h,
        double panX,
        double panY,
        double zoom)
    {
        double crossSize = Math.Clamp(14.0 * zoom, 5.0, 18.0);
        for (int i = 0; i < vm.Groups.Count; i++)
        {
            GraphGroupViewModel group = vm.Groups[i];
            int maxOrbit = Math.Max(group.MaxOrbit, group.BackgroundOverride > 0 ? (int)group.BackgroundOverride : 1);
            double maxR = GraphService.GetPsgOrbitRadius(maxOrbit) * zoom;
            double cx = group.X * zoom + panX;
            double cy = group.Y * zoom + panY;

            if (cx + maxR < -24 || cx - maxR > w + 24 || cy + maxR < -24 || cy - maxR > h + 24)
            {
                continue;
            }

            if (zoom >= 0.10)
            {
                var center = new Point(cx, cy);
                for (int orbit = 1; orbit <= maxOrbit; orbit++)
                {
                    double r = GraphService.GetPsgOrbitRadius(orbit) * zoom;
                    if (r >= 8.0)
                    {
                        context.DrawEllipse(null, AlignmentGuideRingPen, center, r, r);
                    }
                }
            }

            context.DrawLine(AlignmentGuideCrossPen, new Point(cx - crossSize, cy), new Point(cx + crossSize, cy));
            context.DrawLine(AlignmentGuideCrossPen, new Point(cx, cy - crossSize), new Point(cx, cy + crossSize));
        }
    }

    private static StreamGeometry BuildOrbitArcGeometry(
        in PsgOrbitArc arc,
        double sx1,
        double sy1,
        double sx2,
        double sy2,
        double zoom)
    {
        double screenR = Math.Max(1.0, arc.Radius * zoom);
        var geom = new StreamGeometry();
        using StreamGeometryContext sgc = geom.Open();
        sgc.BeginFigure(new Point(sx1, sy1), isFilled: false);
        sgc.ArcTo(
            new Point(sx2, sy2),
            new Size(screenR, screenR),
            rotationAngle: 0.0,
            isLargeArc: arc.IsLargeArc,
            sweepDirection: arc.IsClockwise ? SweepDirection.Clockwise : SweepDirection.CounterClockwise);
        sgc.EndFigure(isClosed: false);
        return geom;
    }

    private void DrawInGameClassStartOverlay(
        DrawingContext context,
        GraphNodeViewModel node,
        double sx,
        double sy,
        double outerR,
        bool isHovered,
        bool isSnapTarget)
    {
        var center = new Point(sx, sy);
        if (node.IsSearchMatch)
        {
            context.DrawEllipse(null, SearchMatchRingPen, center, outerR + 6.0, outerR + 6.0);
        }

        if (isSnapTarget)
        {
            context.DrawEllipse(null, SnapTargetRingPen, center, outerR + 5.0, outerR + 5.0);
        }
        else if (node.IsSelected)
        {
            context.DrawEllipse(null, InGameSelectedHaloOuterPen, center, outerR + 4.0, outerR + 4.0);
            context.DrawEllipse(null, InGameSelectedHaloPen, center, outerR + 2.5, outerR + 2.5);
        }
        else if (isHovered)
        {
            context.DrawEllipse(null, HoveredRingPen, center, outerR + 3.0, outerR + 3.0);
        }
    }

    private void DrawInGameMasteryNode(
        DrawingContext context,
        GraphNodeViewModel node,
        double sx,
        double sy,
        double outerR,
        double zoom,
        bool isHovered,
        bool isSnapTarget)
    {
        var center = new Point(sx, sy);
        string? iconPath = node.IsSelected && !string.IsNullOrWhiteSpace(node.MasteryActiveIcon)
            ? node.MasteryActiveIcon
            : !string.IsNullOrWhiteSpace(node.MasteryInactiveIcon)
                ? node.MasteryInactiveIcon
                : node.IconPath;

        Bitmap? iconBmp = null;
        if (_textureCache is not null && outerR >= 4.0 && !string.IsNullOrWhiteSpace(iconPath))
        {
            iconBmp = _textureCache.TryGetBitmap(iconPath);
        }

        if (iconBmp is not null)
        {
            double drawR = Math.Max(outerR, 78.0 * zoom);
            context.DrawImage(iconBmp, new Rect(sx - drawR, sy - drawR, drawR * 2.0, drawR * 2.0));
        }
        else if (outerR >= 3.0)
        {
            context.DrawEllipse(InGameMedallionBgBrush, InGameFrameMasteryPen, center, outerR * 0.75, outerR * 0.75);
        }

        if (node.IsSearchMatch)
        {
            context.DrawEllipse(null, SearchMatchRingPen, center, outerR + 5.0, outerR + 5.0);
        }

        if (isSnapTarget)
        {
            context.DrawEllipse(null, SnapTargetRingPen, center, outerR + 5.0, outerR + 5.0);
        }
        else if (node.IsSelected)
        {
            context.DrawEllipse(null, InGameSelectedHaloOuterPen, center, outerR + 4.0, outerR + 4.0);
            context.DrawEllipse(null, InGameSelectedHaloPen, center, outerR + 2.5, outerR + 2.5);
        }
        else if (isHovered)
        {
            context.DrawEllipse(null, HoveredRingPen, center, outerR + 3.0, outerR + 3.0);
        }
    }

    private void DrawInGameNode(
        DrawingContext context,
        GraphNodeViewModel node,
        bool isAtlas,
        double sx,
        double sy,
        double outerR,
        double zoom,
        bool isHovered,
        bool isSnapTarget)
    {
        var center = new Point(sx, sy);
        (double iconWorldR, _) = PsgPreviewRules.GetNodeWorldRadii(node);
        double iconR = Math.Max(2.0, iconWorldR * zoom);

        if (node.IsSearchMatch)
        {
            context.DrawEllipse(null, SearchMatchRingPen, center, outerR + 6.0, outerR + 6.0);
        }

        if (node.IsSelected)
        {
            context.DrawEllipse(null, InGameSelectedHaloOuterPen, center, outerR + 4.5, outerR + 4.5);
        }

        // Dark circular medallion backing sized to the icon aperture
        context.DrawEllipse(InGameMedallionBgBrush, null, center, iconR, iconR);

        // Viewport-culled lazy icon texture (skip decode at far-out tiny radii to keep overview instant)
        Bitmap? iconBmp = null;
        if (_textureCache is not null && iconR >= 4.0 && !string.IsNullOrWhiteSpace(node.IconPath))
        {
            iconBmp = _textureCache.TryGetBitmap(node.IconPath);
        }

        if (iconBmp is not null)
        {
            var iconRect = new Rect(sx - iconR, sy - iconR, iconR * 2.0, iconR * 2.0);
            using (context.PushGeometryClip(new EllipseGeometry(iconRect)))
            {
                context.DrawImage(iconBmp, iconRect);
            }
        }
        else
        {
            (IBrush fill, _) = GetPsgNodeStyle(node.Kind);
            context.DrawEllipse(fill, null, center, iconR * 0.85, iconR * 0.85);
        }

        // Overlay real PoE frame sprite at exact 1:1 world pixel dimensions; fallback to metallic ring if missing
        string? frameSpriteName = outerR >= 4.0 ? PsgPreviewRules.ResolveNodeFrameSpriteName(node, isAtlas) : null;
        Bitmap? frameBmp = frameSpriteName is not null && _textureCache is not null
            ? _textureCache.TryGetUiSprite(frameSpriteName)
            : null;

        if (frameBmp is not null)
        {
            double fw = frameBmp.PixelSize.Width * zoom;
            double fh = frameBmp.PixelSize.Height * zoom;
            context.DrawImage(frameBmp, new Rect(sx - (fw * 0.5), sy - (fh * 0.5), fw, fh));
        }
        else if (outerR >= 3.0)
        {
            IPen framePen = node.Kind switch
            {
                "psg_keystone" => InGameFrameKeystonePen,
                "psg_notable" => InGameFrameGoldPen,
                "psg_jewel" => InGameFrameJewelPen,
                "psg_mastery" => InGameFrameMasteryPen,
                "psg_root" => InGameFrameRootPen,
                _ => InGameFrameBronzePen,
            };
            context.DrawEllipse(null, framePen, center, outerR, outerR);
        }

        if (isSnapTarget)
        {
            context.DrawEllipse(null, SnapTargetRingPen, center, outerR + 6.0, outerR + 6.0);
        }
        else if (node.IsSelected)
        {
            context.DrawEllipse(null, InGameSelectedHaloPen, center, outerR + 3.5, outerR + 3.5);
        }
        else if (isHovered)
        {
            context.DrawEllipse(null, HoveredRingPen, center, outerR + 3.0, outerR + 3.0);
        }

        // Preserve drag-to-connect handle dot on hovered/selected node
        if ((isHovered || node.IsSelected) && _connectingSourceNode is null)
        {
            var handlePt = new Point(sx + outerR + 5.0, sy);
            context.DrawEllipse(HandleGlowBrush, null, handlePt, 7.5, 7.5);
            context.DrawEllipse(HandleFillBrush, PortOutlinePen, handlePt, 4.2, 4.2);
        }
    }

    private static void DrawInGameHoverTooltip(
        DrawingContext context,
        GraphNodeViewModel node,
        double w,
        double h,
        double panX,
        double panY,
        double zoom)
    {
        double sx = node.X * zoom + panX;
        double sy = node.Y * zoom + panY;
        double r = GetPsgInGameScreenRadius(node, zoom);

        string title = string.IsNullOrWhiteSpace(node.Label) ? $"Node {node.Id}" : node.Label;
        string kindTag = node.IsClassStart
            ? "Class Start"
            : node.Kind switch
            {
                "psg_keystone" => "Keystone",
                "psg_notable" => "Notable",
                "psg_jewel" => "Jewel Socket",
                "psg_mastery" => "Mastery",
                "psg_root" => "Root",
                _ => "Passive",
            };
        string meta = $"ID {node.Id}  •  {kindTag}  •  G{node.GroupIndex} O{node.Orbit}:{node.OrbitIndex}";

        var titleFt = new FormattedText(title, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiBoldTypeface, 12.5, TooltipHeaderBrush);
        var metaFt = new FormattedText(meta, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiTypeface, 10.5, TooltipMetaBrush);

        const double padX = 10.0;
        const double padY = 7.0;
        double boxW = Math.Max(titleFt.Width, metaFt.Width) + (padX * 2.0);
        double boxH = titleFt.Height + metaFt.Height + (padY * 2.0) + 3.0;

        double bx = Math.Clamp(sx - (boxW * 0.5), 8.0, Math.Max(8.0, w - boxW - 8.0));
        double by = sy - r - boxH - 12.0;
        if (by < 8.0)
        {
            by = Math.Min(h - boxH - 8.0, sy + r + 12.0);
        }

        var rect = new Rect(bx, by, boxW, boxH);
        context.DrawRectangle(TooltipBgBrush, TooltipBorderPen, rect, 4.0, 4.0);
        context.DrawText(titleFt, new Point(bx + padX, by + padY));
        context.DrawText(metaFt, new Point(bx + padX, by + padY + titleFt.Height + 3.0));
    }

    private static double GetPsgInGameScreenRadius(GraphNodeViewModel node, double zoom)
    {
        (_, double outerWorldR) = PsgPreviewRules.GetNodeWorldRadii(node);
        double minR = node.IsClassStart ? 10.0 : node.IsKeystone ? 5.5 : node.IsNotable || node.IsJewelSocket ? 4.2 : 2.6;
        return Math.Max(outerWorldR * zoom, minR);
    }

    private void RenderPsgGraph(
        DrawingContext context,
        GraphViewModel vm,
        double w,
        double h,
        double panX,
        double panY,
        double zoom)
    {
        string? hoveredNodeId = _hoveredNode?.Id;
        GraphEdgeViewModel? selectedEdge = vm.SelectedEdge;
        GraphEdgeViewModel? hoveredEdge = _hoveredEdge;

        double edgeThickness = Math.Clamp(2.6 * zoom, 1.0, 3.0);
        var normalEdgePen = new Pen(EdgeBrush, edgeThickness);
        var selectedEdgePen = new Pen(SelectedEdgeBrush, Math.Max(edgeThickness + 1.0, 2.2));
        var hoveredEdgePen = new Pen(HoveredEdgeBrush, Math.Max(edgeThickness + 1.0, 2.2));
        var selectedGlowPen = new Pen(EdgeGlowBrush, Math.Max(edgeThickness + 4.0, 5.5));
        var hoverGlowPen = new Pen(HoverEdgeGlowBrush, Math.Max(edgeThickness + 4.0, 5.5));

        // 1. Edges (with viewport culling and selection/hover highlight)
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

            bool isDirectlySelected = ReferenceEquals(edge, selectedEdge);
            bool isDirectlyHovered = ReferenceEquals(edge, hoveredEdge);
            bool isConnectedToSelected = vm.SelectedNodeIds.Contains(edge.SourceId) || vm.SelectedNodeIds.Contains(edge.TargetId);
            bool isConnectedToHover = hoveredNodeId is not null
                && (string.Equals(edge.SourceId, hoveredNodeId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(edge.TargetId, hoveredNodeId, StringComparison.OrdinalIgnoreCase));

            var p0 = new Point(sx1, sy1);
            var p1 = new Point(sx2, sy2);
            if (isDirectlySelected || isConnectedToSelected)
            {
                context.DrawLine(selectedGlowPen, p0, p1);
                context.DrawLine(selectedEdgePen, p0, p1);
            }
            else if (isDirectlyHovered || isConnectedToHover)
            {
                context.DrawLine(hoverGlowPen, p0, p1);
                context.DrawLine(hoveredEdgePen, p0, p1);
            }
            else
            {
                context.DrawLine(normalEdgePen, p0, p1);
            }
        }

        // 2. Nodes (small passives first, special nodes on top)
        var nodes = vm.Nodes;
        var labeledNodes = new List<(GraphNodeViewModel Node, double Sx, double Sy, double Radius)>();

        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < nodes.Count; i++)
            {
                GraphNodeViewModel node = nodes[i];
                bool isHovered = ReferenceEquals(node, _hoveredNode);
                bool isSnapTarget = ReferenceEquals(node, _connectTargetNode);
                bool isSpecial = !string.Equals(node.Kind, "psg_node", StringComparison.OrdinalIgnoreCase)
                    || node.IsSelected || node.IsSearchMatch || isHovered || isSnapTarget;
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

                if (isSnapTarget)
                {
                    context.DrawEllipse(null, SnapTargetRingPen, center, r + 5.5, r + 5.5);
                }
                else if (node.IsSelected)
                {
                    context.DrawEllipse(null, SelectedRingPen, center, r + 3.5, r + 3.5);
                }
                else if (isHovered)
                {
                    context.DrawEllipse(null, HoveredRingPen, center, r + 3.0, r + 3.0);
                }

                // Subtle glowing drag-to-connect handle dot on hovered/selected node perimeter
                if ((isHovered || node.IsSelected) && _connectingSourceNode is null)
                {
                    var handlePt = new Point(sx + r + 5.0, sy);
                    context.DrawEllipse(HandleGlowBrush, null, handlePt, 7.5, 7.5);
                    context.DrawEllipse(HandleFillBrush, PortOutlinePen, handlePt, 4.2, 4.2);
                }

                bool shouldLabel = node.IsSelected || isHovered || (node.IsSearchMatch && zoom >= 0.14)
                    || (isSpecial && zoom >= 0.28)
                    || (!isSpecial && zoom >= 0.50);

                if (shouldLabel && labeledNodes.Count < 160)
                {
                    labeledNodes.Add((node, sx, sy, r));
                }
            }
        }

        // 3. Crisp Labels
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

    private void RenderSpatialRoomGraph(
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
        double portR = Math.Clamp(4.8 * zoom, 3.0, 6.0);
        double edgeThickness = Math.Clamp(2.2 * zoom, 1.3, 3.2);
        var edgePen = new Pen(spatialEdgeBrush, edgeThickness);
        var selectedEdgePen = new Pen(SelectedEdgeBrush, edgeThickness + 1.0);
        var hoveredEdgePen = new Pen(HoveredEdgeBrush, edgeThickness + 1.0);
        var selectedGlowPen = new Pen(EdgeGlowBrush, edgeThickness + 4.5);
        var hoverGlowPen = new Pen(HoverEdgeGlowBrush, edgeThickness + 4.5);
        string? hoveredNodeId = _hoveredNode?.Id;
        GraphEdgeViewModel? selectedEdge = vm.SelectedEdge;
        GraphEdgeViewModel? hoveredEdge = _hoveredEdge;

        var nodeLookup = new Dictionary<string, GraphNodeViewModel>(vm.Nodes.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < vm.Nodes.Count; i++)
        {
            nodeLookup[vm.Nodes[i].Id] = vm.Nodes[i];
        }

        // 1. Smooth adaptive cubic Bezier edges between spatial room cards
        for (int i = 0; i < vm.Edges.Count; i++)
        {
            GraphEdgeViewModel edge = vm.Edges[i];
            if (!nodeLookup.TryGetValue(edge.SourceId, out GraphNodeViewModel? src)
                || !nodeLookup.TryGetValue(edge.TargetId, out GraphNodeViewModel? dst))
            {
                continue;
            }

            (Point p0, Point c1, Point c2, Point p3) = ComputeSpatialEdgeBezier(src, dst, panX, panY, zoom);
            if ((p0.X < -40 && p3.X < -40) || (p0.X > w + 40 && p3.X > w + 40)
                || (p0.Y < -40 && p3.Y < -40) || (p0.Y > h + 40 && p3.Y > h + 40))
            {
                continue;
            }

            StreamGeometry geom = BuildBezierGeometry(p0, c1, c2, p3);
            bool isDirectlySelected = ReferenceEquals(edge, selectedEdge);
            bool isDirectlyHovered = ReferenceEquals(edge, hoveredEdge);
            bool isConnectedToSelected = vm.SelectedNodeIds.Contains(edge.SourceId) || vm.SelectedNodeIds.Contains(edge.TargetId);
            bool isConnectedToHover = hoveredNodeId is not null
                && (string.Equals(edge.SourceId, hoveredNodeId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(edge.TargetId, hoveredNodeId, StringComparison.OrdinalIgnoreCase));

            if (isDirectlySelected || isConnectedToSelected)
            {
                context.DrawGeometry(null, selectedGlowPen, geom);
                context.DrawGeometry(null, selectedEdgePen, geom);
            }
            else if (isDirectlyHovered || isConnectedToHover)
            {
                context.DrawGeometry(null, hoverGlowPen, geom);
                context.DrawGeometry(null, hoveredEdgePen, geom);
            }
            else
            {
                context.DrawGeometry(null, edgePen, geom);
            }
        }

        // 2. Spatial room cards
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

            bool isHovered = ReferenceEquals(node, _hoveredNode);
            bool isSnapTarget = ReferenceEquals(node, _connectTargetNode);
            var rect = new Rect(sx, sy, cardW, cardH);
            IBrush fill = node.IsSelected ? cardSelectedFill : cardFill;
            IPen border = isSnapTarget
                ? SnapTargetRingPen
                : node.IsSelected
                    ? SelectedRingPen
                    : isHovered
                        ? HoveredRingPen
                        : node.IsSearchMatch
                            ? SearchMatchRingPen
                            : cardBorderPen;

            context.DrawRectangle(fill, border, rect, cornerR, cornerR);

            var barRect = new Rect(sx + 1.0, sy + 2.0, accentBarW, Math.Max(2.0, cardH - 4.0));
            context.FillRectangle(accentBrush, barRect, 2.0f);

            // Connection port dots on hovered/selected spatial cards
            if (isHovered || node.IsSelected || isSnapTarget)
            {
                var inPt = new Point(sx, sy + cardH / 2.0);
                var outPt = new Point(sx + cardW, sy + cardH / 2.0);
                context.DrawEllipse(InputPortBrush, PortOutlinePen, inPt, portR, portR);
                context.DrawEllipse(HandleGlowBrush, null, outPt, portR + 3.5, portR + 3.5);
                context.DrawEllipse(OutputPortBrush, PortOutlinePen, outPt, portR, portR);
            }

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

    private void RenderBoxGraph(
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
        var selectedEdgePen = new Pen(SelectedEdgeBrush, edgeThickness + 0.9);
        var hoveredEdgePen = new Pen(HoveredEdgeBrush, edgeThickness + 0.9);
        var selectedGlowPen = new Pen(EdgeGlowBrush, edgeThickness + 4.5);
        var hoverGlowPen = new Pen(HoverEdgeGlowBrush, edgeThickness + 4.5);
        string? hoveredNodeId = _hoveredNode?.Id;
        GraphEdgeViewModel? selectedEdge = vm.SelectedEdge;
        GraphEdgeViewModel? hoveredEdge = _hoveredEdge;

        var nodeLookup = new Dictionary<string, GraphNodeViewModel>(vm.Nodes.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < vm.Nodes.Count; i++)
        {
            nodeLookup[vm.Nodes[i].Id] = vm.Nodes[i];
        }

        // 1. Smooth horizontal cubic Bezier links with directional glow
        for (int i = 0; i < vm.Edges.Count; i++)
        {
            GraphEdgeViewModel edge = vm.Edges[i];
            if (!nodeLookup.TryGetValue(edge.SourceId, out GraphNodeViewModel? src)
                || !nodeLookup.TryGetValue(edge.TargetId, out GraphNodeViewModel? dst))
            {
                continue;
            }

            (Point p0, Point c1, Point c2, Point p3) = ComputeBoxEdgeBezier(src, dst, panX, panY, zoom);
            StreamGeometry geom = BuildBezierGeometry(p0, c1, c2, p3);

            bool isDirectlySelected = ReferenceEquals(edge, selectedEdge);
            bool isDirectlyHovered = ReferenceEquals(edge, hoveredEdge);
            bool isConnectedToSelected = vm.SelectedNodeIds.Contains(edge.SourceId) || vm.SelectedNodeIds.Contains(edge.TargetId);
            bool isConnectedToHover = hoveredNodeId is not null
                && (string.Equals(edge.SourceId, hoveredNodeId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(edge.TargetId, hoveredNodeId, StringComparison.OrdinalIgnoreCase));

            if (isDirectlySelected || isConnectedToSelected)
            {
                context.DrawGeometry(null, selectedGlowPen, geom);
                context.DrawGeometry(null, selectedEdgePen, geom);
            }
            else if (isDirectlyHovered || isConnectedToHover)
            {
                context.DrawGeometry(null, hoverGlowPen, geom);
                context.DrawGeometry(null, hoveredEdgePen, geom);
            }
            else
            {
                context.DrawGeometry(null, edgePen, geom);
            }

            if (!string.IsNullOrWhiteSpace(edge.Label) && zoom >= 0.45)
            {
                Point mid = EvalCubicBezier(p0, c1, c2, p3, 0.5);
                var ft = new FormattedText(
                    edge.Label,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    UiTypeface,
                    Math.Clamp(10.0 * zoom, 9.0, 12.0),
                    EdgeLabelTextBrush);
                context.FillRectangle(LabelBgBrush, new Rect(mid.X - ft.Width / 2.0 - 3, mid.Y - ft.Height - 2, ft.Width + 6, ft.Height + 2), 2.5f);
                context.DrawText(ft, new Point(mid.X - ft.Width / 2.0, mid.Y - ft.Height - 1));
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

            bool isHovered = ReferenceEquals(node, _hoveredNode);
            bool isSnapTarget = ReferenceEquals(node, _connectTargetNode);
            var rect = new Rect(sx, sy, boxW, boxH);
            IBrush fill = node.IsSelected ? BoxSelectedFill : BoxFill;
            IPen border = isSnapTarget
                ? SnapTargetRingPen
                : node.IsSelected
                    ? SelectedRingPen
                    : isHovered
                        ? HoveredRingPen
                        : node.IsSearchMatch
                            ? SearchMatchRingPen
                            : node.Kind switch
                            {
                                "material" => BoxMatBorderPen,
                                "texture_ref" => BoxTexBorderPen,
                                _ => BoxBorderPen,
                            };

            context.DrawRectangle(fill, border, rect, cornerR, cornerR);

            var inPt = new Point(sx, sy + boxH / 2.0);
            var outPt = new Point(sx + boxW, sy + boxH / 2.0);
            context.DrawEllipse(InputPortBrush, PortOutlinePen, inPt, portR, portR);
            if (isHovered || node.IsSelected)
            {
                context.DrawEllipse(HandleGlowBrush, null, outPt, portR + 3.5, portR + 3.5);
            }

            context.DrawEllipse(OutputPortBrush, PortOutlinePen, outPt, portR, portR);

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

    private void RenderLiveConnectionWire(
        DrawingContext context,
        GraphViewModel vm,
        double panX,
        double panY,
        double zoom,
        bool isPsg,
        bool isSpatial)
    {
        GraphNodeViewModel src = _connectingSourceNode!;
        Point p0 = GetNodeOutputHandleScreenPoint(src, panX, panY, zoom, isPsg, isSpatial);
        Point p3 = _connectTargetNode is not null
            ? GetNodeInputAnchorScreenPoint(_connectTargetNode, panX, panY, zoom, isPsg, isSpatial)
            : _connectPointerScreen;

        double dx = Math.Max(48.0, Math.Abs(p3.X - p0.X) * 0.48);
        var c1 = new Point(p0.X + dx, p0.Y);
        var c2 = new Point(p3.X - dx, p3.Y);
        StreamGeometry geom = BuildBezierGeometry(p0, c1, c2, p3);

        if (_connectTargetNode is not null)
        {
            context.DrawGeometry(null, WireSnapGlowPen, geom);
            context.DrawGeometry(null, WireSnapPen, geom);
        }
        else
        {
            context.DrawGeometry(null, WireGlowPen, geom);
            context.DrawGeometry(null, WirePreviewPen, geom);

            double dist = double.Hypot(p3.X - _connectStartScreen.X, p3.Y - _connectStartScreen.Y);
            if (dist > 14.0 && vm.CanAddNode)
            {
                context.DrawEllipse(DropBadgeBgBrush, DropBadgeBorderPen, p3, 9.0, 9.0);
                var plusFt = new FormattedText("+", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiBoldTypeface, 12.0, HandleFillBrush);
                context.DrawText(plusFt, new Point(p3.X - plusFt.Width / 2.0, p3.Y - plusFt.Height / 2.0));
            }
        }
    }

    private void RenderMiniMap(
        DrawingContext context,
        GraphViewModel vm,
        double w,
        double h,
        double panX,
        double panY,
        double zoom,
        bool isPsg,
        bool isSpatial)
    {
        _miniMapRect = new Rect(w - MiniMapWidth - MiniMapMargin, h - MiniMapHeight - MiniMapMargin, MiniMapWidth, MiniMapHeight);
        context.DrawRectangle(MiniMapBgBrush, MiniMapBorderPen, _miniMapRect, 6.0, 6.0);

        double nodeW = isPsg ? 0.0 : isSpatial ? SpatialWidth : BoxWidth;
        double nodeH = isPsg ? 0.0 : isSpatial ? SpatialHeight : BoxHeight;

        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;
        for (int i = 0; i < vm.Nodes.Count; i++)
        {
            GraphNodeViewModel n = vm.Nodes[i];
            if (n.X < minX) minX = n.X;
            if (n.Y < minY) minY = n.Y;
            if (n.X + nodeW > maxX) maxX = n.X + nodeW;
            if (n.Y + nodeH > maxY) maxY = n.Y + nodeH;
        }

        double padWorld = isPsg ? 200.0 : 80.0;
        minX -= padWorld;
        minY -= padWorld;
        maxX += padWorld;
        maxY += padWorld;

        double worldW = Math.Max(1.0, maxX - minX);
        double worldH = Math.Max(1.0, maxY - minY);
        const double innerPad = 8.0;
        double availW = MiniMapWidth - (innerPad * 2.0);
        double availH = MiniMapHeight - (innerPad * 2.0);
        double scale = Math.Min(availW / worldW, availH / worldH);
        double offsetX = _miniMapRect.X + innerPad + ((availW - (worldW * scale)) / 2.0);
        double offsetY = _miniMapRect.Y + innerPad + ((availH - (worldH * scale)) / 2.0);

        _miniMapWorldMinX = minX;
        _miniMapWorldMinY = minY;
        _miniMapScale = scale;
        _miniMapOffsetX = offsetX;
        _miniMapOffsetY = offsetY;
        _hasMiniMapTransform = true;

        int step = vm.Nodes.Count > 2500 ? vm.Nodes.Count / 2500 : 1;
        for (int i = 0; i < vm.Nodes.Count; i += step)
        {
            GraphNodeViewModel n = vm.Nodes[i];
            double mx = offsetX + ((n.X + nodeW * 0.5 - minX) * scale);
            double my = offsetY + ((n.Y + nodeH * 0.5 - minY) * scale);
            IBrush dotBrush = n.IsSelected
                ? MiniMapSelectedDotBrush
                : isPsg
                    ? GetPsgNodeStyle(n.Kind).Fill
                    : isSpatial
                        ? (string.Equals(vm.LoadedFormat, "tgr", StringComparison.OrdinalIgnoreCase) ? TgrAccentBrush : DgrAccentBrush)
                        : BoxEdgeBrush;
            double r = n.IsSelected ? 2.6 : 1.7;
            context.DrawEllipse(dotBrush, null, new Point(mx, my), r, r);
        }

        // Viewport rectangle in world space -> mini-map space
        double vpWorldLeft = (0.0 - panX) / Math.Max(0.005, zoom);
        double vpWorldTop = (0.0 - panY) / Math.Max(0.005, zoom);
        double vpWorldRight = (w - panX) / Math.Max(0.005, zoom);
        double vpWorldBottom = (h - panY) / Math.Max(0.005, zoom);

        double rx1 = Math.Clamp(offsetX + ((vpWorldLeft - minX) * scale), _miniMapRect.X + 2.0, _miniMapRect.Right - 2.0);
        double ry1 = Math.Clamp(offsetY + ((vpWorldTop - minY) * scale), _miniMapRect.Y + 2.0, _miniMapRect.Bottom - 2.0);
        double rx2 = Math.Clamp(offsetX + ((vpWorldRight - minX) * scale), _miniMapRect.X + 2.0, _miniMapRect.Right - 2.0);
        double ry2 = Math.Clamp(offsetY + ((vpWorldBottom - minY) * scale), _miniMapRect.Y + 2.0, _miniMapRect.Bottom - 2.0);

        var vpRect = new Rect(rx1, ry1, Math.Max(6.0, rx2 - rx1), Math.Max(6.0, ry2 - ry1));
        context.DrawRectangle(MiniMapViewportFill, MiniMapViewportPen, vpRect, 2.0, 2.0);
    }

    private static (Point P0, Point C1, Point C2, Point P3) ComputeBoxEdgeBezier(
        GraphNodeViewModel src,
        GraphNodeViewModel dst,
        double panX,
        double panY,
        double zoom)
    {
        Point p0 = new((src.X + BoxWidth) * zoom + panX, (src.Y + BoxHalfHeight) * zoom + panY);
        Point p3 = new(dst.X * zoom + panX, (dst.Y + BoxHalfHeight) * zoom + panY);
        double dx = Math.Max(40.0 * zoom, Math.Abs(p3.X - p0.X) * 0.45);
        return (p0, new Point(p0.X + dx, p0.Y), new Point(p3.X - dx, p3.Y), p3);
    }

    private static (Point P0, Point C1, Point C2, Point P3) ComputeSpatialEdgeBezier(
        GraphNodeViewModel src,
        GraphNodeViewModel dst,
        double panX,
        double panY,
        double zoom)
    {
        Point p0 = new((src.X + SpatialHalfWidth) * zoom + panX, (src.Y + SpatialHalfHeight) * zoom + panY);
        Point p3 = new((dst.X + SpatialHalfWidth) * zoom + panX, (dst.Y + SpatialHalfHeight) * zoom + panY);
        double adx = Math.Abs(p3.X - p0.X);
        double ady = Math.Abs(p3.Y - p0.Y);
        if (adx >= ady)
        {
            double pull = Math.Max(28.0 * zoom, adx * 0.42);
            double dir = p3.X >= p0.X ? 1.0 : -1.0;
            return (p0, new Point(p0.X + dir * pull, p0.Y), new Point(p3.X - dir * pull, p3.Y), p3);
        }
        else
        {
            double pull = Math.Max(28.0 * zoom, ady * 0.42);
            double dir = p3.Y >= p0.Y ? 1.0 : -1.0;
            return (p0, new Point(p0.X, p0.Y + dir * pull), new Point(p3.X, p3.Y - dir * pull), p3);
        }
    }

    private static StreamGeometry BuildBezierGeometry(Point p0, Point c1, Point c2, Point p3)
    {
        var geom = new StreamGeometry();
        using StreamGeometryContext sgc = geom.Open();
        sgc.BeginFigure(p0, isFilled: false);
        sgc.CubicBezierTo(c1, c2, p3);
        sgc.EndFigure(isClosed: false);
        return geom;
    }

    private static Point EvalCubicBezier(Point p0, Point c1, Point c2, Point p3, double t)
    {
        double u = 1.0 - t;
        double tt = t * t;
        double uu = u * u;
        double uuu = uu * u;
        double ttt = tt * t;
        double x = (uuu * p0.X) + (3.0 * uu * t * c1.X) + (3.0 * u * tt * c2.X) + (ttt * p3.X);
        double y = (uuu * p0.Y) + (3.0 * uu * t * c1.Y) + (3.0 * u * tt * c2.Y) + (ttt * p3.Y);
        return new Point(x, y);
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

    private double GetEffectivePsgScreenRadius(GraphNodeViewModel node, double zoom)
        => _vm is { IsInGamePreviewActive: true }
            ? GetPsgInGameScreenRadius(node, zoom)
            : GetPsgScreenRadius(node.Kind, zoom);

    private Point GetNodeOutputHandleScreenPoint(
        GraphNodeViewModel node,
        double panX,
        double panY,
        double zoom,
        bool isPsg,
        bool isSpatial)
    {
        if (isPsg)
        {
            double r = GetEffectivePsgScreenRadius(node, zoom);
            return new Point(node.X * zoom + panX + r + 5.0, node.Y * zoom + panY);
        }

        if (isSpatial)
        {
            return new Point((node.X + SpatialWidth) * zoom + panX, (node.Y + SpatialHalfHeight) * zoom + panY);
        }

        return new Point((node.X + BoxWidth) * zoom + panX, (node.Y + BoxHalfHeight) * zoom + panY);
    }

    private static Point GetNodeInputAnchorScreenPoint(
        GraphNodeViewModel node,
        double panX,
        double panY,
        double zoom,
        bool isPsg,
        bool isSpatial)
    {
        if (isPsg)
        {
            return new Point(node.X * zoom + panX, node.Y * zoom + panY);
        }

        if (isSpatial)
        {
            return new Point(node.X * zoom + panX, (node.Y + SpatialHalfHeight) * zoom + panY);
        }

        return new Point(node.X * zoom + panX, (node.Y + BoxHalfHeight) * zoom + panY);
    }

    private GraphNodeViewModel? HitTestOutputHandle(Point screenPt)
    {
        GraphViewModel? vm = _vm;
        if (vm is null || vm.Nodes.Count == 0 || vm.IsMatLoaded)
        {
            return null;
        }

        bool isPsg = string.Equals(vm.LoadedFormat, "psg", StringComparison.OrdinalIgnoreCase);
        bool isSpatial = string.Equals(vm.LoadedFormat, "dgr", StringComparison.OrdinalIgnoreCase)
            || string.Equals(vm.LoadedFormat, "tgr", StringComparison.OrdinalIgnoreCase);
        double zoom = vm.Zoom;
        double panX = vm.PanX;
        double panY = vm.PanY;
        const double hitRadiusSq = 10.0 * 10.0;

        bool CheckNode(GraphNodeViewModel? candidate)
        {
            if (candidate is null)
            {
                return false;
            }

            Point h = GetNodeOutputHandleScreenPoint(candidate, panX, panY, zoom, isPsg, isSpatial);
            double dx = screenPt.X - h.X;
            double dy = screenPt.Y - h.Y;
            return (dx * dx) + (dy * dy) <= hitRadiusSq;
        }

        if (CheckNode(_hoveredNode))
        {
            return _hoveredNode;
        }

        if (CheckNode(vm.SelectedNode))
        {
            return vm.SelectedNode;
        }

        if (!isPsg)
        {
            for (int i = vm.Nodes.Count - 1; i >= 0; i--)
            {
                if (CheckNode(vm.Nodes[i]))
                {
                    return vm.Nodes[i];
                }
            }
        }

        return null;
    }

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
            bool inGamePreview = vm.IsInGamePreviewActive;
            GraphNodeViewModel? best = null;
            double bestDistSq = double.MaxValue;
            for (int i = vm.Nodes.Count - 1; i >= 0; i--)
            {
                GraphNodeViewModel node = vm.Nodes[i];
                if (inGamePreview && !PsgPreviewRules.ShouldShowNodeInGamePreview(node))
                {
                    continue;
                }

                double sx = node.X * zoom + panX;
                double sy = node.Y * zoom + panY;
                double hitR = Math.Max(GetEffectivePsgScreenRadius(node, zoom) + 5.0, 9.0);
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

    private GraphEdgeViewModel? HitTestEdge(Point screenPt)
    {
        GraphViewModel? vm = _vm;
        if (vm is null || vm.Edges.Count == 0)
        {
            return null;
        }

        double zoom = vm.Zoom;
        double panX = vm.PanX;
        double panY = vm.PanY;
        bool isPsg = string.Equals(vm.LoadedFormat, "psg", StringComparison.OrdinalIgnoreCase);
        bool isSpatial = string.Equals(vm.LoadedFormat, "dgr", StringComparison.OrdinalIgnoreCase)
            || string.Equals(vm.LoadedFormat, "tgr", StringComparison.OrdinalIgnoreCase);

        double tolSq = EdgeHitTolerance * EdgeHitTolerance;
        GraphEdgeViewModel? best = null;
        double bestDistSq = tolSq;

        if (isPsg)
        {
            bool inGamePreview = vm.IsInGamePreviewActive;
            Dictionary<int, GraphGroupViewModel>? groupLookup = null;
            Dictionary<string, GraphNodeViewModel>? psgNodeLookup = null;
            if (inGamePreview)
            {
                groupLookup = new Dictionary<int, GraphGroupViewModel>(vm.Groups.Count);
                for (int i = 0; i < vm.Groups.Count; i++)
                {
                    groupLookup[vm.Groups[i].GroupIndex] = vm.Groups[i];
                }

                psgNodeLookup = new Dictionary<string, GraphNodeViewModel>(vm.Nodes.Count, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < vm.Nodes.Count; i++)
                {
                    psgNodeLookup[vm.Nodes[i].Id] = vm.Nodes[i];
                }
            }

            for (int i = 0; i < vm.Edges.Count; i++)
            {
                GraphEdgeViewModel edge = vm.Edges[i];
                if (inGamePreview
                    && psgNodeLookup is not null
                    && (!psgNodeLookup.TryGetValue(edge.SourceId, out GraphNodeViewModel? edgeSrc)
                        || !psgNodeLookup.TryGetValue(edge.TargetId, out GraphNodeViewModel? edgeDst)
                        || !PsgPreviewRules.ShouldDrawConnectorInGamePreview(edgeSrc, edgeDst)))
                {
                    continue;
                }

                if (inGamePreview
                    && psgNodeLookup is not null
                    && groupLookup is not null
                    && psgNodeLookup.TryGetValue(edge.SourceId, out GraphNodeViewModel? srcNode)
                    && psgNodeLookup.TryGetValue(edge.TargetId, out GraphNodeViewModel? dstNode)
                    && srcNode.GroupIndex >= 0
                    && srcNode.GroupIndex == dstNode.GroupIndex
                    && srcNode.Orbit > 0
                    && srcNode.Orbit == dstNode.Orbit
                    && groupLookup.TryGetValue(srcNode.GroupIndex, out GraphGroupViewModel? group)
                    && PsgArcGeometry.TryComputeOrbitArc(
                        srcNode.GroupIndex, srcNode.Orbit, srcNode.X, srcNode.Y,
                        dstNode.GroupIndex, dstNode.Orbit, dstNode.X, dstNode.Y,
                        group.X, group.Y,
                        out PsgOrbitArc arc))
                {
                    (double px, double py) = PsgArcGeometry.EvaluatePoint(arc, 0.0);
                    var prev = new Point(px * zoom + panX, py * zoom + panY);
                    const int arcSamples = 10;
                    for (int s = 1; s <= arcSamples; s++)
                    {
                        (double cx, double cy) = PsgArcGeometry.EvaluatePoint(arc, (double)s / arcSamples);
                        var curr = new Point(cx * zoom + panX, cy * zoom + panY);
                        double d2 = DistanceToSegmentSquared(screenPt, prev, curr);
                        if (d2 <= bestDistSq)
                        {
                            bestDistSq = d2;
                            best = edge;
                        }

                        prev = curr;
                    }

                    continue;
                }

                var a = new Point(edge.StartX * zoom + panX, edge.StartY * zoom + panY);
                var b = new Point(edge.EndX * zoom + panX, edge.EndY * zoom + panY);
                if (!PointNearSegmentBounds(screenPt, a, b, EdgeHitTolerance))
                {
                    continue;
                }

                double segD2 = DistanceToSegmentSquared(screenPt, a, b);
                if (segD2 <= bestDistSq)
                {
                    bestDistSq = segD2;
                    best = edge;
                }
            }

            return best;
        }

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

            (Point p0, Point c1, Point c2, Point p3) = isSpatial
                ? ComputeSpatialEdgeBezier(src, dst, panX, panY, zoom)
                : ComputeBoxEdgeBezier(src, dst, panX, panY, zoom);

            Point prev = p0;
            const int samples = 12;
            for (int s = 1; s <= samples; s++)
            {
                Point curr = EvalCubicBezier(p0, c1, c2, p3, (double)s / samples);
                double d2 = DistanceToSegmentSquared(screenPt, prev, curr);
                if (d2 <= bestDistSq)
                {
                    bestDistSq = d2;
                    best = edge;
                }

                prev = curr;
            }
        }

        return best;
    }

    private static bool PointNearSegmentBounds(Point p, Point a, Point b, double pad)
    {
        double minX = Math.Min(a.X, b.X) - pad;
        double maxX = Math.Max(a.X, b.X) + pad;
        double minY = Math.Min(a.Y, b.Y) - pad;
        double maxY = Math.Max(a.Y, b.Y) + pad;
        return p.X >= minX && p.X <= maxX && p.Y >= minY && p.Y <= maxY;
    }

    private static double DistanceToSegmentSquared(Point p, Point a, Point b)
    {
        double vx = b.X - a.X;
        double vy = b.Y - a.Y;
        double wx = p.X - a.X;
        double wy = p.Y - a.Y;
        double lenSq = (vx * vx) + (vy * vy);
        double t = lenSq < 1e-6 ? 0.0 : Math.Clamp(((wx * vx) + (wy * vy)) / lenSq, 0.0, 1.0);
        double dx = p.X - (a.X + (t * vx));
        double dy = p.Y - (a.Y + (t * vy));
        return (dx * dx) + (dy * dy);
    }

    private bool IsPointInMiniMap(Point pt) =>
        _vm is { IsMiniMapVisible: true } && _hasMiniMapTransform && _miniMapRect.Contains(pt);

    private void PanViewportFromMiniMapPoint(Point pt)
    {
        if (_vm is null || !_hasMiniMapTransform || _miniMapScale <= 1e-9)
        {
            return;
        }

        double worldX = _miniMapWorldMinX + ((pt.X - _miniMapOffsetX) / _miniMapScale);
        double worldY = _miniMapWorldMinY + ((pt.Y - _miniMapOffsetY) / _miniMapScale);
        _vm.PanToWorldPoint(worldX, worldY);
    }

    private void SelectNodesInMarquee(Rect marqueeScreen)
    {
        if (_vm is null)
        {
            return;
        }

        double zoom = _vm.Zoom;
        double panX = _vm.PanX;
        double panY = _vm.PanY;
        bool isPsg = string.Equals(_vm.LoadedFormat, "psg", StringComparison.OrdinalIgnoreCase);
        bool isSpatial = string.Equals(_vm.LoadedFormat, "dgr", StringComparison.OrdinalIgnoreCase)
            || string.Equals(_vm.LoadedFormat, "tgr", StringComparison.OrdinalIgnoreCase);
        double cardW = (isSpatial ? SpatialWidth : BoxWidth) * zoom;
        double cardH = (isSpatial ? SpatialHeight : BoxHeight) * zoom;

        var matched = new List<string>();
        for (int i = 0; i < _vm.Nodes.Count; i++)
        {
            GraphNodeViewModel node = _vm.Nodes[i];
            double sx = node.X * zoom + panX;
            double sy = node.Y * zoom + panY;
            if (isPsg)
            {
                if (marqueeScreen.Contains(new Point(sx, sy)))
                {
                    matched.Add(node.Id);
                }
            }
            else
            {
                var nodeRect = new Rect(sx, sy, cardW, cardH);
                if (marqueeScreen.Intersects(nodeRect))
                {
                    matched.Add(node.Id);
                }
            }
        }

        _vm.SelectNodes(matched);
    }

    private static Rect NormalizeRect(Point a, Point b)
    {
        double x = Math.Min(a.X, b.X);
        double y = Math.Min(a.Y, b.Y);
        return new Rect(x, y, Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_vm is null)
        {
            return;
        }

        Focus();
        if (_vm.IsQuickAddOpen)
        {
            _vm.CloseQuickAdd();
        }

        Point pt = e.GetPosition(this);
        PointerPointProperties props = e.GetCurrentPoint(this).Properties;

        // 1. Mini-map click/drag pan
        if (props.IsLeftButtonPressed && IsPointInMiniMap(pt))
        {
            _isDraggingMiniMap = true;
            PanViewportFromMiniMapPoint(pt);
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        // 2. Right/Middle button pan (or right-click context menu on release)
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
            bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);

            // 3. Drag-to-connect from connection handle
            GraphNodeViewModel? handleNode = HitTestOutputHandle(pt);
            if (handleNode is not null)
            {
                _connectingSourceNode = handleNode;
                _connectStartScreen = pt;
                _connectPointerScreen = pt;
                _connectTargetNode = null;
                e.Pointer.Capture(this);
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            // 4. Node hit
            GraphNodeViewModel? hit = HitTestNode(pt);
            if (hit is not null)
            {
                if (shift && !_vm.IsMatLoaded)
                {
                    _connectingSourceNode = hit;
                    _connectStartScreen = pt;
                    _connectPointerScreen = pt;
                    _connectTargetNode = null;
                    e.Pointer.Capture(this);
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }

                if (ctrl)
                {
                    _vm.ToggleNodeSelection(hit);
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }

                if (!hit.IsSelected)
                {
                    _vm.SelectedNode = hit;
                }

                _draggingNode = hit;
                _dragStartPointer = pt;
                _draggingNodesSnapshot.Clear();
                if (_vm.SelectedNodeCount > 1 && hit.IsSelected)
                {
                    foreach (GraphNodeViewModel n in _vm.Nodes)
                    {
                        if (n.IsSelected)
                        {
                            _draggingNodesSnapshot.Add((n, n.X, n.Y));
                        }
                    }
                }
                else
                {
                    _draggingNodesSnapshot.Add((hit, hit.X, hit.Y));
                }

                _nodeMoved = false;
                e.Pointer.Capture(this);
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            // 5. Double-click empty canvas -> Quick-Add popup
            if (e.ClickCount == 2)
            {
                double worldX = (pt.X - _vm.PanX) / Math.Max(0.01, _vm.Zoom);
                double worldY = (pt.Y - _vm.PanY) / Math.Max(0.01, _vm.Zoom);
                _vm.OpenQuickAddAt(pt.X, pt.Y, worldX, worldY);
                e.Handled = true;
                return;
            }

            // 6. Ctrl+LeftDrag on empty canvas -> Marquee multi-select
            if (ctrl)
            {
                _isMarqueeSelecting = true;
                _marqueeStart = pt;
                _marqueeCurrent = pt;
                e.Pointer.Capture(this);
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            // 7. Click an edge to highlight/select it
            GraphEdgeViewModel? edgeHit = HitTestEdge(pt);
            if (edgeHit is not null)
            {
                _vm.ClearSelection();
                _vm.SelectedEdge = edgeHit;
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            // 8. Empty canvas pan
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

        if (_isDraggingMiniMap)
        {
            PanViewportFromMiniMapPoint(current);
            e.Handled = true;
            return;
        }

        if (_connectingSourceNode is not null)
        {
            _connectPointerScreen = current;
            GraphNodeViewModel? target = HitTestNode(current);
            _connectTargetNode = target is not null && !ReferenceEquals(target, _connectingSourceNode) ? target : null;
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_isMarqueeSelecting)
        {
            _marqueeCurrent = current;
            SelectNodesInMarquee(NormalizeRect(_marqueeStart, _marqueeCurrent));
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_draggingNode is not null)
        {
            double dx = (current.X - _dragStartPointer.X) / Math.Max(0.01, _vm.Zoom);
            double dy = (current.Y - _dragStartPointer.Y) / Math.Max(0.01, _vm.Zoom);
            if (Math.Abs(current.X - _dragStartPointer.X) > 2.0 || Math.Abs(current.Y - _dragStartPointer.Y) > 2.0)
            {
                _nodeMoved = true;
                for (int i = 0; i < _draggingNodesSnapshot.Count; i++)
                {
                    (GraphNodeViewModel node, double startX, double startY) = _draggingNodesSnapshot[i];
                    _vm.DragNodeTo(node, startX + dx, startY + dy);
                }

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
            return;
        }

        // Passive hover tracking for handles, node glow, and edge hit highlight
        if (IsPointInMiniMap(current))
        {
            if (_hoveredNode is not null || _hoveredEdge is not null)
            {
                _hoveredNode = null;
                _hoveredEdge = null;
                InvalidateVisual();
            }

            return;
        }

        GraphNodeViewModel? nextHoverNode = HitTestOutputHandle(current) ?? HitTestNode(current);
        GraphEdgeViewModel? nextHoverEdge = nextHoverNode is null ? HitTestEdge(current) : null;
        if (!ReferenceEquals(_hoveredNode, nextHoverNode) || !ReferenceEquals(_hoveredEdge, nextHoverEdge))
        {
            _hoveredNode = nextHoverNode;
            _hoveredEdge = nextHoverEdge;
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoveredNode is not null || _hoveredEdge is not null)
        {
            _hoveredNode = null;
            _hoveredEdge = null;
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);

        if (_isDraggingMiniMap)
        {
            _isDraggingMiniMap = false;
            e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }

        if (_connectingSourceNode is not null)
        {
            GraphNodeViewModel src = _connectingSourceNode;
            GraphNodeViewModel? dst = _connectTargetNode;
            Point releasePt = e.GetPosition(this);
            double dist = double.Hypot(releasePt.X - _connectStartScreen.X, releasePt.Y - _connectStartScreen.Y);

            _connectingSourceNode = null;
            _connectTargetNode = null;
            e.Pointer.Capture(null);

            if (_vm is not null)
            {
                if (dst is not null)
                {
                    _vm.ConnectNodes(src.Id, dst.Id);
                }
                else if (dist > 14.0 && _vm.CanAddNode)
                {
                    double worldX = (releasePt.X - _vm.PanX) / Math.Max(0.01, _vm.Zoom);
                    double worldY = (releasePt.Y - _vm.PanY) / Math.Max(0.01, _vm.Zoom);
                    _vm.CreateAndConnectNodeAt(src.Id, worldX, worldY);
                }
            }

            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_isMarqueeSelecting)
        {
            _isMarqueeSelecting = false;
            e.Pointer.Capture(null);
            SelectNodesInMarquee(NormalizeRect(_marqueeStart, e.GetPosition(this)));
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_draggingNode is not null)
        {
            var movedNodes = _draggingNodesSnapshot.Select(static s => s.Node).ToList();
            _draggingNode = null;
            _draggingNodesSnapshot.Clear();
            e.Pointer.Capture(null);
            if (_nodeMoved && _vm is not null)
            {
                _vm.CommitNodesMove(movedNodes);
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
                GraphNodeViewModel? hitNode = HitTestNode(releasePt);
                GraphEdgeViewModel? hitEdge = hitNode is null ? HitTestEdge(releasePt) : null;
                if (hitEdge is not null)
                {
                    _vm.SelectedEdge = hitEdge;
                }

                double worldX = (releasePt.X - _vm.PanX) / Math.Max(0.01, _vm.Zoom);
                double worldY = (releasePt.Y - _vm.PanY) / Math.Max(0.01, _vm.Zoom);
                _vm.PrepareContextMenu(hitNode, worldX, worldY, hitEdge);
                if (ContextMenu is not null)
                {
                    ContextMenu.DataContext = _vm;
                    ContextMenu.Open(this);
                }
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
        _isDraggingMiniMap = false;
        _isMarqueeSelecting = false;
        _connectingSourceNode = null;
        _connectTargetNode = null;
        if (_draggingNode is not null)
        {
            if (_nodeMoved && _vm is not null)
            {
                for (int i = 0; i < _draggingNodesSnapshot.Count; i++)
                {
                    (GraphNodeViewModel node, double startX, double startY) = _draggingNodesSnapshot[i];
                    _vm.DragNodeTo(node, startX, startY);
                }
            }

            _draggingNode = null;
            _draggingNodesSnapshot.Clear();
            _nodeMoved = false;
            InvalidateVisual();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_vm is null)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                if (_connectingSourceNode is not null)
                {
                    _connectingSourceNode = null;
                    _connectTargetNode = null;
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }

                if (_isMarqueeSelecting)
                {
                    _isMarqueeSelecting = false;
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }

                if (_vm.IsQuickAddOpen)
                {
                    _vm.CloseQuickAdd();
                    e.Handled = true;
                    return;
                }

                if (_draggingNode is not null)
                {
                    if (_nodeMoved)
                    {
                        for (int i = 0; i < _draggingNodesSnapshot.Count; i++)
                        {
                            (GraphNodeViewModel node, double startX, double startY) = _draggingNodesSnapshot[i];
                            _vm.DragNodeTo(node, startX, startY);
                        }
                    }

                    _draggingNode = null;
                    _draggingNodesSnapshot.Clear();
                    _nodeMoved = false;
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }

                if (_vm.SelectedNode is not null || _vm.SelectedEdge is not null)
                {
                    _vm.ClearSelection();
                    InvalidateVisual();
                    e.Handled = true;
                }

                break;

            case Key.Space when e.KeyModifiers == KeyModifiers.None:
            {
                double cx = Bounds.Width / 2.0;
                double cy = Bounds.Height / 2.0;
                double worldX = (cx - _vm.PanX) / Math.Max(0.01, _vm.Zoom);
                double worldY = (cy - _vm.PanY) / Math.Max(0.01, _vm.Zoom);
                _vm.OpenQuickAddAt(cx - 140.0, cy - 120.0, worldX, worldY);
                e.Handled = true;
                break;
            }

            case Key.F when e.KeyModifiers == KeyModifiers.None:
                _vm.FrameSelection(Bounds.Width, Bounds.Height);
                e.Handled = true;
                break;

            case Key.M when e.KeyModifiers == KeyModifiers.None:
                _vm.IsMiniMapVisible = !_vm.IsMiniMapVisible;
                e.Handled = true;
                break;

            case Key.P when e.KeyModifiers == KeyModifiers.None:
                if (_vm.IsPsgLoaded)
                {
                    _vm.IsInGamePreview = !_vm.IsInGamePreview;
                    e.Handled = true;
                }

                break;

            case Key.Delete when e.KeyModifiers == KeyModifiers.None:
                if (_vm.DeleteSelection())
                {
                    InvalidateVisual();
                    e.Handled = true;
                }

                break;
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

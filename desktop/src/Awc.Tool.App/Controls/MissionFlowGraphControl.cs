using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Awc.Tool.App.Controls;

public enum FlowNodeKind
{
    Start,
    Section,
    Decision,
    End,
}

public sealed class FlowGraphNode
{
    public string Id { get; init; } = string.Empty;
    public string Token { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string SubLabel { get; init; } = string.Empty;
    public FlowNodeKind Kind { get; init; } = FlowNodeKind.Section;
    public bool IsSelected { get; set; }
    public bool IsPlayable { get; init; }
    public bool IsShared { get; init; }
    public int Column { get; init; }
    public int Row { get; init; }
}

public sealed class FlowGraphEdge
{
    public string FromId { get; init; } = string.Empty;
    public string ToId { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public bool IsDashed { get; init; }
    public bool IsHighlighted { get; init; }
}

public sealed class FlowGraphData
{
    public List<FlowGraphNode> Nodes { get; init; } = [];
    public List<FlowGraphEdge> Edges { get; init; } = [];
}

/// <summary>
/// Interactive flowchart control displaying mission music sections, decision diamonds,
/// and labeled transition arrows. Supports single-click branch-mix toggle,
/// double-click playback, mouse-wheel zoom, and drag-to-pan.
/// </summary>
public sealed class MissionFlowGraphControl : Border
{
    public static readonly StyledProperty<FlowGraphData?> GraphDataProperty =
        AvaloniaProperty.Register<MissionFlowGraphControl, FlowGraphData?>(nameof(GraphData));

    public static readonly StyledProperty<int> HighlightVersionProperty =
        AvaloniaProperty.Register<MissionFlowGraphControl, int>(nameof(HighlightVersion));

    public FlowGraphData? GraphData
    {
        get => GetValue(GraphDataProperty);
        set => SetValue(GraphDataProperty, value);
    }

    public int HighlightVersion
    {
        get => GetValue(HighlightVersionProperty);
        set => SetValue(HighlightVersionProperty, value);
    }

    /// <summary>Raised on left-click of a playable node (play that section immediately).</summary>
    public event Action<string>? NodeClicked;

    /// <summary>Raised on right-click of a playable node (toggle selection in branch mix).</summary>
    public event Action<string>? NodeRightClicked;

    private readonly Canvas _canvas = new();
    private readonly ScaleTransform _scale = new(1.0, 1.0);
    private readonly TranslateTransform _pan = new(24, 24);
    private bool _panning;
    private Point _panStart;
    private double _panOriginX;
    private double _panOriginY;

    // Layout constants
    private const double NodeW = 192;
    private const double NodeH = 54;
    private const double DiamondW = 160;
    private const double DiamondH = 74;
    private const double ColGap = 296;
    private const double RowGap = 112;

    // Palette matching the app's Vice-City dark theme
    private static readonly IBrush BgBrush = new SolidColorBrush(Color.Parse("#14111D"));
    private static readonly IBrush SectionFill = new SolidColorBrush(Color.Parse("#22263C"));
    private static readonly IBrush SectionBorder = new SolidColorBrush(Color.Parse("#4C5D8A"));
    private static readonly IBrush SelectedFill = new SolidColorBrush(Color.Parse("#442829"));
    private static readonly IBrush SelectedBorder = new SolidColorBrush(Color.Parse("#FF8A6C"));
    private static readonly IBrush PillFill = new SolidColorBrush(Color.Parse("#1D3354"));
    private static readonly IBrush PillBorder = new SolidColorBrush(Color.Parse("#5FA8FF"));
    private static readonly IBrush DecisionFill = new SolidColorBrush(Color.Parse("#231D30"));
    private static readonly IBrush DecisionBorder = new SolidColorBrush(Color.Parse("#F5B971"));
    private static readonly IBrush EdgeNormal = new SolidColorBrush(Color.Parse("#66779E"));
    private static readonly IBrush EdgeHighlight = new SolidColorBrush(Color.Parse("#FF8A6C"));
    private static readonly IBrush TextMain = new SolidColorBrush(Color.Parse("#F3F0FA"));
    private static readonly IBrush TextSub = new SolidColorBrush(Color.Parse("#A9A4BC"));
    private static readonly IBrush LabelBg = new SolidColorBrush(Color.Parse("#E614111D"));

    public MissionFlowGraphControl()
    {
        Background = BgBrush;
        ClipToBounds = true;
        CornerRadius = new CornerRadius(8);

        var tg = new TransformGroup();
        tg.Children.Add(_scale);
        tg.Children.Add(_pan);
        _canvas.RenderTransform = tg;
        _canvas.RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Absolute);

        Child = _canvas;

        PointerWheelChanged += OnWheel;
        PointerPressed += OnPanStart;
        PointerMoved += OnPanMove;
        PointerReleased += OnPanEnd;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == GraphDataProperty || change.Property == HighlightVersionProperty)
        {
            if (change.Property == GraphDataProperty)
            {
                _scale.ScaleX = 0.92;
                _scale.ScaleY = 0.92;
                _pan.X = 24;
                _pan.Y = 20;
            }
            RebuildVisuals();
        }
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        double factor = e.Delta.Y > 0 ? 1.12 : 1.0 / 1.12;
        double next = Math.Clamp(_scale.ScaleX * factor, 0.35, 2.2);
        _scale.ScaleX = next;
        _scale.ScaleY = next;
        e.Handled = true;
    }

    private void OnPanStart(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == this || e.Source == _canvas)
        {
            _panning = true;
            _panStart = e.GetPosition(this);
            _panOriginX = _pan.X;
            _panOriginY = _pan.Y;
            e.Pointer.Capture(this);
            Cursor = new Cursor(StandardCursorType.SizeAll);
        }
    }

    private void OnPanMove(object? sender, PointerEventArgs e)
    {
        if (!_panning) return;
        var pt = e.GetPosition(this);
        _pan.X = _panOriginX + (pt.X - _panStart.X);
        _pan.Y = _panOriginY + (pt.Y - _panStart.Y);
    }

    private void OnPanEnd(object? sender, PointerReleasedEventArgs e)
    {
        if (!_panning) return;
        _panning = false;
        e.Pointer.Capture(null);
        Cursor = Cursor.Default;
    }

    private void RebuildVisuals()
    {
        _canvas.Children.Clear();
        var data = GraphData;
        if (data is null || data.Nodes.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "Select a mission or score subgroup to view its flow graph.",
                Foreground = TextSub,
                FontSize = 12.5,
            };
            Canvas.SetLeft(empty, 16);
            Canvas.SetTop(empty, 16);
            _canvas.Children.Add(empty);
            return;
        }

        // Compute center positions for every node.
        var centers = new Dictionary<string, Point>(StringComparer.Ordinal);
        double maxX = 0, maxY = 0;
        foreach (var n in data.Nodes)
        {
            double cx = n.Column * ColGap + NodeW * 0.5;
            double cy = n.Row * RowGap + DiamondH * 0.5;
            centers[n.Id] = new Point(cx, cy);
            maxX = Math.Max(maxX, cx + NodeW * 0.7);
            maxY = Math.Max(maxY, cy + RowGap * 0.8);
        }

        _canvas.Width = Math.Max(800, maxX + 40);
        _canvas.Height = Math.Max(400, maxY + 40);

        // 1. Draw edges first (behind nodes).
        foreach (var edge in data.Edges)
        {
            if (!centers.TryGetValue(edge.FromId, out var from) || !centers.TryGetValue(edge.ToId, out var to))
                continue;

            bool isH = edge.IsHighlighted;
            var stroke = isH ? EdgeHighlight : EdgeNormal;
            double thickness = isH ? 2.4 : 1.5;

            // Connect from edge of node to edge of target smoothly.
            Point p1, p2;
            if (Math.Abs(to.Y - from.Y) > Math.Abs(to.X - from.X))
            {
                double dirY = to.Y >= from.Y ? 1 : -1;
                p1 = new Point(from.X, from.Y + dirY * (NodeH * 0.5));
                p2 = new Point(to.X, to.Y - dirY * (NodeH * 0.5 + 4));
            }
            else
            {
                double dirX = to.X >= from.X ? 1 : -1;
                p1 = new Point(from.X + dirX * (NodeW * 0.45), from.Y);
                p2 = new Point(to.X - dirX * (NodeW * 0.45 + 4), to.Y);
            }

            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(p1, false);
                double midX = (p1.X + p2.X) * 0.5;
                double midY = (p1.Y + p2.Y) * 0.5;
                if (Math.Abs(p2.Y - p1.Y) > 10 && Math.Abs(p2.X - p1.X) > 10)
                {
                    ctx.CubicBezierTo(new Point(midX, p1.Y), new Point(midX, p2.Y), p2);
                }
                else
                {
                    ctx.LineTo(p2);
                }
            }

            var path = new Avalonia.Controls.Shapes.Path
            {
                Data = geo,
                Stroke = stroke,
                StrokeThickness = thickness,
                StrokeDashArray = edge.IsDashed ? [5, 4] : null,
            };
            _canvas.Children.Add(path);

            // Arrowhead
            double angle = Math.Atan2(p2.Y - p1.Y, p2.X - p1.X);
            if (Math.Abs(p2.Y - p1.Y) > 10 && Math.Abs(p2.X - p1.X) > 10)
                angle = 0; // bezier arrives horizontally
            if (p2.X < p1.X && Math.Abs(p2.Y - p1.Y) > 10 && Math.Abs(p2.X - p1.X) > 10)
                angle = Math.PI;

            const double aLen = 8.5;
            var ah = new Polygon
            {
                Fill = stroke,
                Points =
                [
                    p2,
                    new Point(p2.X - aLen * Math.Cos(angle - 0.42), p2.Y - aLen * Math.Sin(angle - 0.42)),
                    new Point(p2.X - aLen * Math.Cos(angle + 0.42), p2.Y - aLen * Math.Sin(angle + 0.42)),
                ],
            };
            _canvas.Children.Add(ah);

            if (!string.IsNullOrWhiteSpace(edge.Label))
            {
                var lbl = new Border
                {
                    Background = LabelBg,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(4, 1),
                    Child = new TextBlock
                    {
                        Text = edge.Label,
                        FontSize = 10.5,
                        Foreground = isH ? EdgeHighlight : TextSub,
                        FontWeight = isH ? FontWeight.SemiBold : FontWeight.Normal,
                    },
                };
                lbl.Measure(Size.Infinity);
                Canvas.SetLeft(lbl, (p1.X + p2.X) * 0.5 - lbl.DesiredSize.Width * 0.5);
                Canvas.SetTop(lbl, (p1.Y + p2.Y) * 0.5 - lbl.DesiredSize.Height * 0.5 - 2);
                _canvas.Children.Add(lbl);
            }
        }

        // 2. Draw nodes.
        foreach (var node in data.Nodes)
        {
            var c = centers[node.Id];
            Control visual = node.Kind == FlowNodeKind.Decision
                ? BuildDecisionVisual(node)
                : BuildBoxVisual(node);

            double w = node.Kind == FlowNodeKind.Decision ? DiamondW : NodeW;
            double h = node.Kind == FlowNodeKind.Decision ? DiamondH : NodeH;
            Canvas.SetLeft(visual, c.X - w * 0.5);
            Canvas.SetTop(visual, c.Y - h * 0.5);

            if (node.IsPlayable && !string.IsNullOrWhiteSpace(node.Token))
            {
                visual.Cursor = new Cursor(StandardCursorType.Hand);
                ToolTip.SetTip(visual, $"{node.Label}\nLeft-click: play now · Right-click: toggle in branch mix");
                string token = node.Token;
                visual.PointerPressed += (_, e) =>
                {
                    var props = e.GetCurrentPoint(visual).Properties;
                    if (props.IsLeftButtonPressed)
                    {
                        Dispatcher.UIThread.Post(() => NodeClicked?.Invoke(token));
                        e.Handled = true;
                    }
                    else if (props.IsRightButtonPressed)
                    {
                        Dispatcher.UIThread.Post(() => NodeRightClicked?.Invoke(token));
                        e.Handled = true;
                    }
                };
            }

            _canvas.Children.Add(visual);
        }
    }

    private static Control BuildBoxVisual(FlowGraphNode node)
    {
        bool isPill = node.Kind is FlowNodeKind.Start or FlowNodeKind.End;
        IBrush fill = node.IsSelected
            ? SelectedFill
            : isPill ? PillFill : SectionFill;
        IBrush border = node.IsSelected
            ? SelectedBorder
            : isPill ? PillBorder : SectionBorder;

        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Spacing = 2,
        };
        stack.Children.Add(new TextBlock
        {
            Text = node.Label,
            FontSize = 11.5,
            FontWeight = node.IsSelected ? FontWeight.Bold : FontWeight.SemiBold,
            Foreground = node.IsSelected ? SelectedBorder : TextMain,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = NodeW - 20,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        if (!string.IsNullOrWhiteSpace(node.SubLabel))
        {
            stack.Children.Add(new TextBlock
            {
                Text = node.SubLabel,
                FontSize = 10,
                FontFamily = new FontFamily("Consolas,Monospace"),
                Foreground = TextSub,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
        }

        return new Border
        {
            Width = NodeW,
            Height = NodeH,
            Background = fill,
            BorderBrush = border,
            BorderThickness = new Thickness(node.IsSelected ? 2.4 : 1.4),
            CornerRadius = new CornerRadius(isPill ? 27 : 10),
            Padding = new Thickness(10, 4),
            Child = stack,
        };
    }

    private static Control BuildDecisionVisual(FlowGraphNode node)
    {
        var grid = new Grid { Width = DiamondW, Height = DiamondH };
        grid.Children.Add(new Polygon
        {
            Fill = DecisionFill,
            Stroke = DecisionBorder,
            StrokeThickness = 1.6,
            Points =
            [
                new Point(DiamondW * 0.5, 2),
                new Point(DiamondW - 2, DiamondH * 0.5),
                new Point(DiamondW * 0.5, DiamondH - 2),
                new Point(2, DiamondH * 0.5),
            ],
        });
        grid.Children.Add(new TextBlock
        {
            Text = node.Label,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = DecisionBorder,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = DiamondW - 56,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        return grid;
    }
}

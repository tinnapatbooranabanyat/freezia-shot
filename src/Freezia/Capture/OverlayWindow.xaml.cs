using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Freezia.Native;
using Freezia.UI;

namespace Freezia.Capture;

/// <summary>
/// Full-screen frozen-screenshot overlay for ONE monitor. All selection state lives in
/// <see cref="CaptureSession"/>; this window only renders it in its own DIP space and forwards input.
/// </summary>
public partial class OverlayWindow : Window
{
    private readonly CaptureSession _session;
    private readonly ImageBrush _loupeBrush;
    private readonly Rectangle[] _handles = new Rectangle[8];

    public MonitorInfo Monitor { get; }

    public OverlayWindow(CaptureSession session, MonitorInfo monitor, PixelImage shot)
    {
        InitializeComponent();
        _session = session;
        Monitor = monitor;

        HintText.Text = Strings.OverlayHint;
        FullText.Text = Strings.OverlayFullScreen;
        AllText.Text = Strings.OverlayAllScreens;
        CancelText.Text = Strings.OverlayCancel;
        Actions.Requested += o => _session.Finish(o);

        // Frozen screenshot for this monitor.
        var local = monitor.Bounds.Intersect(shot.Bounds).Offset(-shot.OriginX, -shot.OriginY);
        if (!local.IsEmpty)
        {
            var crop = new CroppedBitmap(shot.Source, new Int32Rect(local.X, local.Y, local.Width, local.Height));
            crop.Freeze();
            Shot.Source = crop;
        }

        _loupeBrush = new ImageBrush(shot.Source)
        {
            ViewboxUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.Fill,
            TileMode = TileMode.None,
        };
        RenderOptions.SetBitmapScalingMode(_loupeBrush, BitmapScalingMode.NearestNeighbor);
        LoupeImage.Fill = _loupeBrush;

        for (int i = 0; i < 8; i++)
        {
            _handles[i] = new Rectangle
            {
                Fill = Brushes.White,
                Stroke = (Brush)FindResource("AccentBrush"),
                Visibility = Visibility.Collapsed,
            };
            Handles.Children.Add(_handles[i]);
        }

        // Rough initial placement; the exact physical bounds are applied once the HWND exists.
        Left = monitor.Bounds.X / monitor.Scale;
        Top = monitor.Bounds.Y / monitor.Scale;
        Width = monitor.Bounds.Width / monitor.Scale;
        Height = monitor.Bounds.Height / monitor.Scale;

        SourceInitialized += (_, _) =>
        {
            WindowHelper.MakeToolWindow(this);
            ApplyBounds();
        };
        Loaded += (_, _) => { ApplyBounds(); _session.RefreshAll(); };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => { ApplyBounds(); _session.RefreshAll(); });
        SizeChanged += (_, _) => _session.RefreshAll();

        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
        MouseRightButtonUp += (_, e) => { e.Handled = true; _session.RightClick(); };
        MouseWheel += (_, e) => { _session.Wheel(e.Delta); e.Handled = true; };
        LostMouseCapture += (_, _) => _session.MouseCaptureLost();
    }

    private void ApplyBounds() => WindowHelper.SetPhysicalBounds(this, Monitor.Bounds);

    public IntPtr Handle => new WindowInteropHelper(this).Handle;

    public void FocusOverlay()
    {
        try
        {
            NativeMethods.ForceForeground(Handle);
            Activate();
            Focus();
        }
        catch
        {
            // keys are routed through the global hook anyway
        }
    }

    // ---------------- coordinate mapping ----------------

    /// <summary>Physical pixels per DIP in this window.</summary>
    private double K => Root.ActualWidth > 0 ? Monitor.Bounds.Width / Root.ActualWidth : Monitor.Scale;

    private double ToLocalX(double px) => (px - Monitor.Bounds.X) / K;
    private double ToLocalY(double py) => (py - Monitor.Bounds.Y) / K;

    private Rect ToLocal(PxRect r) => new(ToLocalX(r.X), ToLocalY(r.Y), r.Width / K, r.Height / K);

    // ---------------- input ----------------

    private static bool Shift => Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

    /// <summary>Physical screen position of a mouse event inside this window (exact at event time).</summary>
    private (int X, int Y) EventPosition(MouseEventArgs e)
    {
        var p = e.GetPosition(Root);
        double k = K;
        return ((int)Math.Floor(Monitor.Bounds.X + p.X * k), (int)Math.Floor(Monitor.Bounds.Y + p.Y * k));
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        var (x, y) = EventPosition(e);
        CaptureMouse();
        _session.MouseDown(x, y, Shift, e.ClickCount);
        e.Handled = true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(Root);
        bool inside = p.X >= 0 && p.Y >= 0 && p.X < Root.ActualWidth && p.Y < Root.ActualHeight;
        var (x, y) = inside ? EventPosition(e) : Monitors.CursorPosition();
        _session.MouseMove(x, y, Shift);
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        var p = e.GetPosition(Root);
        bool inside = p.X >= 0 && p.Y >= 0 && p.X < Root.ActualWidth && p.Y < Root.ActualHeight;
        var (x, y) = inside ? EventPosition(e) : Monitors.CursorPosition();
        _session.MouseUp(x, y, Shift); // before releasing capture (LostMouseCapture would end the drag too)
        if (IsMouseCaptured) ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => _session.Finish(CaptureOutcome.Cancel);
    private void OnFullScreen(object sender, RoutedEventArgs e) => _session.FullScreen(Monitor);
    private void OnAllScreens(object sender, RoutedEventArgs e) => _session.Finish(CaptureOutcome.AllScreens);

    // ---------------- rendering ----------------

    /// <summary>
    /// Top center by default; otherwise the first free spot (bottom center, then the corners) that the
    /// selection, the action bar and the drawing toolbars don't cover. With drawing tools the selection is
    /// covered by the edit window, so a bar under it could not be seen or clicked.
    /// </summary>
    private void PlaceTopBar(CaptureSession s, double w, double h)
    {
        TopBar.HorizontalAlignment = HorizontalAlignment.Left;
        TopBar.VerticalAlignment = VerticalAlignment.Top;
        var obstacles = new System.Collections.Generic.List<Rect>();
        double pad = 6;
        void Add(PxRect r)
        {
            if (r.Intersect(Monitor.Bounds).IsEmpty) return;
            var lr = ToLocal(r);
            lr.Inflate(pad, pad);
            obstacles.Add(lr);
        }
        if (s.HasSelection) Add(s.Selection);
        if (s.Editor != null) foreach (var r in s.Editor.CoveredAreas()) Add(r);
        if (ActionBar.Visibility == Visibility.Visible)
        {
            var ar = new Rect(Canvas.GetLeft(ActionBar), Canvas.GetTop(ActionBar), ActionBar.DesiredSize.Width, ActionBar.DesiredSize.Height);
            ar.Inflate(pad, pad);
            obstacles.Add(ar);
        }

        // full bar first; when there is no room, the same bar without the hint text (narrower)
        HintText.Visibility = Visibility.Visible;
        if (FindSpot(obstacles, w, h) is not Point pick)
        {
            HintText.Visibility = Visibility.Collapsed;
            pick = FindSpot(obstacles, w, h) ?? new Point((w - TopBar.DesiredSize.Width) / 2, 18);
        }
        TopBar.Margin = new Thickness(Math.Max(0, pick.X), Math.Max(0, pick.Y), 0, 0);
    }

    /// <summary>Top or bottom row: center, then the corners, then right beside each obstacle.</summary>
    private Point? FindSpot(System.Collections.Generic.List<Rect> obstacles, double w, double h)
    {
        TopBar.Margin = new Thickness(0);
        // the hint text may just have been hidden: measure again now, not at the next layout pass
        (TopBar.Child as UIElement)?.InvalidateMeasure();
        TopBar.InvalidateMeasure();
        TopBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double bw = TopBar.DesiredSize.Width, bh = TopBar.DesiredSize.Height, m = 18;
        if (bw > w - 2 * m) return null;
        foreach (double y in new[] { m, h - bh - m })
        {
            var xs = new System.Collections.Generic.List<double> { (w - bw) / 2, m, w - bw - m };
            foreach (var o in obstacles)
            {
                xs.Add(o.Left - bw - 1);
                xs.Add(o.Right + 1);
            }
            foreach (double x0 in xs)
            {
                double x = Math.Clamp(x0, m, w - bw - m);
                var r = new Rect(x, y, bw, bh);
                bool free = true;
                foreach (var o in obstacles)
                    if (o.IntersectsWith(r)) { free = false; break; }
                if (free) return new Point(x, y);
            }
        }
        return null;
    }

    private VisualBrush? _ghostBrush;

    /// <summary>
    /// Show the drawings of the capture editor on this monitor, clipped to the selection. Used while the
    /// edit window is hidden (dragging the frame, frame across monitors with different DPI).
    /// </summary>
    private void RenderGhost(CaptureSession s)
    {
        var ed = s.Editor;
        PxRect selOnMon = s.HasSelection ? s.Selection.Intersect(Monitor.Bounds) : default;
        if (ed == null || selOnMon.IsEmpty || ed.Surface.Items.Count == 0 || ed.HostVisible)
        {
            Ghost.Visibility = Visibility.Collapsed;
            return;
        }
        if (_ghostBrush == null || _ghostBrush.Visual != ed.Surface.ExportRoot)
        {
            _ghostBrush = new VisualBrush(ed.Surface.ExportRoot)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                ViewportUnits = BrushMappingMode.RelativeToBoundingBox,
                Stretch = Stretch.Fill,
            };
            RenderOptions.SetBitmapScalingMode(_ghostBrush, BitmapScalingMode.NearestNeighbor);
            Ghost.Fill = _ghostBrush;
        }
        // this monitor in shot (image) pixels -> the whole window
        var m = Monitor.Bounds;
        _ghostBrush.Viewbox = new Rect(m.X - s.Shot.OriginX, m.Y - s.Shot.OriginY, m.Width, m.Height);
        Ghost.Width = Root.ActualWidth;
        Ghost.Height = Root.ActualHeight;
        Canvas.SetLeft(Ghost, 0);
        Canvas.SetTop(Ghost, 0);
        Ghost.Clip = new RectangleGeometry(ToLocal(s.Selection));
        Ghost.Visibility = Visibility.Visible;
    }

    public void SetCursorShape(Cursor c)
    {
        if (Cursor != c) Cursor = c;
    }

    public void Render(CaptureSession s)
    {
        double w = Root.ActualWidth, h = Root.ActualHeight;
        if (w <= 0 || h <= 0) return;
        double k = K;
        double onePx = 1.0 / k;

        // ---- dim + selection ----
        var full = new RectangleGeometry(new Rect(0, 0, w, h));
        PxRect selOnMon = s.HasSelection ? s.Selection.Intersect(Monitor.Bounds) : default;
        if (s.HasSelection && !selOnMon.IsEmpty)
        {
            Rect sel = ToLocal(s.Selection);
            var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
            group.Children.Add(full);
            group.Children.Add(new RectangleGeometry(sel));
            Dim.Data = group;

            SelBorder.Visibility = Visibility.Visible;
            SelBorder.StrokeThickness = onePx;
            Canvas.SetLeft(SelBorder, sel.X - onePx);
            Canvas.SetTop(SelBorder, sel.Y - onePx);
            SelBorder.Width = sel.Width + 2 * onePx;
            SelBorder.Height = sel.Height + 2 * onePx;

            bool showHandles = s.Mode != DragMode.Creating;
            double hs = 7, half = hs / 2;
            double[] xs = { sel.Left, sel.Left + sel.Width / 2, sel.Right };
            double[] ys = { sel.Top, sel.Top + sel.Height / 2, sel.Bottom };
            // order matches SelectionHandle enum: NW, N, NE, E, SE, S, SW, W
            (int, int)[] idx = { (0, 0), (1, 0), (2, 0), (2, 1), (2, 2), (1, 2), (0, 2), (0, 1) };
            for (int i = 0; i < 8; i++)
            {
                var r = _handles[i];
                r.Visibility = showHandles ? Visibility.Visible : Visibility.Collapsed;
                r.Width = r.Height = hs;
                r.StrokeThickness = onePx;
                Canvas.SetLeft(r, xs[idx[i].Item1] - half);
                Canvas.SetTop(r, ys[idx[i].Item2] - half);
            }
        }
        else
        {
            SelBorder.Visibility = Visibility.Collapsed;
            foreach (var r in _handles) r.Visibility = Visibility.Collapsed;
            // no selection yet: light up the window / element a click would select
            if (s.Hover is PxRect hv && !hv.Intersect(Monitor.Bounds).IsEmpty)
            {
                Rect hr = ToLocal(hv);
                var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
                group.Children.Add(full);
                group.Children.Add(new RectangleGeometry(hr));
                Dim.Data = group;
            }
            else
            {
                Dim.Data = full;
            }
        }

        if (s.Hover is PxRect hover && !hover.Intersect(Monitor.Bounds).IsEmpty)
        {
            Rect hr = ToLocal(hover);
            double t = 2 * onePx;
            HoverBorder.Visibility = Visibility.Visible;
            HoverBorder.StrokeThickness = t;
            HoverBorder.StrokeDashArray = s.HoverIsElement ? null : new DoubleCollection { 4, 3 };
            Canvas.SetLeft(HoverBorder, hr.X);
            Canvas.SetTop(HoverBorder, hr.Y);
            HoverBorder.Width = Math.Max(0, hr.Width);
            HoverBorder.Height = Math.Max(0, hr.Height);
        }
        else
        {
            HoverBorder.Visibility = Visibility.Collapsed;
        }

        // ---- size label (on the monitor holding the selection's top-left) ----
        if (s.HasSelection && s.LabelMonitor == Monitor)
        {
            Rect sel = ToLocal(s.Selection);
            SizeText.Text = $"{s.Selection.Width} × {s.Selection.Height}";
            SizeLabel.Visibility = Visibility.Visible;
            SizeLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var ls = SizeLabel.DesiredSize;
            double lx = Math.Clamp(sel.X, 4, Math.Max(4, w - ls.Width - 4));
            double ly = sel.Y - ls.Height - 6;
            if (ly < 4) ly = sel.Y + 6;
            Canvas.SetLeft(SizeLabel, lx);
            Canvas.SetTop(SizeLabel, ly);
        }
        else if (s.Hover is PxRect hl && (Monitor.Bounds.Contains(hl.X, hl.Y) || (!hl.Intersect(Monitor.Bounds).IsEmpty && !s.AnyMonitorContains(hl.X, hl.Y))))
        {
            Rect r = ToLocal(hl);
            SizeText.Text = $"{hl.Width} × {hl.Height}";
            SizeLabel.Visibility = Visibility.Visible;
            SizeLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var ls = SizeLabel.DesiredSize;
            double lx = Math.Clamp(r.X, 4, Math.Max(4, w - ls.Width - 4));
            double ly = r.Y - ls.Height - 6;
            if (ly < 4) ly = Math.Max(4, r.Y + 6);
            Canvas.SetLeft(SizeLabel, lx);
            Canvas.SetTop(SizeLabel, ly);
        }
        else
        {
            SizeLabel.Visibility = Visibility.Collapsed;
        }

        // ---- drawings (screen-anchored, clipped to the selection) ----
        RenderGhost(s);

        // ---- action bar (with drawing tools it lives in its own window next to the tools) ----
        if (s.HasSelection && s.Mode == DragMode.None && s.ActionMonitor == Monitor && s.Editor == null)
        {
            ActionBar.Visibility = Visibility.Visible;
            ActionBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var bs = ActionBar.DesiredSize;
            Rect sel = ToLocal(s.Selection);
            double bx = sel.Right - bs.Width;
            double by = sel.Bottom + 8;
            if (by + bs.Height > h - 4)
            {
                by = sel.Top - bs.Height - 8;                       // above
                if (by < 4) by = sel.Bottom - bs.Height - 8;       // inside, bottom
            }
            bx = Math.Clamp(bx, 4, Math.Max(4, w - bs.Width - 4));
            by = Math.Clamp(by, 4, Math.Max(4, h - bs.Height - 4));
            Canvas.SetLeft(ActionBar, bx);
            Canvas.SetTop(ActionBar, by);
        }
        else
        {
            ActionBar.Visibility = Visibility.Collapsed;
        }

        if (s.PickColorMode)
        {
            HintText.Text = s.PickColorHint ?? Strings.PickColorHint;
            BtnFull.Visibility = BtnAll.Visibility = Visibility.Collapsed;
        }
        else if (s.Editor != null && s.HasSelection)
        {
            // letters pick drawing tools now: F / A are buttons only
            HintText.Text = s.Eyedropping ? Strings.PickerEyedropperHint : s.IsCrossDpi ? Strings.OverlayCrossDpi : Strings.OverlayHintTools;
            FullKey.Visibility = AllKey.Visibility = Visibility.Collapsed;
        }
        else
        {
            HintText.Text = Strings.OverlayHint;
            FullKey.Visibility = AllKey.Visibility = Visibility.Visible;
        }

        // ---- top bar: hidden while dragging; placed where the selection / toolbars don't cover it ----
        TopBar.Visibility = s.Mode == DragMode.None ? Visibility.Visible : Visibility.Collapsed;
        if (TopBar.Visibility == Visibility.Visible) PlaceTopBar(s, w, h);

        // ---- loupe ----
        var (cx, cy) = s.Cursor;
        bool cursorHere = Monitor.Bounds.Contains(cx, cy);
        if (cursorHere && s.ShowLoupe)
        {
            int ix = cx - s.Shot.OriginX, iy = cy - s.Shot.OriginY;
            _loupeBrush.Viewbox = new Rect(ix - 7, iy - 7, 15, 15);
            var c = s.Shot.GetPixel(ix, iy);
            LoupeSwatch.Background = new SolidColorBrush(c);
            LoupeHex.Text = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            LoupePos.Text = $"X: {cx}   Y: {cy}";
            Loupe.Visibility = Visibility.Visible;

            double lx = ToLocalX(cx) + 22, ly = ToLocalY(cy) + 22;
            const double lw = 136, lh = 180;
            if (lx + lw > w - 4) lx = ToLocalX(cx) - lw - 22;
            if (ly + lh > h - 4) ly = ToLocalY(cy) - lh - 22;
            Canvas.SetLeft(Loupe, Math.Max(4, lx));
            Canvas.SetTop(Loupe, Math.Max(4, ly));
        }
        else
        {
            Loupe.Visibility = Visibility.Collapsed;
        }
    }
}

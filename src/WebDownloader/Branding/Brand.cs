using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace WebDownloader.Branding;

/// <summary>
/// Shared app branding: a 256×256 squircle logo (gradient + soft highlight + app glyph), the icon renderer and the
/// animated splash screen. Each app supplies one <see cref="BrandLogo"/> subclass; everything else is identical
/// across the app family (WTU, Drawers, UltiMacro, WebDownloader, App Mover, Partition Editor).
/// </summary>
public abstract class BrandLogo
{
    public const double Size = 256;
    public static readonly Rect Squircle = new(8, 8, 240, 240);
    public const double Radius = 58;

    public abstract string Name { get; }
    public abstract string Subtitle { get; }
    public abstract string Tagline { get; }
    /// <summary>Gradient start (top-left) and end (bottom-right) of the squircle.</summary>
    public abstract Color A { get; }
    public abstract Color B { get; }
    /// <summary>Accent used for the splash glow, pulse ring and progress bar.</summary>
    public virtual Color Glow => A;

    /// <summary>Static glyph for the icon. <paramref name="detailed"/> is false for 16–24 px.</summary>
    protected abstract void DrawGlyph(DrawingGroup g, bool detailed);

    /// <summary>Animated glyph for the splash, drawn onto a 256×256 canvas. Glyph motion should run from ~0.3 s to ~1.3 s
    /// and end exactly in the static icon's state.</summary>
    public abstract void BuildGlyph(Canvas c, Animator a);

    // ---------------- shared pieces ----------------

    public Brush Background() => F(new LinearGradientBrush([new GradientStop(A, 0), new GradientStop(B, 1)], new Point(0, 0), new Point(1, 1)));

    public static Brush Highlight() => F(new RadialGradientBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF), Color.FromArgb(0, 0xFF, 0xFF, 0xFF))
    { Center = new Point(0.25, 0.15), GradientOrigin = new Point(0.25, 0.15), RadiusX = 0.8, RadiusY = 0.6 });

    public static Geometry SquircleGeometry() => F(new RectangleGeometry(Squircle, Radius, Radius));

    public Drawing Create(bool detailed = true)
    {
        var dg = new DrawingGroup();
        dg.Children.Add(new GeometryDrawing(Background(), null, SquircleGeometry()));
        if (detailed) dg.Children.Add(new GeometryDrawing(Highlight(), null, SquircleGeometry()));
        DrawGlyph(dg, detailed);
        dg.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, Size, Size))));
        dg.Freeze();
        return dg;
    }

    public DrawingImage Image(bool detailed = true) => F(new DrawingImage(Create(detailed)));

    public byte[] RenderPng(int px)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(px / Size, px / Size));
            dc.DrawDrawing(Create(detailed: px > 24));
        }
        var rtb = new RenderTargetBitmap(px, px, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    /// <summary>Writes a multi-size .ico (PNG entries, 16–256 px) plus logo-256.png.</summary>
    public void RenderIcon(string dir, string icoName = "app.ico")
    {
        Directory.CreateDirectory(dir);
        int[] sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];
        var pngs = sizes.Select(RenderPng).ToList();
        using (var fs = File.Create(System.IO.Path.Combine(dir, icoName)))
        using (var w = new BinaryWriter(fs))
        {
            w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                w.Write((byte)0); w.Write((byte)0);
                w.Write((short)1); w.Write((short)32);
                w.Write(pngs[i].Length); w.Write(offset);
                offset += pngs[i].Length;
            }
            foreach (var p in pngs) w.Write(p);
        }
        File.WriteAllBytes(System.IO.Path.Combine(dir, "logo-256.png"), pngs[^1]);
    }

    // ---------------- helpers for subclasses ----------------

    protected static T F<T>(T f) where T : Freezable { f.Freeze(); return f; }
    protected static Color C(uint argb) => Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
    protected static Brush Solid(uint argb) => F(new SolidColorBrush(C(argb)));
    protected static Brush Grad(uint a, uint b, double angle = 45) =>
        F(new LinearGradientBrush(C(a), C(b), angle));
    protected static Geometry RR(double x, double y, double w, double h, double r) => F(new RectangleGeometry(new Rect(x, y, w, h), r, r));
    protected static Geometry Circle(double cx, double cy, double r) => F(new EllipseGeometry(new Point(cx, cy), r, r));
    protected static Geometry Poly(params Point[] pts)
    {
        var fig = new PathFigure(pts[0], pts.Skip(1).Select(p => (PathSegment)new LineSegment(p, true)), true);
        return F(new PathGeometry([fig]));
    }
    protected static Pen P(Brush b, double th, PenLineCap cap = PenLineCap.Round, DashStyle? dash = null) =>
        F(new Pen(b, th) { StartLineCap = cap, EndLineCap = cap, LineJoin = PenLineJoin.Round, DashCap = cap, DashStyle = dash ?? DashStyles.Solid });

    protected static void Fill(DrawingGroup g, Brush b, Geometry geo, Pen? pen = null) => g.Children.Add(new GeometryDrawing(b, pen, geo));

    /// <summary>A Path on the canvas, with an optional render transform.</summary>
    protected static Path Shape(Canvas c, Geometry geo, Brush? fill, Brush? stroke = null, double th = 0, Transform? t = null, double opacity = 1)
    {
        var p = new Path { Data = geo, Fill = fill, Stroke = stroke, StrokeThickness = th, Opacity = opacity, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
        if (t != null) p.RenderTransform = t;
        c.Children.Add(p);
        return p;
    }

    /// <summary>A full-size layer that groups shapes and animates as one.</summary>
    protected static Canvas Layer(Canvas parent, Transform? t = null, double opacity = 1)
    {
        var l = new Canvas { Width = Size, Height = Size, Opacity = opacity };
        if (t != null) l.RenderTransform = t;
        parent.Children.Add(l);
        return l;
    }
}

/// <summary>Collects double animations; the splash turns them into one storyboard.</summary>
public sealed class Animator
{
    public readonly List<(DependencyObject el, string path, double? from, double to, double begin, double dur, IEasingFunction? ease)> Items = [];

    public static readonly IEasingFunction Out = new CubicEase { EasingMode = EasingMode.EaseOut };
    public static readonly IEasingFunction In = new CubicEase { EasingMode = EasingMode.EaseIn };
    public static readonly IEasingFunction InOut = new CubicEase { EasingMode = EasingMode.EaseInOut };
    public static readonly IEasingFunction Linear = new PowerEase { Power = 1 };
    public static IEasingFunction Back(double a = 0.45) => new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = a };
    public static IEasingFunction Elastic(int osc = 1, double spring = 4) => new ElasticEase { EasingMode = EasingMode.EaseOut, Oscillations = osc, Springiness = spring };

    public void Add(DependencyObject el, string path, double? from, double to, double begin, double dur, IEasingFunction? ease = null) =>
        Items.Add((el, path, from, to, begin, dur, ease));
}

/// <summary>
/// ~2.6 s intro shared by the app family: a dark card, the squircle pops in with a twist, the app's own glyph
/// animation plays, a pulse ring and shine sweep follow, then the name rises in letter by letter.
/// Click or any key skips it. Raises <see cref="Finished"/> once.
/// </summary>
public sealed class SplashWindow : Window
{
    public event Action? Finished;
    private readonly BrandLogo _brand;
    private readonly Animator _a = new();
    private bool _done;
    private Storyboard? _sb;
    private readonly Grid _root = new() { Margin = new Thickness(24), RenderTransformOrigin = new Point(0.5, 0.5) };
    private readonly Canvas _logo = new() { Width = BrandLogo.Size, Height = BrandLogo.Size };
    private readonly Border _progress = new() { HorizontalAlignment = HorizontalAlignment.Left, Width = 0, CornerRadius = new CornerRadius(1.5) };

    /// <summary>True when Windows animations are switched off (then the splash is pointless).</summary>
    public static bool AnimationsDisabled => !SystemParameters.ClientAreaAnimation;

    public SplashWindow(BrandLogo brand)
    {
        _brand = brand;
        Title = brand.Name;
        Width = 600; Height = 400;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true; Topmost = true; Opacity = 0; Cursor = System.Windows.Input.Cursors.Hand;
        ToolTip = "Click to skip";
        FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI");
        Icon = brand.Image();
        Build();
        Content = _root;
        Loaded += (_, _) => Play();
        MouseLeftButtonUp += (_, _) => Skip();
        // Closed from outside before it finished (Alt+F4, a tool manager asking the app to quit): the user didn't
        // want the app, so quit instead of leaving a windowless process behind.
        Closing += (_, _) =>
        {
            if (_done) return;
            _done = true;
            _sb?.Stop(this);
            Application.Current.Shutdown();
        };
        KeyUp += (_, _) => Skip();
    }

    /// <summary>Shows the splash and calls <paramref name="then"/> once it ends (or right away when animations are off).</summary>
    public static void Run(BrandLogo brand, Action then, bool skip = false)
    {
        if (skip || AnimationsDisabled) { then(); return; }
        var s = new SplashWindow(brand);
        s.Finished += () => { then(); s.Close(); };
        s.Show();
    }

    private void Build()
    {
        var glowColor = _brand.Glow;
        _root.RenderTransform = new ScaleTransform(0.96, 0.96);
        _root.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(20), BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
            Background = new LinearGradientBrush(Color.FromRgb(0x24, 0x2C, 0x40), Color.FromRgb(0x12, 0x16, 0x20), new Point(0, 0), new Point(0.4, 1)),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 28, ShadowDepth = 6, Opacity = 0.45, Color = Colors.Black },
        });
        var glow = new Ellipse
        {
            Width = 360, Height = 260, VerticalAlignment = VerticalAlignment.Top, Opacity = 0,
            Fill = new RadialGradientBrush(Color.FromArgb(0x66, glowColor.R, glowColor.G, glowColor.B), Color.FromArgb(0, glowColor.R, glowColor.G, glowColor.B)),
        };
        _root.Children.Add(glow);
        _a.Add(glow, "Opacity", 0, 1, 0.2, 0.9);

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, -14, 0, 0) };
        _root.Children.Add(stack);
        stack.Children.Add(new Viewbox { Width = 150, Height = 150, Child = _logo, ClipToBounds = false });

        var center = new Point(BrandLogo.Size / 2, BrandLogo.Size / 2);
        var sq = BrandLogo.SquircleGeometry();
        var ring = new Ellipse
        {
            Width = 240, Height = 240, Stroke = new SolidColorBrush(Lighten(glowColor)), StrokeThickness = 4, Opacity = 0,
            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(0.7, 0.7),
        };
        Canvas.SetLeft(ring, 8); Canvas.SetTop(ring, 8);
        _logo.Children.Add(ring);

        var squircle = new Path { Data = sq, Fill = _brand.Background(), Opacity = 0 };
        squircle.RenderTransform = new TransformGroup { Children = { new ScaleTransform(0.4, 0.4, center.X, center.Y), new RotateTransform(-14, center.X, center.Y) } };
        _logo.Children.Add(squircle);
        var highlight = new Path { Data = sq, Fill = BrandLogo.Highlight(), Opacity = 0 };
        _logo.Children.Add(highlight);

        var glyph = new Canvas { Width = BrandLogo.Size, Height = BrandLogo.Size, Clip = sq };
        _logo.Children.Add(glyph);
        _brand.BuildGlyph(glyph, _a);

        var shineHost = new Canvas { Width = BrandLogo.Size, Height = BrandLogo.Size, Clip = sq };
        var shine = new Rectangle
        {
            Width = 90, Height = 420, Opacity = 0,
            Fill = new LinearGradientBrush([new GradientStop(Color.FromArgb(0, 255, 255, 255), 0), new GradientStop(Color.FromArgb(0x70, 255, 255, 255), 0.5), new GradientStop(Color.FromArgb(0, 255, 255, 255), 1)], 0),
            RenderTransform = new TransformGroup { Children = { new RotateTransform(25), new TranslateTransform(-200, -80) } },
        };
        shineHost.Children.Add(shine);
        _logo.Children.Add(shineHost);

        _a.Add(squircle, "Opacity", 0, 1, 0.05, 0.25);
        _a.Add(squircle, "RenderTransform.Children[0].ScaleX", 0.4, 1, 0.05, 0.55, Animator.Back(0.5));
        _a.Add(squircle, "RenderTransform.Children[0].ScaleY", 0.4, 1, 0.05, 0.55, Animator.Back(0.5));
        _a.Add(squircle, "RenderTransform.Children[1].Angle", -14, 0, 0.05, 0.6);
        _a.Add(highlight, "Opacity", 0, 1, 0.35, 0.4);
        _a.Add(ring, "Opacity", 0, 0.7, 1.30, 0.08);
        _a.Add(ring, "RenderTransform.ScaleX", 0.7, 1.55, 1.30, 0.75);
        _a.Add(ring, "RenderTransform.ScaleY", 0.7, 1.55, 1.30, 0.75);
        _a.Add(ring, "Opacity", null, 0, 1.50, 0.55);
        _a.Add(shine, "Opacity", 0, 1, 1.40, 0.05);
        _a.Add(shine, "RenderTransform.Children[1].X", -200, 330, 1.40, 0.7, Animator.InOut);

        // ----- titles -----
        var letters = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 22, 0, 0) };
        string word = _brand.Name;
        double fs = word.Length > 12 ? 32 : 36;
        for (int i = 0; i < word.Length; i++)
        {
            var t = new TextBlock
            {
                Text = word[i].ToString(), FontSize = fs, FontWeight = FontWeights.Bold, Foreground = Brushes.White, Opacity = 0,
                RenderTransform = new TranslateTransform(0, 18),
            };
            letters.Children.Add(t);
            double b = 1.30 + i * Math.Min(0.06, 0.5 / word.Length);
            _a.Add(t, "Opacity", 0, 1, b, 0.3);
            _a.Add(t, "RenderTransform.Y", 18, 0, b, 0.45, Animator.Back(0.9));
        }
        stack.Children.Add(letters);

        var sub = new TextBlock
        {
            Text = _brand.Subtitle, Foreground = new SolidColorBrush(Color.FromRgb(0xA9, 0xB4, 0xC6)), FontSize = 12.5, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0), Opacity = 0, RenderTransform = new TranslateTransform(0, 10),
            LayoutTransform = new ScaleTransform(0.92, 1),
        };
        stack.Children.Add(sub);
        _a.Add(sub, "Opacity", 0, 1, 1.58, 0.4);
        _a.Add(sub, "RenderTransform.Y", 10, 0, 1.58, 0.45);
        _a.Add(sub, "LayoutTransform.ScaleX", 0.92, 1, 1.58, 0.6);

        var tag = new TextBlock
        {
            Text = _brand.Tagline, Foreground = new SolidColorBrush(Color.FromRgb(0x6F, 0x7B, 0x8F)), FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0), Opacity = 0,
        };
        stack.Children.Add(tag);
        _a.Add(tag, "Opacity", 0, 1, 1.80, 0.4);

        var track = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom, Height = 3, Margin = new Thickness(44, 0, 44, 26), CornerRadius = new CornerRadius(1.5),
            Background = new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)), Child = _progress,
        };
        _progress.Background = new LinearGradientBrush(_brand.A, Lighten(_brand.B), 0);
        _root.Children.Add(track);
        _a.Add(_progress, "Width", 0, 600 - 48 - 88, 0.10, 2.20, Animator.InOut);
    }

    private static Color Lighten(Color c) => Color.FromRgb((byte)(c.R + (255 - c.R) * 0.35), (byte)(c.G + (255 - c.G) * 0.35), (byte)(c.B + (255 - c.B) * 0.35));

    private void Play()
    {
        var sb = _sb = new Storyboard();
        void Add(DependencyObject target, string path, double? from, double to, double beginS, double durS, IEasingFunction? ease)
        {
            var a = new DoubleAnimation { To = to, BeginTime = TimeSpan.FromSeconds(beginS), Duration = TimeSpan.FromSeconds(durS), EasingFunction = ease ?? Animator.Out };
            if (from is { } f) a.From = f;
            Storyboard.SetTarget(a, target);
            Storyboard.SetTargetProperty(a, new PropertyPath(path));
            sb.Children.Add(a);
        }
        Add(this, "Opacity", 0, 1, 0, 0.25, Animator.Out);
        Add(_root, "RenderTransform.ScaleX", 0.96, 1, 0, 0.45, Animator.Out);
        Add(_root, "RenderTransform.ScaleY", 0.96, 1, 0, 0.45, Animator.Out);
        foreach (var a in _a.Items) Add(a.el, a.path, a.from, a.to, a.begin, a.dur, a.ease);
        Add(this, "Opacity", null, 0, 2.30, 0.35, Animator.InOut);
        Add(_root, "RenderTransform.ScaleX", null, 1.03, 2.30, 0.35, Animator.InOut);
        Add(_root, "RenderTransform.ScaleY", null, 1.03, 2.30, 0.35, Animator.InOut);
        sb.Completed += (_, _) => Finish();
        sb.Begin(this, true);
        if (FramesDir != null) RenderFrames(sb, FramesDir);
    }

    /// <summary>Debug aid: set before showing to dump the animation every 0.1 s as PNGs (then the app exits).</summary>
    public static string? FramesDir { get; set; }

    private void RenderFrames(Storyboard sb, string dir)
    {
        Directory.CreateDirectory(dir);
        _done = true;
        sb.Pause(this);
        for (int ms = 0; ms <= 2700; ms += 100)
        {
            sb.SeekAlignedToLastTick(this, TimeSpan.FromMilliseconds(ms), TimeSeekOrigin.BeginTime);
            _root.UpdateLayout();
            var rtb = new RenderTargetBitmap((int)ActualWidth, (int)ActualHeight, 96, 96, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xF5, 0xF6, 0xF8)), null, new Rect(0, 0, ActualWidth, ActualHeight));
                dc.PushOpacity(Opacity);
                dc.DrawRectangle(new VisualBrush(_root), null, new Rect(0, 0, ActualWidth, ActualHeight));
            }
            rtb.Render(dv);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(System.IO.Path.Combine(dir, $"frame-{ms:0000}.png"));
            enc.Save(fs);
        }
        Application.Current.Shutdown();
    }

    private void Skip()
    {
        if (_done) return;
        _sb?.Stop(this);
        Finish();
    }

    private void Finish()
    {
        if (_done) return;
        _done = true;
        Finished?.Invoke();
    }
}

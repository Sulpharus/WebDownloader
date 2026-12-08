using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using static WebDownloader.Branding.Animator;

namespace WebDownloader.Branding;

// ============================================================================================
// WebDownloader: green→teal squircle, a wire globe with an amber download badge in front.
// ============================================================================================
public sealed class WebDownloaderLogo : BrandLogo
{
    public override string Name => "WebDownloader";
    public override string Subtitle => "RESUMABLE DOWNLOAD MANAGER";
    public override string Tagline => "Paste a link. Close the browser.";
    public override Color A => C(0xFF22C55E);
    public override Color B => C(0xFF0F766E);

    const double GX = 108, GY = 110, GR = 66;   // globe
    const double BX = 170, BY = 172, BR = 46;   // badge
    static Brush Wire => Solid(0xF2FFFFFF);
    static Brush BadgeFill => Grad(0xFFFCD34D, 0xFFF59E0B, 90);
    static Geometry Arrow => F(Geometry.Combine(RR(163, 140, 14, 34, 4), Poly(new(147, 166), new(193, 166), new(170, 191)), GeometryCombineMode.Union, null));
    static Geometry Tray => RR(149, 197, 42, 8, 4);

    protected override void DrawGlyph(DrawingGroup g, bool detailed)
    {
        var w = detailed ? 9 : 16;
        var pen = P(Wire, w);
        Fill(g, Brushes.Transparent, Circle(GX, GY, GR), pen);
        if (detailed)
        {
            Fill(g, Brushes.Transparent, F(new EllipseGeometry(new Point(GX, GY), 28, GR)), P(Wire, 7));
            Fill(g, Brushes.Transparent, F(new LineGeometry(new Point(GX - GR, GY), new Point(GX + GR, GY))), P(Wire, 7));
        }
        Fill(g, BadgeFill, Circle(BX, BY, BR), P(F(new SolidColorBrush(B)), detailed ? 8 : 12));
        Fill(g, Solid(0xFFFFFFFF), Arrow);
        if (detailed) Fill(g, Solid(0xFFFFFFFF), Tray);
    }

    public override void BuildGlyph(Canvas c, Animator a)
    {
        var globe = Layer(c, new ScaleTransform(0.2, 0.2, GX, GY), 0);
        Shape(globe, Circle(GX, GY, GR), null, Wire, 9);
        var eq = Shape(globe, F(new LineGeometry(new Point(GX - GR, GY), new Point(GX + GR, GY))), null, Wire, 7, new ScaleTransform(0, 1, GX, GY));
        var mer = Shape(globe, F(new EllipseGeometry(new Point(GX, GY), 28, GR)), null, Wire, 7, new ScaleTransform(-2.2, 1, GX, GY));
        a.Add(globe, "Opacity", 0, 1, 0.28, 0.15);
        a.Add(globe, "RenderTransform.ScaleX", 0.2, 1, 0.28, 0.5, Back(0.6));
        a.Add(globe, "RenderTransform.ScaleY", 0.2, 1, 0.28, 0.5, Back(0.6));
        a.Add(eq, "RenderTransform.ScaleX", 0, 1, 0.50, 0.4);
        a.Add(mer, "RenderTransform.ScaleX", -2.2, 1, 0.45, 0.9, Out); // the globe spins once

        var badge = Layer(c, new ScaleTransform(0, 0, BX, BY));
        Shape(badge, Circle(BX, BY, BR), BadgeFill, F(new SolidColorBrush(B)), 8);
        var arrowHost = new Canvas { Width = Size, Height = Size, Clip = Circle(BX, BY, BR - 4) };
        badge.Children.Add(arrowHost);
        var arrow = Shape(arrowHost, Arrow, Solid(0xFFFFFFFF), null, 0, new TranslateTransform(0, -80));
        Shape(badge, Tray, Solid(0xFFFFFFFF));
        a.Add(badge, "RenderTransform.ScaleX", 0, 1, 0.80, 0.45, Back(0.9));
        a.Add(badge, "RenderTransform.ScaleY", 0, 1, 0.80, 0.45, Back(0.9));
        a.Add(arrow, "RenderTransform.Y", -80, 0, 0.95, 0.45, Back(0.9));

        // progress ring completes around the badge, then fades
        var ring = Shape(c, Circle(BX, BY, BR + 10), null, Solid(0xFFFFFFFF), 5, null, 0.9);
        double circ = 2 * Math.PI * (BR + 10) / 5;
        ring.StrokeDashArray = new DoubleCollection([circ, circ]);
        ring.StrokeDashOffset = circ;
        a.Add(ring, "StrokeDashOffset", circ, 0, 0.95, 0.6, InOut);
        a.Add(ring, "Opacity", null, 0, 1.55, 0.35);
    }
}

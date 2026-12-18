using System.Drawing;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using GreenCap.App.Services;
using GreenCap.Core.Imaging;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfPen = System.Windows.Media.Pen;
using WpfPoint = System.Windows.Point;
using DrawingRect = System.Drawing.Rectangle;

namespace GreenCap.App.Editor;

/// <summary>
/// Renderiza la imagen base + todas las capas vectoriales (incluyendo Spotlight, Blur, Pixelate,
/// Pasos numerados, Flechas, Callouts, Borde y Sombra paralela) a un BitmapSource nítido 1:1.
/// </summary>
public static class AnnotationRenderer
{
    public static BitmapSource RenderFlattened(
        Bitmap baseBitmap,
        IReadOnlyList<AnnotationItem> annotations,
        bool addBorder,
        bool addDropShadow)
    {
        return RenderFlattened(baseBitmap, cachedBaseSource: null, annotations, addBorder, addDropShadow);
    }

    public static BitmapSource RenderFlattened(
        Bitmap baseBitmap,
        BitmapSource? cachedBaseSource,
        IReadOnlyList<AnnotationItem> annotations,
        bool addBorder,
        bool addDropShadow)
    {
        int imgW = baseBitmap.Width;
        int imgH = baseBitmap.Height;

        int pad = addDropShadow ? 24 : (addBorder ? 2 : 0);
        int totalW = imgW + pad * 2;
        int totalH = imgH + pad * 2;

        bool hasPrivacyFilters = false;
        for (int i = 0; i < annotations.Count; i++)
        {
            var kind = annotations[i].Kind;
            if (kind == EditorTool.Blur || kind == EditorTool.Pixelate)
            {
                hasPrivacyFilters = true;
                break;
            }
        }

        Bitmap? workingBase = null;
        try
        {
            BitmapSource baseSource;
            if (!hasPrivacyFilters && cachedBaseSource != null)
            {
                baseSource = cachedBaseSource;
            }
            else
            {
                // Aplicar filtros de privacidad (Blur / Pixelate) sobre una copia del bitmap base
                workingBase = new Bitmap(baseBitmap);
                if (hasPrivacyFilters)
                {
                    foreach (var item in annotations)
                    {
                        if (item.Kind == EditorTool.Blur || item.Kind == EditorTool.Pixelate)
                        {
                            var b = item.Bounds;
                            var rect = new DrawingRect(
                                (int)Math.Round(b.X),
                                (int)Math.Round(b.Y),
                                Math.Max(1, (int)Math.Round(b.Width)),
                                Math.Max(1, (int)Math.Round(b.Height)));

                            Bitmap filtered = item.Kind == EditorTool.Blur
                                ? PrivacyFilters.ApplyBoxBlur(workingBase, rect, item.BlurRadius, passes: 2)
                                : PrivacyFilters.ApplyPixelate(workingBase, rect, item.PixelBlockSize);

                            workingBase.Dispose();
                            workingBase = filtered;
                        }
                    }
                }

                baseSource = ScreenCaptureService.ToBitmapSource(workingBase);
            }

            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                if (addDropShadow)
                {
                    // Fondo transparente + sombra suave detrás de la captura
                    DrawDropShadowRect(dc, new Rect(pad, pad, imgW, imgH));
                }

                // Clip al área de la imagen base para las anotaciones
                dc.PushTransform(new TranslateTransform(pad, pad));
                dc.PushClip(new RectangleGeometry(new Rect(0, 0, imgW, imgH)));

                dc.DrawImage(baseSource, new Rect(0, 0, imgW, imgH));

                // 1. Capa de Resaltadores (debajo de flechas y textos)
                foreach (var item in annotations.Where(a => a.Kind == EditorTool.Highlighter))
                {
                    DrawAnnotation(dc, item);
                }

                // 2. Capa de Efecto Foco (Spotlight) — atenúa todo excepto las regiones spotlight
                var spotlights = annotations.Where(a => a.Kind == EditorTool.Spotlight).ToList();
                if (spotlights.Count > 0)
                {
                    DrawSpotlights(dc, imgW, imgH, spotlights);
                }

                // 3. Resto de anotaciones vectoriales en orden
                foreach (var item in annotations)
                {
                    if (item.Kind is EditorTool.Blur or EditorTool.Pixelate or EditorTool.Highlighter or EditorTool.Spotlight)
                        continue;

                    DrawAnnotation(dc, item);
                }

                dc.Pop(); // clip

                if (addBorder)
                {
                    var borderPen = new WpfPen(new SolidColorBrush(WpfColor.FromRgb(55, 65, 81)), 2.0);
                    dc.DrawRectangle(null, borderPen, new Rect(0.5, 0.5, imgW - 1, imgH - 1));
                }

                dc.Pop(); // translate
            }

            var rtb = new RenderTargetBitmap(totalW, totalH, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();
            return rtb;
        }
        finally
        {
            workingBase?.Dispose();
        }
    }

    private static void DrawDropShadowRect(DrawingContext dc, Rect target)
    {
        // Sombra suave multicapa sin depender de BitmapEffect legacy
        for (int i = 10; i >= 1; i--)
        {
            byte alpha = (byte)(14 - i);
            var brush = new SolidColorBrush(WpfColor.FromArgb(alpha, 0, 0, 0));
            var r = new Rect(
                target.X - i * 1.1,
                target.Y - i * 0.7 + 4,
                target.Width + i * 2.2,
                target.Height + i * 2.0);
            dc.DrawRoundedRectangle(brush, null, r, 6, 6);
        }
    }

    public static void DrawSpotlights(DrawingContext dc, int imgW, int imgH, List<AnnotationItem> spotlights)
    {
        Geometry overlay = new RectangleGeometry(new Rect(0, 0, imgW, imgH));
        foreach (var sp in spotlights)
        {
            var hole = new RectangleGeometry(sp.Bounds, 6, 6);
            overlay = new CombinedGeometry(GeometryCombineMode.Exclude, overlay, hole);
        }

        dc.DrawGeometry(new SolidColorBrush(WpfColor.FromArgb(145, 0, 0, 0)), null, overlay);

        // Borde sutil brillante alrededor de cada foco
        var glowPen = new WpfPen(new SolidColorBrush(WpfColor.FromArgb(200, 255, 255, 255)), 1.5);
        foreach (var sp in spotlights)
        {
            dc.DrawRoundedRectangle(null, glowPen, sp.Bounds, 6, 6);
        }
    }

    public static void DrawAnnotation(DrawingContext dc, AnnotationItem item)
    {
        dc.PushOpacity(Math.Clamp(item.Opacity, 0.1, 1.0));
        try
        {
            var strokeBrush = new SolidColorBrush(item.StrokeColor);
            var pen = new WpfPen(strokeBrush, item.StrokeThickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            WpfBrush? fillBrush = item.HasFill ? new SolidColorBrush(item.FillColor) : null;

            switch (item.Kind)
            {
                case EditorTool.Highlighter:
                {
                    var hlColor = WpfColor.FromArgb(100, item.StrokeColor.R, item.StrokeColor.G, item.StrokeColor.B);
                    if (item.Points.Count > 1)
                    {
                        var hlPen = new WpfPen(new SolidColorBrush(hlColor), Math.Max(14, item.StrokeThickness * 4.5))
                        {
                            StartLineCap = PenLineCap.Round,
                            EndLineCap = PenLineCap.Round,
                            LineJoin = PenLineJoin.Round
                        };
                        dc.DrawGeometry(null, hlPen, BuildPolyline(item.Points));
                    }
                    else
                    {
                        dc.DrawRoundedRectangle(new SolidColorBrush(hlColor), null, item.Bounds, 3, 3);
                    }
                    break;
                }

                case EditorTool.Freehand:
                {
                    if (item.Points.Count > 1)
                    {
                        var geom = BuildPolyline(item.Points);
                        if (item.HasShadow)
                        {
                            var shadowPen = new WpfPen(new SolidColorBrush(WpfColor.FromArgb(75, 0, 0, 0)), item.StrokeThickness)
                            {
                                StartLineCap = PenLineCap.Round,
                                EndLineCap = PenLineCap.Round,
                                LineJoin = PenLineJoin.Round
                            };
                            dc.PushTransform(new TranslateTransform(2, 2));
                            dc.DrawGeometry(null, shadowPen, geom);
                            dc.Pop();
                        }
                        dc.DrawGeometry(null, pen, geom);
                    }
                    else if (item.Points.Count == 1)
                    {
                        double r = Math.Max(1.5, item.StrokeThickness / 2.0);
                        dc.DrawEllipse(strokeBrush, null, item.Points[0], r, r);
                    }
                    break;
                }

                case EditorTool.Rectangle:
                    if (item.HasShadow)
                    {
                        var shadowPen = new WpfPen(new SolidColorBrush(WpfColor.FromArgb(75, 0, 0, 0)), item.StrokeThickness);
                        var sr = item.Bounds;
                        sr.Offset(2, 2);
                        dc.DrawRoundedRectangle(null, shadowPen, sr, 4, 4);
                    }
                    dc.DrawRoundedRectangle(fillBrush, pen, item.Bounds, 4, 4);
                    break;

                case EditorTool.Ellipse:
                {
                    var r = item.Bounds;
                    var center = new WpfPoint(r.X + r.Width / 2, r.Y + r.Height / 2);
                    if (item.HasShadow)
                    {
                        var shadowPen = new WpfPen(new SolidColorBrush(WpfColor.FromArgb(75, 0, 0, 0)), item.StrokeThickness);
                        dc.DrawEllipse(null, shadowPen, new WpfPoint(center.X + 2, center.Y + 2), r.Width / 2, r.Height / 2);
                    }
                    dc.DrawEllipse(fillBrush, pen, center, r.Width / 2, r.Height / 2);
                    break;
                }

                case EditorTool.Line:
                    if (item.HasShadow)
                    {
                        var sp = new WpfPen(new SolidColorBrush(WpfColor.FromArgb(75, 0, 0, 0)), item.StrokeThickness)
                        {
                            StartLineCap = PenLineCap.Round,
                            EndLineCap = PenLineCap.Round
                        };
                        dc.DrawLine(sp, new WpfPoint(item.X1 + 2, item.Y1 + 2), new WpfPoint(item.X2 + 2, item.Y2 + 2));
                    }
                    dc.DrawLine(pen, new WpfPoint(item.X1, item.Y1), new WpfPoint(item.X2, item.Y2));
                    break;

                case EditorTool.Arrow:
                    DrawArrow(dc, item, strokeBrush, pen);
                    break;

                case EditorTool.StepNumber:
                    DrawStepNumber(dc, item, strokeBrush);
                    break;

                case EditorTool.Text:
                    DrawTextBox(dc, item, strokeBrush);
                    break;

                case EditorTool.Callout:
                    DrawCallout(dc, item, strokeBrush, pen);
                    break;
            }
        }
        finally
        {
            dc.Pop();
        }
    }

    private static void DrawArrow(DrawingContext dc, AnnotationItem item, WpfBrush strokeBrush, WpfPen pen)
    {
        var p1 = new WpfPoint(item.X1, item.Y1);
        var p2 = new WpfPoint(item.X2, item.Y2);
        var vec = p2 - p1;
        double len = vec.Length;
        if (len < 1) return;

        vec.Normalize();
        double headLen = Math.Max(12, item.StrokeThickness * 4.2);
        double headWidth = headLen * 0.65;

        var basePt = p2 - vec * headLen;
        var perp = new Vector(-vec.Y, vec.X);
        var leftPt = basePt + perp * (headWidth / 2.0);
        var rightPt = basePt - perp * (headWidth / 2.0);

        if (item.HasShadow)
        {
            var shadowBrush = new SolidColorBrush(WpfColor.FromArgb(75, 0, 0, 0));
            var shadowPen = new WpfPen(shadowBrush, item.StrokeThickness) { StartLineCap = PenLineCap.Round };
            dc.DrawLine(shadowPen, new WpfPoint(p1.X + 2, p1.Y + 2), new WpfPoint(basePt.X + 2, basePt.Y + 2));
            dc.DrawGeometry(shadowBrush, null, BuildTriangle(
                new WpfPoint(p2.X + 2, p2.Y + 2),
                new WpfPoint(leftPt.X + 2, leftPt.Y + 2),
                new WpfPoint(rightPt.X + 2, rightPt.Y + 2)));
        }

        dc.DrawLine(pen, p1, basePt);
        dc.DrawGeometry(strokeBrush, null, BuildTriangle(p2, leftPt, rightPt));
    }

    private static StreamGeometry BuildTriangle(WpfPoint a, WpfPoint b, WpfPoint c)
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(a, true, true);
        ctx.LineTo(b, true, false);
        ctx.LineTo(c, true, false);
        g.Freeze();
        return g;
    }

    private static StreamGeometry BuildPolyline(IReadOnlyList<WpfPoint> points)
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        if (points.Count > 0)
        {
            ctx.BeginFigure(points[0], false, false);
            for (int i = 1; i < points.Count; i++)
            {
                ctx.LineTo(points[i], true, true);
            }
        }
        g.Freeze();
        return g;
    }

    private static void DrawStepNumber(DrawingContext dc, AnnotationItem item, WpfBrush fillBrush)
    {
        var r = item.Bounds;
        double radius = Math.Max(14, Math.Min(r.Width, r.Height) / 2.0);
        var center = new WpfPoint(r.X + r.Width / 2.0, r.Y + r.Height / 2.0);

        if (item.HasShadow)
        {
            dc.DrawEllipse(new SolidColorBrush(WpfColor.FromArgb(90, 0, 0, 0)), null,
                new WpfPoint(center.X + 2, center.Y + 2), radius, radius);
        }

        var whitePen = new WpfPen(WpfBrushes.White, 2.5);
        dc.DrawEllipse(fillBrush, whitePen, center, radius, radius);

        var formatted = new FormattedText(
            item.StepNumber.ToString(CultureInfo.InvariantCulture),
            CultureInfo.CurrentUICulture,
            System.Windows.FlowDirection.LeftToRight,
            new Typeface(new System.Windows.Media.FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            radius * 1.1,
            WpfBrushes.White,
            1.0);

        dc.DrawText(formatted, new WpfPoint(center.X - formatted.Width / 2.0, center.Y - formatted.Height / 2.0));
    }

    private static void DrawTextBox(DrawingContext dc, AnnotationItem item, WpfBrush strokeBrush)
    {
        var r = item.Bounds;
        string text = string.IsNullOrEmpty(item.Text) ? "Texto" : item.Text;

        if (item.HasFill)
        {
            dc.DrawRoundedRectangle(new SolidColorBrush(WpfColor.FromArgb(220, 17, 24, 39)),
                new WpfPen(strokeBrush, 1.5), r, 5, 5);
        }

        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            System.Windows.FlowDirection.LeftToRight,
            new Typeface(new System.Windows.Media.FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
            item.FontSize,
            item.HasFill ? WpfBrushes.White : strokeBrush,
            1.0)
        {
            MaxTextWidth = Math.Max(20, r.Width - 12),
            MaxTextHeight = Math.Max(20, r.Height - 8)
        };

        if (item.HasShadow && !item.HasFill)
        {
            var shadowText = new FormattedText(
                text,
                CultureInfo.CurrentUICulture,
                System.Windows.FlowDirection.LeftToRight,
                new Typeface(new System.Windows.Media.FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                item.FontSize,
                new SolidColorBrush(WpfColor.FromArgb(140, 0, 0, 0)),
                1.0)
            {
                MaxTextWidth = formatted.MaxTextWidth,
                MaxTextHeight = formatted.MaxTextHeight
            };
            dc.DrawText(shadowText, new WpfPoint(r.X + 7, r.Y + 5));
        }

        dc.DrawText(formatted, new WpfPoint(r.X + 6, r.Y + 4));
    }

    private static void DrawCallout(DrawingContext dc, AnnotationItem item, WpfBrush strokeBrush, WpfPen pen)
    {
        var r = item.Bounds;
        double tailH = Math.Min(18, Math.Max(10, r.Height * 0.22));
        var body = new Rect(r.X, r.Y, r.Width, Math.Max(24, r.Height - tailH));

        var bgBrush = new SolidColorBrush(WpfColor.FromArgb(242, 255, 251, 235)); // Crema contrastado estilo tutorial
        var borderPen = new WpfPen(strokeBrush, Math.Max(2, item.StrokeThickness));

        // Cola triangular apuntando hacia abajo-izquierda
        var tail = BuildTriangle(
            new WpfPoint(body.X + Math.Min(26, body.Width * 0.25), body.Bottom - 1),
            new WpfPoint(body.X + Math.Min(44, body.Width * 0.45), body.Bottom - 1),
            new WpfPoint(body.X + Math.Min(16, body.Width * 0.15), r.Bottom));

        if (item.HasShadow)
        {
            var sb = new SolidColorBrush(WpfColor.FromArgb(80, 0, 0, 0));
            var sr = body;
            sr.Offset(3, 3);
            dc.DrawRoundedRectangle(sb, null, sr, 8, 8);
        }

        dc.DrawRoundedRectangle(bgBrush, borderPen, body, 8, 8);
        dc.DrawGeometry(bgBrush, borderPen, tail);
        // Tapa la línea interna de la unión de la cola
        dc.DrawLine(new WpfPen(bgBrush, borderPen.Thickness + 1),
            new WpfPoint(body.X + Math.Min(27, body.Width * 0.25), body.Bottom - 1),
            new WpfPoint(body.X + Math.Min(43, body.Width * 0.45), body.Bottom - 1));

        string text = string.IsNullOrEmpty(item.Text) ? "Nota explicativa" : item.Text;
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            System.Windows.FlowDirection.LeftToRight,
            new Typeface(new System.Windows.Media.FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
            item.FontSize,
            new SolidColorBrush(WpfColor.FromRgb(17, 24, 39)),
            1.0)
        {
            MaxTextWidth = Math.Max(20, body.Width - 18),
            MaxTextHeight = Math.Max(16, body.Height - 12)
        };

        dc.DrawText(formatted, new WpfPoint(body.X + 9, body.Y + 6));
    }
}

using System.Drawing;
using System.Windows;
using System.Windows.Media;
using GreenCap.Core.History;
using WpfColor = System.Windows.Media.Color;

namespace GreenCap.App.Editor;

public enum EditorTool
{
    Select,
    StepNumber,
    Freehand,
    Arrow,
    Line,
    Rectangle,
    Ellipse,
    Text,
    Callout,
    Highlighter,
    Spotlight,
    Blur,
    Pixelate,
    Crop
}

public sealed class AnnotationItem
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public EditorTool Kind { get; set; }

    public double X1 { get; set; }
    public double Y1 { get; set; }
    public double X2 { get; set; }
    public double Y2 { get; set; }

    public WpfColor StrokeColor { get; set; } = WpfColor.FromRgb(239, 68, 68);
    public WpfColor FillColor { get; set; } = WpfColor.FromArgb(40, 239, 68, 68);
    public bool HasFill { get; set; }
    public bool HasShadow { get; set; } = true;
    public double StrokeThickness { get; set; } = 3.0;
    public double FontSize { get; set; } = 16.0;
    public double Opacity { get; set; } = 1.0;

    public string Text { get; set; } = string.Empty;
    public int StepNumber { get; set; } = 1;
    public int BlurRadius { get; set; } = 8;
    public int PixelBlockSize { get; set; } = 10;
    public List<System.Windows.Point> Points { get; set; } = new();

    public Rect Bounds
    {
        get
        {
            if (Points.Count > 0)
            {
                double minX = double.MaxValue, minY = double.MaxValue;
                double maxX = double.MinValue, maxY = double.MinValue;
                foreach (var p in Points)
                {
                    if (p.X < minX) minX = p.X;
                    if (p.Y < minY) minY = p.Y;
                    if (p.X > maxX) maxX = p.X;
                    if (p.Y > maxY) maxY = p.Y;
                }
                return new Rect(minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY));
            }

            double left = Math.Min(X1, X2);
            double top = Math.Min(Y1, Y2);
            double w = Math.Abs(X2 - X1);
            double h = Math.Abs(Y2 - Y1);
            return new Rect(left, top, Math.Max(1, w), Math.Max(1, h));
        }
    }

    public bool IsLineLike => Kind is EditorTool.Arrow or EditorTool.Line;

    public AnnotationItem Clone() => new()
    {
        Id = Id,
        Kind = Kind,
        X1 = X1,
        Y1 = Y1,
        X2 = X2,
        Y2 = Y2,
        StrokeColor = StrokeColor,
        FillColor = FillColor,
        HasFill = HasFill,
        HasShadow = HasShadow,
        StrokeThickness = StrokeThickness,
        FontSize = FontSize,
        Opacity = Opacity,
        Text = Text,
        StepNumber = StepNumber,
        BlurRadius = BlurRadius,
        PixelBlockSize = PixelBlockSize,
        Points = new List<System.Windows.Point>(Points)
    };

    public void CopyFrom(AnnotationItem other)
    {
        Kind = other.Kind;
        X1 = other.X1;
        Y1 = other.Y1;
        X2 = other.X2;
        Y2 = other.Y2;
        StrokeColor = other.StrokeColor;
        FillColor = other.FillColor;
        HasFill = other.HasFill;
        HasShadow = other.HasShadow;
        StrokeThickness = other.StrokeThickness;
        FontSize = other.FontSize;
        Opacity = other.Opacity;
        Text = other.Text;
        StepNumber = other.StepNumber;
        BlurRadius = other.BlurRadius;
        PixelBlockSize = other.PixelBlockSize;
        Points = new List<System.Windows.Point>(other.Points);
    }

    public void Offset(double dx, double dy)
    {
        X1 += dx;
        Y1 += dy;
        X2 += dx;
        Y2 += dy;
        for (int i = 0; i < Points.Count; i++)
        {
            Points[i] = new System.Windows.Point(Points[i].X + dx, Points[i].Y + dy);
        }
    }
}

public sealed class AddAnnotationCommand : IEditorCommand
{
    private readonly List<AnnotationItem> _list;
    private readonly AnnotationItem _item;
    private readonly Action _refresh;

    public string Description => $"Agregar { _item.Kind }";

    public AddAnnotationCommand(List<AnnotationItem> list, AnnotationItem item, Action refresh)
    {
        _list = list;
        _item = item;
        _refresh = refresh;
    }

    public void Execute()
    {
        if (!_list.Contains(_item))
            _list.Add(_item);
        _refresh();
    }

    public void Undo()
    {
        _list.Remove(_item);
        _refresh();
    }
}

public sealed class RemoveAnnotationCommand : IEditorCommand
{
    private readonly List<AnnotationItem> _list;
    private readonly AnnotationItem _item;
    private int _index;
    private readonly Action _refresh;

    public string Description => $"Eliminar { _item.Kind }";

    public RemoveAnnotationCommand(List<AnnotationItem> list, AnnotationItem item, Action refresh)
    {
        _list = list;
        _item = item;
        _refresh = refresh;
    }

    public void Execute()
    {
        _index = _list.IndexOf(_item);
        if (_index >= 0)
            _list.RemoveAt(_index);
        _refresh();
    }

    public void Undo()
    {
        if (_index >= 0 && _index <= _list.Count)
            _list.Insert(_index, _item);
        else
            _list.Add(_item);
        _refresh();
    }
}

public sealed class ModifyAnnotationCommand : IEditorCommand
{
    private readonly AnnotationItem _target;
    private readonly AnnotationItem _before;
    private readonly AnnotationItem _after;
    private readonly Action _refresh;

    public string Description => $"Modificar { _target.Kind }";

    public ModifyAnnotationCommand(AnnotationItem target, AnnotationItem before, AnnotationItem after, Action refresh)
    {
        _target = target;
        _before = before.Clone();
        _after = after.Clone();
        _refresh = refresh;
    }

    public void Execute()
    {
        _target.CopyFrom(_after);
        _refresh();
    }

    public void Undo()
    {
        _target.CopyFrom(_before);
        _refresh();
    }
}

public sealed class CropCanvasCommand : IEditorCommand, IDisposable
{
    private readonly Func<Bitmap> _getBitmap;
    private readonly Action<Bitmap, List<AnnotationItem>> _applyState;
    private readonly List<AnnotationItem> _currentItems;
    private readonly Rectangle _cropRect;

    private Bitmap? _beforeBitmap;
    private List<AnnotationItem>? _beforeItems;
    private Bitmap? _afterBitmap;
    private List<AnnotationItem>? _afterItems;

    public string Description => "Recortar imagen";

    public CropCanvasCommand(
        Func<Bitmap> getBitmap,
        List<AnnotationItem> currentItems,
        Rectangle cropRect,
        Action<Bitmap, List<AnnotationItem>> applyState)
    {
        _getBitmap = getBitmap;
        _currentItems = currentItems;
        _cropRect = cropRect;
        _applyState = applyState;
    }

    public void Execute()
    {
        if (_beforeBitmap == null)
        {
            var src = _getBitmap();
            _beforeBitmap = new Bitmap(src);
            _beforeItems = _currentItems.Select(i => i.Clone()).ToList();

            var clipped = Rectangle.Intersect(new Rectangle(0, 0, src.Width, src.Height), _cropRect);
            var cropped = new Bitmap(Math.Max(1, clipped.Width), Math.Max(1, clipped.Height));
            using (var g = Graphics.FromImage(cropped))
            {
                g.DrawImage(src, new Rectangle(0, 0, cropped.Width, cropped.Height), clipped, GraphicsUnit.Pixel);
            }
            _afterBitmap = cropped;

            _afterItems = _beforeItems.Select(i =>
            {
                var c = i.Clone();
                c.Offset(-clipped.Left, -clipped.Top);
                return c;
            }).ToList();
        }

        _applyState(new Bitmap(_afterBitmap!), _afterItems!.Select(i => i.Clone()).ToList());
    }

    public void Undo()
    {
        if (_beforeBitmap != null && _beforeItems != null)
        {
            _applyState(new Bitmap(_beforeBitmap), _beforeItems.Select(i => i.Clone()).ToList());
        }
    }

    public void Dispose()
    {
        _beforeBitmap?.Dispose();
        _beforeBitmap = null;
        _afterBitmap?.Dispose();
        _afterBitmap = null;
    }
}

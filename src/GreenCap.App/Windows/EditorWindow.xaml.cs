using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using GreenCap.App.Editor;
using GreenCap.App.Native;
using GreenCap.App.Services;
using GreenCap.Core.History;
using GreenCap.Core.Models;
using GreenCap.Core.Services;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;
using WpfRectangle = System.Windows.Shapes.Rectangle;
using DrawingRect = System.Drawing.Rectangle;

namespace GreenCap.App.Windows;

public partial class EditorWindow : Window
{
    private readonly AppSettings _settings;
    private readonly SettingsService _settingsService;
    private readonly UndoRedoManager _history = new(120);

    private Bitmap _baseBitmap;
    private BitmapSource? _cachedBaseSource;
    private List<AnnotationItem> _annotations = new();
    private AnnotationItem? _selected;
    private bool _isClosed;
    private bool _renderScheduled;

    private EditorTool _activeTool = EditorTool.Select;
    private WpfColor _activeColor = WpfColor.FromRgb(239, 68, 68);
    private double _strokeThickness = 3.0;
    private double _fontSize = 16.0;
    private bool _hasFill;
    private int _nextStepNumber = 1;
    private double _zoom = 1.0;

    // Estado de arrastre / creación / edición
    private bool _isDrawing;
    private bool _isDraggingSelection;
    private int _activeHandleIndex = -1; // 0=TL/P1, 1=TR, 2=BL, 3=BR/P2
    private WpfPoint _dragStartImg;
    private AnnotationItem? _draftItem;
    private AnnotationItem? _beforeEditSnapshot;
    private WpfRect _cropPreviewRect = WpfRect.Empty;

    public EditorWindow(
        Bitmap initialBitmap,
        AppSettings settings,
        SettingsService settingsService,
        string? initialNotice = null,
        IEnumerable<AnnotationItem>? initialAnnotations = null)
    {
        InitializeComponent();

        _baseBitmap = new Bitmap(initialBitmap);
        _settings = settings;
        _settingsService = settingsService;

        if (initialAnnotations != null)
        {
            _annotations = initialAnnotations.Select(a => a.Clone()).ToList();
        }

        try
        {
            var parsed = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString(settings.DefaultAnnotationColor);
            _activeColor = parsed;
        }
        catch { }

        _strokeThickness = settings.DefaultStrokeThickness;
        _fontSize = settings.DefaultFontSize;
        ThicknessSlider.Value = _strokeThickness;
        FontSizeSlider.Value = _fontSize;

        _history.StateChanged += (_, _) => UpdateUndoRedoButtons();
        UpdateUndoRedoButtons();

        SourceInitialized += (_, _) => PositionOnCursorMonitor();

        Loaded += (_, _) =>
        {
            PositionOnCursorMonitor();
            RenderCanvas();
            // Si la captura es más ancha que la ventana (ej. 4K o scroll), ajustar automáticamente al ancho
            if (_baseBitmap.Width > CanvasScroll.ViewportWidth - 60 || _baseBitmap.Height > CanvasScroll.ViewportHeight - 60)
            {
                FitToWidth();
            }
            if (!string.IsNullOrWhiteSpace(initialNotice))
            {
                SetStatus(initialNotice);
            }
        };

        Closed += (_, _) =>
        {
            _isClosed = true;
            if (Mouse.Captured == InteractionCanvas)
                Mouse.Capture(null);

            ComposedImage.Source = null;
            InteractionCanvas.Children.Clear();
            _history.Clear();
            _cachedBaseSource = null;
            _baseBitmap.Dispose();
        };
    }

    private void PositionOnCursorMonitor()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        NativeMethods.GetCursorPos(out var cursor);
        var workArea = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(cursor.X, cursor.Y)).WorkingArea;

        var source = PresentationSource.FromVisual(this);
        double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

        int desiredW = (int)Math.Round(Width * dpiX);
        int desiredH = (int)Math.Round(Height * dpiY);

        int maxW = Math.Max(400, workArea.Width - 32);
        int maxH = Math.Max(300, workArea.Height - 32);
        int finalW = Math.Min(desiredW, maxW);
        int finalH = Math.Min(desiredH, maxH);

        int left = workArea.Left + Math.Max(0, (workArea.Width - finalW) / 2);
        int top = workArea.Top + Math.Max(0, (workArea.Height - finalH) / 2);

        NativeMethods.SetWindowPos(
            hwnd,
            IntPtr.Zero,
            left,
            top,
            finalW,
            finalH,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_SHOWWINDOW);
    }

    private int CurrentPadding => ShadowCheck.IsChecked == true ? 24 : (BorderCheck.IsChecked == true ? 2 : 0);

    private WpfPoint ToImageCoords(WpfPoint canvasPoint)
    {
        int pad = CurrentPadding;
        return new WpfPoint(canvasPoint.X - pad, canvasPoint.Y - pad);
    }

    private WpfPoint ToCanvasCoords(WpfPoint imgPoint)
    {
        int pad = CurrentPadding;
        return new WpfPoint(imgPoint.X + pad, imgPoint.Y + pad);
    }

    private void ScheduleRender()
    {
        if (_isClosed || _renderScheduled) return;
        _renderScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            _renderScheduled = false;
            if (!_isClosed)
            {
                RenderCanvas();
            }
        });
    }

    private void RenderCanvas()
    {
        if (_isClosed) return;

        _cachedBaseSource ??= ScreenCaptureService.ToBitmapSource(_baseBitmap);

        var itemsToRender = _draftItem != null
            ? _annotations.Concat(new[] { _draftItem }).ToList()
            : _annotations;

        var flattened = AnnotationRenderer.RenderFlattened(
            _baseBitmap,
            _cachedBaseSource,
            itemsToRender,
            BorderCheck.IsChecked == true,
            ShadowCheck.IsChecked == true);

        ComposedImage.Source = flattened;
        InteractionCanvas.Width = flattened.PixelWidth;
        InteractionCanvas.Height = flattened.PixelHeight;

        DimensionsText.Text = $"{_baseBitmap.Width} × {_baseBitmap.Height} px  |  Anotaciones: {_annotations.Count}";

        RedrawOverlayChrome();
    }

    private void RedrawOverlayChrome()
    {
        InteractionCanvas.Children.Clear();
        int pad = CurrentPadding;

        // Vista previa de recorte
        if (!_cropPreviewRect.IsEmpty && _cropPreviewRect.Width > 2 && _cropPreviewRect.Height > 2)
        {
            var cropBox = new WpfRectangle
            {
                Width = _cropPreviewRect.Width,
                Height = _cropPreviewRect.Height,
                Stroke = new SolidColorBrush(WpfColor.FromRgb(34, 197, 94)),
                StrokeThickness = 2 / _zoom,
                StrokeDashArray = new DoubleCollection { 4, 3 },
                Fill = new SolidColorBrush(WpfColor.FromArgb(40, 34, 197, 94))
            };
            Canvas.SetLeft(cropBox, _cropPreviewRect.X + pad);
            Canvas.SetTop(cropBox, _cropPreviewRect.Y + pad);
            InteractionCanvas.Children.Add(cropBox);
        }

        // Borde y manejadores de selección
        if (_selected != null && _annotations.Contains(_selected))
        {
            if (_selected.IsLineLike)
            {
                DrawHandle(new WpfPoint(_selected.X1 + pad, _selected.Y1 + pad));
                DrawHandle(new WpfPoint(_selected.X2 + pad, _selected.Y2 + pad));
            }
            else
            {
                var r = _selected.Bounds;
                var selRect = new WpfRectangle
                {
                    Width = r.Width,
                    Height = r.Height,
                    Stroke = new SolidColorBrush(WpfColor.FromRgb(56, 189, 248)),
                    StrokeThickness = 1.5 / _zoom,
                    StrokeDashArray = new DoubleCollection { 4, 2 },
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(selRect, r.X + pad);
                Canvas.SetTop(selRect, r.Y + pad);
                InteractionCanvas.Children.Add(selRect);

                DrawHandle(new WpfPoint(r.Left + pad, r.Top + pad));
                DrawHandle(new WpfPoint(r.Right + pad, r.Top + pad));
                DrawHandle(new WpfPoint(r.Left + pad, r.Bottom + pad));
                DrawHandle(new WpfPoint(r.Right + pad, r.Bottom + pad));
            }

            DeleteBtn.Visibility = Visibility.Visible;
            EditTextBtn.Visibility = _selected.Kind is EditorTool.Text or EditorTool.Callout
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        else
        {
            DeleteBtn.Visibility = Visibility.Collapsed;
            EditTextBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void DrawHandle(WpfPoint center)
    {
        double size = 9 / _zoom;
        var handle = new WpfRectangle
        {
            Width = size,
            Height = size,
            Fill = System.Windows.Media.Brushes.White,
            Stroke = new SolidColorBrush(WpfColor.FromRgb(34, 197, 94)),
            StrokeThickness = 1.5 / _zoom,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(handle, center.X - size / 2);
        Canvas.SetTop(handle, center.Y - size / 2);
        InteractionCanvas.Children.Add(handle);
    }

    private void Canvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var imgPt = ToImageCoords(e.GetPosition(InteractionCanvas));
        _dragStartImg = imgPt;

        if (_activeTool == EditorTool.Select)
        {
            // Primero comprobar si hizo clic en un handle del objeto seleccionado
            if (_selected != null)
            {
                int handleIdx = HitTestHandle(_selected, imgPt);
                if (handleIdx >= 0)
                {
                    _activeHandleIndex = handleIdx;
                    _beforeEditSnapshot = _selected.Clone();
                    Mouse.Capture(InteractionCanvas);
                    return;
                }
            }

            // Buscar objeto debajo del cursor (de arriba hacia abajo)
            _selected = HitTestAnnotation(imgPt);
            if (e.ClickCount == 2 && _selected != null && _selected.Kind is EditorTool.Text or EditorTool.Callout)
            {
                RedrawOverlayChrome();
                EditSelectedText();
                return;
            }
            if (_selected != null)
            {
                _isDraggingSelection = true;
                _beforeEditSnapshot = _selected.Clone();
                Mouse.Capture(InteractionCanvas);
            }
            RedrawOverlayChrome();
            return;
        }

        if (_activeTool == EditorTool.StepNumber)
        {
            double radius = Math.Max(16, _fontSize * 1.05);
            var step = new AnnotationItem
            {
                Kind = EditorTool.StepNumber,
                X1 = imgPt.X - radius,
                Y1 = imgPt.Y - radius,
                X2 = imgPt.X + radius,
                Y2 = imgPt.Y + radius,
                StrokeColor = _activeColor,
                StepNumber = _nextStepNumber++
            };
            _history.Execute(new AddAnnotationCommand(_annotations, step, RenderCanvas));
            _selected = step;
            RedrawOverlayChrome();
            SetStatus($"Paso #{step.StepNumber} añadido.");
            return;
        }

        if (_activeTool == EditorTool.Crop)
        {
            _isDrawing = true;
            _cropPreviewRect = new WpfRect(imgPt, new System.Windows.Size(1, 1));
            Mouse.Capture(InteractionCanvas);
            return;
        }

        // Creación interactiva mediante arrastre
        _isDrawing = true;
        _selected = null;

        var color = _activeTool == EditorTool.Highlighter
            ? WpfColor.FromRgb(250, 204, 21) // Amarillo fluorescente por defecto
            : _activeColor;

        _draftItem = new AnnotationItem
        {
            Kind = _activeTool,
            X1 = imgPt.X,
            Y1 = imgPt.Y,
            X2 = imgPt.X,
            Y2 = imgPt.Y,
            StrokeColor = color,
            FillColor = WpfColor.FromArgb(48, color.R, color.G, color.B),
            HasFill = _hasFill || _activeTool == EditorTool.Text,
            StrokeThickness = _strokeThickness,
            FontSize = _fontSize,
            Text = _activeTool == EditorTool.Callout ? "Paso explicativo" : "Texto"
        };

        Mouse.Capture(InteractionCanvas);
        RenderCanvas();
    }

    private void Canvas_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var imgPt = ToImageCoords(e.GetPosition(InteractionCanvas));

        if (_activeHandleIndex >= 0 && _selected != null)
        {
            ResizeSelectedWithHandle(_selected, _activeHandleIndex, imgPt);
            ScheduleRender();
            return;
        }

        if (_isDraggingSelection && _selected != null && _beforeEditSnapshot != null)
        {
            double dx = imgPt.X - _dragStartImg.X;
            double dy = imgPt.Y - _dragStartImg.Y;
            _selected.CopyFrom(_beforeEditSnapshot);
            _selected.Offset(dx, dy);
            ScheduleRender();
            return;
        }

        if (_isDrawing && _activeTool == EditorTool.Crop)
        {
            _cropPreviewRect = new WpfRect(
                Math.Min(_dragStartImg.X, imgPt.X),
                Math.Min(_dragStartImg.Y, imgPt.Y),
                Math.Abs(imgPt.X - _dragStartImg.X),
                Math.Abs(imgPt.Y - _dragStartImg.Y));
            RedrawOverlayChrome();
            return;
        }

        if (_isDrawing && _draftItem != null)
        {
            _draftItem.X2 = imgPt.X;
            _draftItem.Y2 = imgPt.Y;
            ScheduleRender();
        }
    }

    private void Canvas_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isClosed) return;

        bool hadActiveInteraction = _isDrawing || _isDraggingSelection || _activeHandleIndex >= 0;
        if (!hadActiveInteraction) return;

        if ((_isDraggingSelection || _activeHandleIndex >= 0) && _selected != null && _beforeEditSnapshot != null)
        {
            _selected.CopyFrom(_beforeEditSnapshot);
        }

        _isDrawing = false;
        _isDraggingSelection = false;
        _activeHandleIndex = -1;
        _draftItem = null;
        _beforeEditSnapshot = null;
        _cropPreviewRect = WpfRect.Empty;
        RenderCanvas();
    }

    private void Canvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_activeHandleIndex >= 0 && _selected != null && _beforeEditSnapshot != null)
        {
            var target = _selected;
            var before = _beforeEditSnapshot;
            _activeHandleIndex = -1;
            _beforeEditSnapshot = null;
            Mouse.Capture(null);

            var after = target.Clone();
            _history.Execute(new ModifyAnnotationCommand(target, before, after, RenderCanvas));
            return;
        }

        if (_isDraggingSelection && _selected != null && _beforeEditSnapshot != null)
        {
            var target = _selected;
            var before = _beforeEditSnapshot;
            _isDraggingSelection = false;
            _beforeEditSnapshot = null;
            Mouse.Capture(null);

            var after = target.Clone();
            if (Math.Abs(after.X1 - before.X1) > 0.5 || Math.Abs(after.Y1 - before.Y1) > 0.5)
            {
                _history.Execute(new ModifyAnnotationCommand(target, before, after, RenderCanvas));
            }
            return;
        }

        if (_isDrawing && _activeTool == EditorTool.Crop)
        {
            _isDrawing = false;
            Mouse.Capture(null);

            var rect = new DrawingRect(
                (int)Math.Round(_cropPreviewRect.X),
                (int)Math.Round(_cropPreviewRect.Y),
                (int)Math.Round(_cropPreviewRect.Width),
                (int)Math.Round(_cropPreviewRect.Height));

            _cropPreviewRect = WpfRect.Empty;

            if (rect.Width >= 12 && rect.Height >= 12)
            {
                var cmd = new CropCanvasCommand(
                    () => _baseBitmap,
                    _annotations,
                    rect,
                    (newBmp, newItems) =>
                    {
                        _baseBitmap.Dispose();
                        _baseBitmap = newBmp;
                        _cachedBaseSource = null;
                        _annotations = newItems;
                        _selected = null;
                        RenderCanvas();
                    });
                _history.Execute(cmd);
                SetStatus($"Imagen recortada a {_baseBitmap.Width} × {_baseBitmap.Height} px.");
            }
            else
            {
                RedrawOverlayChrome();
            }

            SelectTool(EditorTool.Select);
            return;
        }

        if (_isDrawing && _draftItem != null)
        {
            _isDrawing = false;
            Mouse.Capture(null);

            var created = _draftItem;
            _draftItem = null;

            // Si el usuario solo hizo clic con Texto o Callout, darle un tamaño mínimo cómodo
            if (created.Kind is EditorTool.Text or EditorTool.Callout &&
                (Math.Abs(created.X2 - created.X1) < 20 || Math.Abs(created.Y2 - created.Y1) < 20))
            {
                created.X2 = created.X1 + 220;
                created.Y2 = created.Y1 + (created.Kind == EditorTool.Callout ? 72 : 42);
            }

            double dx = created.X2 - created.X1;
            double dy = created.Y2 - created.Y1;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist >= 6)
            {
                if (created.Kind is EditorTool.Text or EditorTool.Callout)
                {
                    var text = PromptForText(created.Kind == EditorTool.Callout ? "Texto del globo / callout" : "Texto de la anotación", created.Text);
                    if (text == null)
                    {
                        RenderCanvas();
                        return;
                    }
                    created.Text = text;
                }

                _history.Execute(new AddAnnotationCommand(_annotations, created, RenderCanvas));
                _selected = created;
                RedrawOverlayChrome();
            }
            else
            {
                RenderCanvas();
            }
        }
    }

    private void ResizeSelectedWithHandle(AnnotationItem item, int handleIdx, WpfPoint pt)
    {
        if (item.IsLineLike)
        {
            if (handleIdx == 0) { item.X1 = pt.X; item.Y1 = pt.Y; }
            else { item.X2 = pt.X; item.Y2 = pt.Y; }
            return;
        }

        var r = item.Bounds;
        double left = r.Left, top = r.Top, right = r.Right, bottom = r.Bottom;
        switch (handleIdx)
        {
            case 0: left = pt.X; top = pt.Y; break;
            case 1: right = pt.X; top = pt.Y; break;
            case 2: left = pt.X; bottom = pt.Y; break;
            case 3: right = pt.X; bottom = pt.Y; break;
        }

        item.X1 = left;
        item.Y1 = top;
        item.X2 = right;
        item.Y2 = bottom;
    }

    private int HitTestHandle(AnnotationItem item, WpfPoint imgPt)
    {
        double tol = 10.0 / _zoom;
        if (item.IsLineLike)
        {
            if (Distance(imgPt, new WpfPoint(item.X1, item.Y1)) <= tol) return 0;
            if (Distance(imgPt, new WpfPoint(item.X2, item.Y2)) <= tol) return 3;
            return -1;
        }

        var r = item.Bounds;
        WpfPoint[] corners =
        {
            new(r.Left, r.Top),
            new(r.Right, r.Top),
            new(r.Left, r.Bottom),
            new(r.Right, r.Bottom)
        };

        for (int i = 0; i < corners.Length; i++)
        {
            if (Distance(imgPt, corners[i]) <= tol) return i;
        }
        return -1;
    }

    private AnnotationItem? HitTestAnnotation(WpfPoint pt)
    {
        double tol = 8.0 / _zoom;
        for (int i = _annotations.Count - 1; i >= 0; i--)
        {
            var item = _annotations[i];
            if (item.IsLineLike)
            {
                if (DistanceToSegment(pt, new WpfPoint(item.X1, item.Y1), new WpfPoint(item.X2, item.Y2)) <= tol + item.StrokeThickness)
                    return item;
            }
            else
            {
                var r = item.Bounds;
                r.Inflate(tol, tol);
                if (r.Contains(pt))
                    return item;
            }
        }
        return null;
    }

    private static double Distance(WpfPoint a, WpfPoint b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double DistanceToSegment(WpfPoint p, WpfPoint a, WpfPoint b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double lenSq = dx * dx + dy * dy;
        if (lenSq < 0.001) return Distance(p, a);
        double t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0, 1);
        return Distance(p, new WpfPoint(a.X + t * dx, a.Y + t * dy));
    }

    private string? PromptForText(string title, string initialText)
    {
        var dlg = new Window
        {
            Title = title,
            Width = 380,
            Height = 190,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(WpfColor.FromRgb(17, 24, 39)),
            Foreground = System.Windows.Media.Brushes.White
        };

        var panel = new StackPanel { Margin = new Thickness(14) };
        var box = new System.Windows.Controls.TextBox
        {
            Text = initialText,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 82,
            Background = new SolidColorBrush(WpfColor.FromRgb(31, 41, 55)),
            Foreground = System.Windows.Media.Brushes.White,
            BorderBrush = new SolidColorBrush(WpfColor.FromRgb(55, 65, 81)),
            Padding = new Thickness(8),
            FontSize = 13
        };
        panel.Children.Add(box);

        var btns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var okBtn = new System.Windows.Controls.Button { Content = "Aceptar", Width = 86, Height = 28, Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        var cancelBtn = new System.Windows.Controls.Button { Content = "Cancelar", Width = 86, Height = 28, IsCancel = true };
        okBtn.Click += (_, _) => { dlg.DialogResult = true; dlg.Close(); };
        btns.Children.Add(okBtn);
        btns.Children.Add(cancelBtn);
        panel.Children.Add(btns);

        dlg.Content = panel;
        dlg.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };

        return dlg.ShowDialog() == true ? box.Text : null;
    }

    private void EditSelectedText()
    {
        if (_selected == null) return;
        var before = _selected.Clone();
        var updated = PromptForText("Editar texto", _selected.Text);
        if (updated != null && updated != _selected.Text)
        {
            var after = _selected.Clone();
            after.Text = updated;
            _history.Execute(new ModifyAnnotationCommand(_selected, before, after, RenderCanvas));
        }
    }

    private void UpdateUndoRedoButtons()
    {
        UndoBtn.IsEnabled = _history.CanUndo;
        RedoBtn.IsEnabled = _history.CanRedo;
    }

    private void SetZoom(double value)
    {
        _zoom = Math.Clamp(value, 0.15, 4.0);
        CanvasScale.ScaleX = _zoom;
        CanvasScale.ScaleY = _zoom;
        ZoomLabel.Text = $"{Math.Round(_zoom * 100)}%";
        RedrawOverlayChrome();
    }

    private void FitToWidth()
    {
        double availW = Math.Max(200, CanvasScroll.ViewportWidth - 64);
        double target = availW / Math.Max(1, _baseBitmap.Width + CurrentPadding * 2);
        SetZoom(Math.Min(1.0, target));
    }

    private void SetStatus(string msg)
    {
        if (StatusText != null)
            StatusText.Text = msg;
    }

    // --- Eventos de UI ---

    private void Tool_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton rb && rb.Tag is string tag && Enum.TryParse<EditorTool>(tag, out var tool))
        {
            _activeTool = tool;
            if (InteractionCanvas != null)
            {
                InteractionCanvas.Cursor = tool == EditorTool.Select ? System.Windows.Input.Cursors.Arrow : System.Windows.Input.Cursors.Cross;
            }
            SetStatus($"Herramienta: {tool}");
        }
    }

    private void SelectTool(EditorTool tool)
    {
        _activeTool = tool;
        switch (tool)
        {
            case EditorTool.Select: ToolSelect.IsChecked = true; break;
            case EditorTool.StepNumber: ToolStep.IsChecked = true; break;
            case EditorTool.Arrow: ToolArrow.IsChecked = true; break;
            case EditorTool.Line: ToolLine.IsChecked = true; break;
            case EditorTool.Rectangle: ToolRect.IsChecked = true; break;
            case EditorTool.Ellipse: ToolEllipse.IsChecked = true; break;
            case EditorTool.Text: ToolText.IsChecked = true; break;
            case EditorTool.Callout: ToolCallout.IsChecked = true; break;
            case EditorTool.Highlighter: ToolHighlight.IsChecked = true; break;
            case EditorTool.Spotlight: ToolSpotlight.IsChecked = true; break;
            case EditorTool.Blur: ToolBlur.IsChecked = true; break;
            case EditorTool.Pixelate: ToolPixelate.IsChecked = true; break;
            case EditorTool.Crop: ToolCrop.IsChecked = true; break;
        }
    }

    private void ColorPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string hex)
        {
            _activeColor = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            if (_selected != null)
            {
                var before = _selected.Clone();
                var after = _selected.Clone();
                after.StrokeColor = _activeColor;
                after.FillColor = WpfColor.FromArgb(48, _activeColor.R, _activeColor.G, _activeColor.B);
                _history.Execute(new ModifyAnnotationCommand(_selected, before, after, RenderCanvas));
            }
        }
    }

    private void ThicknessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _strokeThickness = e.NewValue;
        if (ThicknessLabel != null) ThicknessLabel.Text = $"{(int)_strokeThickness}px";
        if (_selected != null && IsLoaded)
        {
            var before = _selected.Clone();
            var after = _selected.Clone();
            after.StrokeThickness = _strokeThickness;
            _history.Execute(new ModifyAnnotationCommand(_selected, before, after, RenderCanvas));
        }
    }

    private void FontSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _fontSize = e.NewValue;
        if (FontSizeLabel != null) FontSizeLabel.Text = $"{(int)_fontSize}pt";
        if (_selected != null && IsLoaded)
        {
            var before = _selected.Clone();
            var after = _selected.Clone();
            after.FontSize = _fontSize;
            _history.Execute(new ModifyAnnotationCommand(_selected, before, after, RenderCanvas));
        }
    }

    private void PropertyCheck_Changed(object sender, RoutedEventArgs e)
    {
        _hasFill = FillCheck.IsChecked == true;
        if (_selected != null && IsLoaded)
        {
            var before = _selected.Clone();
            var after = _selected.Clone();
            after.HasFill = _hasFill;
            _history.Execute(new ModifyAnnotationCommand(_selected, before, after, RenderCanvas));
        }
    }

    private void FinishOption_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) RenderCanvas();
    }

    private void ResetSteps_Click(object sender, RoutedEventArgs e)
    {
        _nextStepNumber = 1;
        SetStatus("Contador de pasos reiniciado a 1.");
    }

    private void EditSelectedText_Click(object sender, RoutedEventArgs e) => EditSelectedText();

    private void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_selected != null)
        {
            var item = _selected;
            _selected = null;
            _history.Execute(new RemoveAnnotationCommand(_annotations, item, RenderCanvas));
            SetStatus("Anotación eliminada.");
        }
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => _history.Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => _history.Redo();
    private void FitWidth_Click(object sender, RoutedEventArgs e) => FitToWidth();
    private void ZoomReset_Click(object sender, RoutedEventArgs e) => SetZoom(1.0);
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => SetZoom(_zoom * 1.15);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => SetZoom(_zoom / 1.15);

    private void CanvasScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            e.Handled = true;
            SetZoom(e.Delta > 0 ? _zoom * 1.12 : _zoom / 1.12);
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => CopyFlattened();
    private void Save_Click(object sender, RoutedEventArgs e) => SaveQuick();
    private void SaveAs_Click(object sender, RoutedEventArgs e) => SaveAsDialog();

    private void CopyFlattened()
    {
        var finalImg = AnnotationRenderer.RenderFlattened(
            _baseBitmap, _cachedBaseSource, _annotations, BorderCheck.IsChecked == true, ShadowCheck.IsChecked == true);
        ScreenCaptureService.CopyToClipboard(finalImg);
        SetStatus("Imagen copiada al portapapeles (lista para pegar).");
    }

    private void SaveQuick()
    {
        var finalImg = AnnotationRenderer.RenderFlattened(
            _baseBitmap, _cachedBaseSource, _annotations, BorderCheck.IsChecked == true, ShadowCheck.IsChecked == true);
        var path = _settingsService.BuildDefaultFilePath(_settings);
        ScreenCaptureService.SaveBitmapSource(finalImg, path, _settings.ImageFormat, _settings.JpegQuality);
        SetStatus($"Guardado en: {path}");
    }

    private void SaveAsDialog()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Guardar captura de screenCap",
            InitialDirectory = _settings.SaveDirectory,
            FileName = System.IO.Path.GetFileName(_settingsService.BuildDefaultFilePath(_settings)),
            Filter = "PNG (*.png)|*.png|JPEG (*.jpg)|*.jpg|BMP (*.bmp)|*.bmp"
        };

        if (dlg.ShowDialog(this) == true)
        {
            var ext = System.IO.Path.GetExtension(dlg.FileName).ToLowerInvariant();
            var fmt = ext switch
            {
                ".jpg" or ".jpeg" => SaveImageFormat.Jpg,
                ".bmp" => SaveImageFormat.Bmp,
                _ => SaveImageFormat.Png
            };
            var finalImg = AnnotationRenderer.RenderFlattened(
                _baseBitmap, _cachedBaseSource, _annotations, BorderCheck.IsChecked == true, ShadowCheck.IsChecked == true);
            ScreenCaptureService.SaveBitmapSource(finalImg, dlg.FileName, fmt, _settings.JpegQuality);
            SetStatus($"Guardado en: {dlg.FileName}");
        }
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (ctrl && e.Key == Key.C) { CopyFlattened(); e.Handled = true; return; }
        if (ctrl && shift && e.Key == Key.S) { SaveAsDialog(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.S) { SaveQuick(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.Z) { _history.Undo(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.Y) { _history.Redo(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.D && _selected != null)
        {
            var dup = _selected.Clone();
            dup.Offset(18, 18);
            var copy = new AnnotationItem();
            copy.CopyFrom(dup);
            _history.Execute(new AddAnnotationCommand(_annotations, copy, RenderCanvas));
            _selected = copy;
            RedrawOverlayChrome();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Delete && _selected != null)
        {
            DeleteSelected_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            SelectTool(EditorTool.Select);
            _selected = null;
            RedrawOverlayChrome();
            e.Handled = true;
            return;
        }

        if (!ctrl)
        {
            switch (e.Key)
            {
                case Key.V: SelectTool(EditorTool.Select); break;
                case Key.N: SelectTool(EditorTool.StepNumber); break;
                case Key.A: SelectTool(EditorTool.Arrow); break;
                case Key.L: SelectTool(EditorTool.Line); break;
                case Key.R: SelectTool(EditorTool.Rectangle); break;
                case Key.E: SelectTool(EditorTool.Ellipse); break;
                case Key.T: SelectTool(EditorTool.Text); break;
                case Key.C: SelectTool(EditorTool.Callout); break;
                case Key.H: SelectTool(EditorTool.Highlighter); break;
                case Key.S: SelectTool(EditorTool.Spotlight); break;
                case Key.B: SelectTool(EditorTool.Blur); break;
                case Key.P: SelectTool(EditorTool.Pixelate); break;
                case Key.X: SelectTool(EditorTool.Crop); break;
            }
        }
    }
}

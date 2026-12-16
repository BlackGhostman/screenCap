using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using GreenCap.App.Editor;
using GreenCap.App.Native;
using GreenCap.App.Services;
using GreenCap.Core.Imaging;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;
using WpfRectangle = System.Windows.Shapes.Rectangle;
using DrawingRect = System.Drawing.Rectangle;
using DrawingPoint = System.Drawing.Point;
using DrawingColor = System.Drawing.Color;

namespace GreenCap.App.Windows;

public enum OverlaySelectionMode
{
    Region,
    ScrollRegion,
    Window,
    ReadAloud
}

public enum OverlayResultAction
{
    ConfirmSelection,
    CopyToClipboard,
    SaveAs,
    SaveQuick,
    ReadAloud,
    OpenEditor
}

public sealed record OverlaySelectionResult(
    bool Confirmed,
    DrawingRect PhysicalRect,
    OverlayResultAction Action = OverlayResultAction.ConfirmSelection,
    List<AnnotationItem>? Annotations = null);

internal enum OverlayInteractionKind
{
    None,
    Selecting,
    MovingSelection,
    ResizingSelection,
    DrawingAnnotation
}

internal sealed class SelectionOverlaySession
{
    private readonly TaskCompletionSource<OverlaySelectionResult> _tcs = new();
    private bool _isFinished;

    public OverlaySelectionMode Mode { get; }
    public List<DetectedWindowInfo> DetectedWindows { get; }
    public DrawingRect VirtualBounds { get; }
    public List<SelectionOverlayWindow> Windows { get; } = [];

    // Estado de selección inicial y edición Lightshot
    public bool SupportsInlineEditing => Mode == OverlaySelectionMode.Region;
    public bool IsEditingSelection { get; private set; }
    public DrawingRect SelectionPhysicalRect { get; private set; } = DrawingRect.Empty;
    public OverlayInteractionKind Interaction { get; private set; } = OverlayInteractionKind.None;

    public DrawingPoint DragStartPhysical { get; private set; }
    private DrawingRect _rectAtDragStart = DrawingRect.Empty;
    private int _activeResizeHandle = -1; // 0=TL,1=T,2=TR,3=L,4=R,5=BL,6=B,7=BR

    public DetectedWindowInfo? HoveredWindow { get; private set; }

    // Estado de anotaciones estilo Lightshot (en coordenadas físicas relativas a SelectionPhysicalRect)
    public EditorTool? ActiveTool { get; private set; }
    public WpfColor ActiveColor { get; private set; } = WpfColor.FromRgb(239, 68, 68);
    public double StrokeThickness { get; private set; } = 3.0;
    public double FontSize { get; private set; } = 16.0;
    public bool HasFill { get; private set; }
    public int NextStepNumber { get; private set; } = 1;
    public List<AnnotationItem> Annotations { get; } = [];
    public AnnotationItem? DraftAnnotation { get; private set; }

    public Task<OverlaySelectionResult> CompletionTask => _tcs.Task;

    public SelectionOverlaySession(
        OverlaySelectionMode mode,
        List<DetectedWindowInfo> detectedWindows,
        DrawingRect virtualBounds)
    {
        Mode = mode;
        DetectedWindows = detectedWindows;
        VirtualBounds = virtualBounds;
    }

    public void StartNewSelection(DrawingPoint physicalStart)
    {
        CommitAnyInlineText();
        IsEditingSelection = false;
        SelectionPhysicalRect = DrawingRect.Empty;
        Annotations.Clear();
        DraftAnnotation = null;
        ActiveTool = null;

        Interaction = OverlayInteractionKind.Selecting;
        DragStartPhysical = physicalStart;

        foreach (var w in Windows)
        {
            w.HideCrosshair();
            w.HideInlineEditingChrome();
        }
    }

    public void UpdateSelectionDrag(DrawingPoint physicalCurrent)
    {
        var physRect = MakePhysicalRect(DragStartPhysical, physicalCurrent);
        physRect = DrawingRect.Intersect(VirtualBounds, physRect);
        string label = $"{physRect.Width} × {physRect.Height} px";

        foreach (var w in Windows)
        {
            bool showDetails = w.ContainsPhysicalPoint(physicalCurrent);
            w.RenderGlobalSelection(physRect, label, showBadge: showDetails, showResizeHandles: false);
            if (showDetails)
                w.UpdateMagnifierAtPhysicalPoint(physicalCurrent);
            else
                w.HideMagnifier();
        }
    }

    public void FinishSelectionDrag(DrawingPoint physicalEnd)
    {
        Interaction = OverlayInteractionKind.None;
        var physRect = DrawingRect.Intersect(VirtualBounds, MakePhysicalRect(DragStartPhysical, physicalEnd));

        // Si el usuario solo hizo clic (sin arrastrar) en modo Region y hay una ventana debajo, seleccionar esa ventana
        if (physRect.Width < 8 && physRect.Height < 8 && Mode == OverlaySelectionMode.Region && HoveredWindow != null)
        {
            EnterInlineEditing(HoveredWindow.Bounds);
            return;
        }

        if (physRect.Width >= 8 && physRect.Height >= 8)
        {
            if (SupportsInlineEditing)
                EnterInlineEditing(physRect);
            else
                Complete(confirmed: true, physRect, OverlayResultAction.ConfirmSelection);
            return;
        }

        // Selección demasiado pequeña: restaurar estado para intentar de nuevo
        foreach (var w in Windows)
        {
            w.ClearSelectionVisual();
        }
    }

    private void EnterInlineEditing(DrawingRect physRect)
    {
        SelectionPhysicalRect = DrawingRect.Intersect(VirtualBounds, physRect);
        IsEditingSelection = true;
        Interaction = OverlayInteractionKind.None;

        foreach (var w in Windows)
        {
            w.HideCrosshair();
            w.HideMagnifier();
            w.SetEditingBanner(StrokeThickness, FontSize);
        }

        RefreshInlineEditingVisuals();
    }

    public void StartMovingSelection(DrawingPoint physicalStart)
    {
        CommitAnyInlineText();
        Interaction = OverlayInteractionKind.MovingSelection;
        DragStartPhysical = physicalStart;
        _rectAtDragStart = SelectionPhysicalRect;
        HideColorPopups();
    }

    public void UpdateMovingSelection(DrawingPoint physicalCurrent)
    {
        int dx = physicalCurrent.X - DragStartPhysical.X;
        int dy = physicalCurrent.Y - DragStartPhysical.Y;

        int newLeft = Math.Clamp(_rectAtDragStart.Left + dx, VirtualBounds.Left, VirtualBounds.Right - _rectAtDragStart.Width);
        int newTop = Math.Clamp(_rectAtDragStart.Top + dy, VirtualBounds.Top, VirtualBounds.Bottom - _rectAtDragStart.Height);

        SelectionPhysicalRect = new DrawingRect(newLeft, newTop, _rectAtDragStart.Width, _rectAtDragStart.Height);
        RefreshInlineEditingVisuals();
    }

    public void StartResizingSelection(int handleIndex, DrawingPoint physicalStart)
    {
        CommitAnyInlineText();
        Interaction = OverlayInteractionKind.ResizingSelection;
        _activeResizeHandle = handleIndex;
        DragStartPhysical = physicalStart;
        _rectAtDragStart = SelectionPhysicalRect;
        HideColorPopups();
    }

    public void UpdateResizingSelection(DrawingPoint physicalCurrent)
    {
        int oldLeft = SelectionPhysicalRect.Left;
        int oldTop = SelectionPhysicalRect.Top;

        int left = _rectAtDragStart.Left;
        int top = _rectAtDragStart.Top;
        int right = _rectAtDragStart.Right;
        int bottom = _rectAtDragStart.Bottom;

        int x = Math.Clamp(physicalCurrent.X, VirtualBounds.Left, VirtualBounds.Right);
        int y = Math.Clamp(physicalCurrent.Y, VirtualBounds.Top, VirtualBounds.Bottom);

        const int minSize = 16;
        switch (_activeResizeHandle)
        {
            case 0: left = Math.Min(x, right - minSize); top = Math.Min(y, bottom - minSize); break;
            case 1: top = Math.Min(y, bottom - minSize); break;
            case 2: right = Math.Max(x, left + minSize); top = Math.Min(y, bottom - minSize); break;
            case 3: left = Math.Min(x, right - minSize); break;
            case 4: right = Math.Max(x, left + minSize); break;
            case 5: left = Math.Min(x, right - minSize); bottom = Math.Max(y, top + minSize); break;
            case 6: bottom = Math.Max(y, top + minSize); break;
            case 7: right = Math.Max(x, left + minSize); bottom = Math.Max(y, top + minSize); break;
        }

        SelectionPhysicalRect = new DrawingRect(left, top, Math.Max(minSize, right - left), Math.Max(minSize, bottom - top));

        int shiftX = SelectionPhysicalRect.Left - oldLeft;
        int shiftY = SelectionPhysicalRect.Top - oldTop;
        if (shiftX != 0 || shiftY != 0)
        {
            foreach (var item in Annotations)
            {
                item.Offset(-shiftX, -shiftY);
            }
        }

        RefreshInlineEditingVisuals();
    }

    public void StartDrawingAnnotation(DrawingPoint physicalStart)
    {
        if (ActiveTool == null || !IsEditingSelection) return;

        CommitAnyInlineText();
        HideColorPopups();

        double relX = Math.Clamp(physicalStart.X - SelectionPhysicalRect.Left, 0, SelectionPhysicalRect.Width);
        double relY = Math.Clamp(physicalStart.Y - SelectionPhysicalRect.Top, 0, SelectionPhysicalRect.Height);

        if (ActiveTool == EditorTool.StepNumber)
        {
            double radius = Math.Max(16, FontSize * 1.05);
            var step = new AnnotationItem
            {
                Kind = EditorTool.StepNumber,
                X1 = relX - radius,
                Y1 = relY - radius,
                X2 = relX + radius,
                Y2 = relY + radius,
                StrokeColor = ActiveColor,
                StepNumber = NextStepNumber++
            };
            Annotations.Add(step);
            RefreshInlineEditingVisuals();
            return;
        }

        if (ActiveTool is EditorTool.Text or EditorTool.Callout)
        {
            var host = FindWindowForPoint(physicalStart) ?? GetPrimaryToolbarWindow();
            host?.BeginInlineTextInput(physicalStart, new WpfPoint(relX, relY), ActiveTool.Value);
            return;
        }

        Interaction = OverlayInteractionKind.DrawingAnnotation;
        DragStartPhysical = physicalStart;

        var color = ActiveTool == EditorTool.Highlighter
            ? (ActiveColor == WpfColor.FromRgb(239, 68, 68) ? WpfColor.FromRgb(250, 204, 21) : ActiveColor)
            : ActiveColor;

        DraftAnnotation = new AnnotationItem
        {
            Kind = ActiveTool.Value,
            X1 = relX,
            Y1 = relY,
            X2 = relX,
            Y2 = relY,
            StrokeColor = color,
            FillColor = WpfColor.FromArgb(48, color.R, color.G, color.B),
            HasFill = HasFill,
            HasShadow = ActiveTool is not (EditorTool.Highlighter or EditorTool.Spotlight or EditorTool.Blur or EditorTool.Pixelate),
            StrokeThickness = StrokeThickness,
            FontSize = FontSize
        };

        if (ActiveTool is EditorTool.Freehand or EditorTool.Highlighter)
        {
            DraftAnnotation.Points.Add(new WpfPoint(relX, relY));
        }

        RefreshAnnotationsOnly();
    }

    public void UpdateDrawingAnnotation(DrawingPoint physicalCurrent)
    {
        if (DraftAnnotation == null) return;

        double relX = Math.Clamp(physicalCurrent.X - SelectionPhysicalRect.Left, 0, SelectionPhysicalRect.Width);
        double relY = Math.Clamp(physicalCurrent.Y - SelectionPhysicalRect.Top, 0, SelectionPhysicalRect.Height);

        DraftAnnotation.X2 = relX;
        DraftAnnotation.Y2 = relY;

        if (DraftAnnotation.Kind is EditorTool.Freehand or EditorTool.Highlighter)
        {
            var last = DraftAnnotation.Points[^1];
            double dx = relX - last.X;
            double dy = relY - last.Y;
            if (dx * dx + dy * dy >= 4.0)
            {
                DraftAnnotation.Points.Add(new WpfPoint(relX, relY));
            }
        }

        RefreshAnnotationsOnly();
    }

    public void FinishCurrentInteraction(DrawingPoint physicalEnd)
    {
        switch (Interaction)
        {
            case OverlayInteractionKind.Selecting:
                FinishSelectionDrag(physicalEnd);
                break;

            case OverlayInteractionKind.MovingSelection:
            case OverlayInteractionKind.ResizingSelection:
                Interaction = OverlayInteractionKind.None;
                _activeResizeHandle = -1;
                RefreshInlineEditingVisuals();
                break;

            case OverlayInteractionKind.DrawingAnnotation:
                Interaction = OverlayInteractionKind.None;
                if (DraftAnnotation != null)
                {
                    var item = DraftAnnotation;
                    DraftAnnotation = null;

                    double dx = item.X2 - item.X1;
                    double dy = item.Y2 - item.Y1;
                    bool valid = item.Kind is EditorTool.Freehand or EditorTool.Highlighter
                        ? item.Points.Count >= 1
                        : Math.Sqrt(dx * dx + dy * dy) >= 4;

                    if (valid)
                    {
                        Annotations.Add(item);
                    }
                    RefreshInlineEditingVisuals();
                }
                break;
        }
    }

    public void CancelCurrentInteraction()
    {
        if (Interaction == OverlayInteractionKind.DrawingAnnotation)
        {
            DraftAnnotation = null;
        }
        Interaction = OverlayInteractionKind.None;
        _activeResizeHandle = -1;

        if (IsEditingSelection)
            RefreshInlineEditingVisuals();
    }

    public void AddTextAnnotation(WpfPoint relPos, string text, EditorTool kind)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        double maxW = Math.Max(160, Math.Min(360, SelectionPhysicalRect.Width - relPos.X - 8));
        double estLines = Math.Max(1, Math.Ceiling(text.Length / Math.Max(12.0, maxW / (FontSize * 0.55))));
        double boxH = kind == EditorTool.Callout
            ? Math.Max(68, estLines * (FontSize * 1.45) + 34)
            : Math.Max(40, estLines * (FontSize * 1.45) + 16);

        var item = new AnnotationItem
        {
            Kind = kind,
            X1 = relPos.X,
            Y1 = relPos.Y,
            X2 = relPos.X + maxW,
            Y2 = relPos.Y + boxH,
            StrokeColor = ActiveColor,
            HasFill = kind == EditorTool.Text ? HasFill : false,
            HasShadow = true,
            StrokeThickness = StrokeThickness,
            FontSize = FontSize,
            Text = text
        };
        Annotations.Add(item);
        RefreshInlineEditingVisuals();
    }

    public void ToggleFill()
    {
        HasFill = !HasFill;
        SyncToolbarsState();
    }

    public void ResetStepCounter()
    {
        NextStepNumber = 1;
    }

    public void ToggleTool(EditorTool tool)
    {
        CommitAnyInlineText();
        ActiveTool = ActiveTool == tool ? null : tool;
        HideColorPopups();
        SyncToolbarsState();
    }

    public void ClearActiveTool()
    {
        CommitAnyInlineText();
        ActiveTool = null;
        HideColorPopups();
        SyncToolbarsState();
    }

    public void SetActiveColor(WpfColor color)
    {
        ActiveColor = color;
        HideColorPopups();
        SyncToolbarsState();
    }

    public void AdjustThickness(int delta)
    {
        StrokeThickness = Math.Clamp(StrokeThickness + delta, 1.0, 16.0);
        FontSize = Math.Clamp(FontSize + delta * 2.0, 10.0, 44.0);
        foreach (var w in Windows)
        {
            w.SetEditingBanner(StrokeThickness, FontSize);
        }
    }

    public void Undo()
    {
        CommitAnyInlineText();
        if (Annotations.Count == 0) return;
        Annotations.RemoveAt(Annotations.Count - 1);
        RefreshInlineEditingVisuals();
    }

    public void UpdateHover(SelectionOverlayWindow activeWindow, DrawingPoint physicalCursor)
    {
        if (IsEditingSelection) return;

        HoveredWindow = DetectedWindows.FirstOrDefault(w => w.Bounds.Contains(physicalCursor.X, physicalCursor.Y));

        DrawingRect highlightRect = DrawingRect.Empty;
        string label = string.Empty;

        if (HoveredWindow != null && Mode != OverlaySelectionMode.ScrollRegion && Mode != OverlaySelectionMode.ReadAloud)
        {
            highlightRect = HoveredWindow.Bounds;
            label = Mode == OverlaySelectionMode.Window
                ? $"{Truncate(HoveredWindow.Title, 36)} ({HoveredWindow.Bounds.Width} × {HoveredWindow.Bounds.Height})"
                : $"{HoveredWindow.Bounds.Width} × {HoveredWindow.Bounds.Height} px";
        }

        foreach (var w in Windows)
        {
            bool isCursorMonitor = ReferenceEquals(w, activeWindow);

            if (isCursorMonitor)
                w.UpdateCrosshairAtPhysicalPoint(physicalCursor);
            else
                w.HideCrosshair();

            if (!highlightRect.IsEmpty)
                w.RenderGlobalSelection(highlightRect, label, showBadge: isCursorMonitor, showResizeHandles: false);
            else
                w.ClearSelectionVisual();

            if (isCursorMonitor && Mode != OverlaySelectionMode.Window)
                w.UpdateMagnifierAtPhysicalPoint(physicalCursor);
            else
                w.HideMagnifier();
        }
    }

    public void ConfirmHoveredWindow()
    {
        if (HoveredWindow != null)
        {
            Complete(confirmed: true, HoveredWindow.Bounds, OverlayResultAction.ConfirmSelection);
        }
    }

    public void CompleteWithAction(OverlayResultAction action)
    {
        CommitAnyInlineText();
        if (SelectionPhysicalRect.IsEmpty || SelectionPhysicalRect.Width < 2 || SelectionPhysicalRect.Height < 2)
        {
            Cancel();
            return;
        }

        var copy = Annotations.Select(a => a.Clone()).ToList();
        Complete(confirmed: true, SelectionPhysicalRect, action, copy);
    }

    public void Cancel()
    {
        Complete(confirmed: false, DrawingRect.Empty, OverlayResultAction.ConfirmSelection);
    }

    private void Complete(bool confirmed, DrawingRect physicalRect, OverlayResultAction action, List<AnnotationItem>? annotations = null)
    {
        if (_isFinished) return;
        _isFinished = true;

        foreach (var w in Windows)
        {
            w.ForceClose();
        }

        _tcs.TrySetResult(new OverlaySelectionResult(confirmed, physicalRect, action, annotations));
    }

    public void RefreshInlineEditingVisuals()
    {
        if (!IsEditingSelection || SelectionPhysicalRect.IsEmpty) return;

        string label = $"{SelectionPhysicalRect.Width} × {SelectionPhysicalRect.Height} px";
        var primaryWin = GetPrimaryToolbarWindow();

        foreach (var w in Windows)
        {
            bool isPrimary = ReferenceEquals(w, primaryWin);
            w.RenderGlobalSelection(SelectionPhysicalRect, label, showBadge: isPrimary, showResizeHandles: true);
            w.RenderInlineAnnotations(SelectionPhysicalRect, Annotations, DraftAnnotation);

            if (isPrimary)
                w.ShowAndPositionToolbars(SelectionPhysicalRect);
            else
                w.HideToolbarsOnly();
        }

        SyncToolbarsState();
    }

    private void RefreshAnnotationsOnly()
    {
        if (!IsEditingSelection || SelectionPhysicalRect.IsEmpty) return;
        foreach (var w in Windows)
        {
            w.RenderInlineAnnotations(SelectionPhysicalRect, Annotations, DraftAnnotation);
        }
    }

    private void SyncToolbarsState()
    {
        foreach (var w in Windows)
        {
            w.SyncToolbarUi(ActiveTool, ActiveColor, HasFill, Annotations.Count > 0);
        }
    }

    private void HideColorPopups()
    {
        foreach (var w in Windows)
        {
            w.HideColorPopup();
        }
    }

    private void CommitAnyInlineText()
    {
        foreach (var w in Windows)
        {
            w.CommitInlineTextIfOpen();
        }
    }

    private SelectionOverlayWindow? FindWindowForPoint(DrawingPoint pt)
        => Windows.FirstOrDefault(w => w.ContainsPhysicalPoint(pt));

    private SelectionOverlayWindow? GetPrimaryToolbarWindow()
    {
        if (Windows.Count == 0) return null;

        // Preferir el monitor que contiene la esquina inferior derecha de la selección
        var br = new DrawingPoint(SelectionPhysicalRect.Right - 1, SelectionPhysicalRect.Bottom - 1);
        var match = FindWindowForPoint(br);
        if (match != null) return match;

        // Fallback: monitor con mayor área de intersección
        SelectionOverlayWindow? best = Windows[0];
        long bestArea = -1;
        foreach (var w in Windows)
        {
            long area = w.IntersectionArea(SelectionPhysicalRect);
            if (area > bestArea)
            {
                bestArea = area;
                best = w;
            }
        }
        return best;
    }

    private static DrawingRect MakePhysicalRect(DrawingPoint a, DrawingPoint b)
    {
        int left = Math.Min(a.X, b.X);
        int top = Math.Min(a.Y, b.Y);
        int width = Math.Abs(b.X - a.X);
        int height = Math.Abs(b.Y - a.Y);
        return new DrawingRect(left, top, Math.Max(1, width), Math.Max(1, height));
    }

    private static string Truncate(string text, int maxLen)
        => text.Length <= maxLen ? text : text[..(maxLen - 1)] + "…";
}

public partial class SelectionOverlayWindow : Window
{
    private readonly Bitmap _frozenScreen;
    private readonly DrawingRect _virtualBounds;
    private readonly MonitorDisplayInfo _monitor;
    private readonly SelectionOverlaySession _session;
    private bool _isClosingInternally;

    // Estado del cuadro de texto en vivo
    private bool _isEditingInlineText;
    private WpfPoint _inlineTextRelPos;
    private EditorTool _inlineTextKind = EditorTool.Text;
    private readonly Dictionary<(Guid Id, DrawingRect SrcRect), System.Windows.Media.Imaging.BitmapSource> _privacyPatchCache = new();

    public static Task<OverlaySelectionResult> SelectRegionAsync(
        Bitmap frozenScreen,
        DrawingRect virtualBounds,
        OverlaySelectionMode mode,
        List<DetectedWindowInfo> windows)
    {
        var session = new SelectionOverlaySession(mode, windows, virtualBounds);
        var monitors = ScreenCaptureService.GetMonitors();

        NativeMethods.GetCursorPos(out var cursorPt);
        SelectionOverlayWindow? cursorWindow = null;

        foreach (var monitor in monitors)
        {
            var win = new SelectionOverlayWindow(frozenScreen, virtualBounds, monitor, session);
            session.Windows.Add(win);
            if (monitor.PhysicalBounds.Contains(cursorPt.X, cursorPt.Y))
                cursorWindow = win;
        }

        foreach (var win in session.Windows)
        {
            win.Show();
        }

        var focusTarget = cursorWindow ?? session.Windows.FirstOrDefault();
        if (focusTarget != null)
        {
            focusTarget.Activate();
            focusTarget.Focus();
        }

        return session.CompletionTask;
    }

    internal SelectionOverlayWindow(
        Bitmap frozenScreen,
        DrawingRect virtualBounds,
        MonitorDisplayInfo monitor,
        SelectionOverlaySession session)
    {
        InitializeComponent();

        _frozenScreen = frozenScreen;
        _virtualBounds = virtualBounds;
        _monitor = monitor;
        _session = session;

        // Left/Top iniciales en WPF usan el DPI del monitor primario; usar esa escala garantiza
        // que el HWND se cree directamente dentro del monitor destino (sin cruzar monitores ni disparar WM_DPICHANGED).
        double primaryScale = GetSystemDpiScale();
        double monitorScaleX = monitor.DpiX / 96.0;
        double monitorScaleY = monitor.DpiY / 96.0;
        Left = monitor.PhysicalBounds.Left / primaryScale;
        Top = monitor.PhysicalBounds.Top / primaryScale;
        Width = monitor.PhysicalBounds.Width / monitorScaleX;
        Height = monitor.PhysicalBounds.Height / monitorScaleY;

        BackgroundImage.Source = CreateMonitorSliceBitmapSource(frozenScreen, virtualBounds, monitor.PhysicalBounds);

        BannerText.Text = session.Mode switch
        {
            OverlaySelectionMode.ScrollRegion => "Captura con Scroll — Arrastra para seleccionar el área desplazable (Esc para cancelar)",
            OverlaySelectionMode.Window => "Capturar Ventana — Haz clic sobre una ventana para capturarla (Esc para cancelar)",
            OverlaySelectionMode.ReadAloud => "Leer texto en voz alta — Arrastra sobre el texto que deseas escuchar (Esc para cancelar)",
            _ => "Capturar Área — Arrastra para seleccionar o haz clic en una ventana (Esc para cancelar)"
        };

        if (session.Mode == OverlaySelectionMode.ScrollRegion)
        {
            BannerBorder.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(56, 189, 248));
            SelectionRect.Stroke = new SolidColorBrush(WpfColor.FromRgb(56, 189, 248));
            SizeBadge.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(56, 189, 248));
        }
        else if (session.Mode == OverlaySelectionMode.ReadAloud)
        {
            BannerBorder.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(168, 85, 247));
            SelectionRect.Stroke = new SolidColorBrush(WpfColor.FromRgb(168, 85, 247));
            SizeBadge.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(168, 85, 247));
        }

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        DpiChanged += OnDpiChanged;
        Closed += OnClosed;
    }

    private static System.Windows.Media.Imaging.BitmapSource CreateMonitorSliceBitmapSource(
        Bitmap frozenScreen,
        DrawingRect virtualBounds,
        DrawingRect monitorBounds)
    {
        var sliceRect = new DrawingRect(
            monitorBounds.Left - virtualBounds.Left,
            monitorBounds.Top - virtualBounds.Top,
            monitorBounds.Width,
            monitorBounds.Height);

        var clipped = DrawingRect.Intersect(new DrawingRect(0, 0, frozenScreen.Width, frozenScreen.Height), sliceRect);

        using var monitorBmp = new Bitmap(monitorBounds.Width, monitorBounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(monitorBmp))
        {
            g.Clear(DrawingColor.Black);
            if (clipped.Width > 0 && clipped.Height > 0)
            {
                int dstX = clipped.Left - sliceRect.Left;
                int dstY = clipped.Top - sliceRect.Top;
                g.DrawImage(
                    frozenScreen,
                    new DrawingRect(dstX, dstY, clipped.Width, clipped.Height),
                    clipped,
                    GraphicsUnit.Pixel);
            }
        }

        return ScreenCaptureService.ToBitmapSource(monitorBmp);
    }

    private static double GetSystemDpiScale()
    {
        try
        {
            uint dpi = NativeMethods.GetDpiForSystem();
            if (dpi >= 96) return dpi / 96.0;
        }
        catch
        {
            // Fallback a 96 DPI
        }
        return 1.0;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        ApplyPhysicalBounds();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyPhysicalBounds();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, () =>
        {
            ApplyPhysicalBounds();
            UpdateDimOverlay(WpfRect.Empty);
        });
        UpdateDimOverlay(WpfRect.Empty);
    }

    private void OnDpiChanged(object sender, System.Windows.DpiChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, () =>
        {
            ApplyPhysicalBounds();
            if (_session.IsEditingSelection)
                _session.RefreshInlineEditingVisuals();
            else
                UpdateDimOverlay(WpfRect.Empty);
        });
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        BackgroundImage.Source = null;
        MagnifierImage.Source = null;
        InlineAnnotationsImage.Source = null;
        ResizeHandlesCanvas.Children.Clear();
        _privacyPatchCache.Clear();

        if (!_isClosingInternally)
        {
            _session.Cancel();
        }
    }

    internal void ForceClose()
    {
        if (_isClosingInternally) return;
        _isClosingInternally = true;
        try
        {
            if (Mouse.Captured == this)
                Mouse.Capture(null);
            Close();
        }
        catch
        {
            // Ignorar si ya estaba cerrándose
        }
    }

    private void ApplyPhysicalBounds()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        NativeMethods.SetWindowPos(
            hwnd,
            NativeMethods.HWND_TOPMOST,
            _monitor.PhysicalBounds.Left,
            _monitor.PhysicalBounds.Top,
            _monitor.PhysicalBounds.Width,
            _monitor.PhysicalBounds.Height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    internal bool ContainsPhysicalPoint(DrawingPoint pt)
        => _monitor.PhysicalBounds.Contains(pt.X, pt.Y);

    internal long IntersectionArea(DrawingRect rect)
    {
        var i = DrawingRect.Intersect(_monitor.PhysicalBounds, rect);
        if (i.IsEmpty || i.Width <= 0 || i.Height <= 0) return 0;
        return (long)i.Width * i.Height;
    }

    private (double ScaleX, double ScaleY) GetDipToPhysicalScale()
    {
        double w = Math.Max(1, ActualWidth);
        double h = Math.Max(1, ActualHeight);
        return (_monitor.PhysicalBounds.Width / w, _monitor.PhysicalBounds.Height / h);
    }

    private WpfPoint PhysicalPointToLocalDip(DrawingPoint physical)
    {
        var (sx, sy) = GetDipToPhysicalScale();
        return new WpfPoint(
            (physical.X - _monitor.PhysicalBounds.Left) / sx,
            (physical.Y - _monitor.PhysicalBounds.Top) / sy);
    }

    private DrawingPoint GetPhysicalCursorPosition(WpfPoint fallbackLocalDip)
    {
        if (NativeMethods.GetCursorPos(out var pt))
            return new DrawingPoint(pt.X, pt.Y);

        var (sx, sy) = GetDipToPhysicalScale();
        return new DrawingPoint(
            _monitor.PhysicalBounds.Left + (int)Math.Round(fallbackLocalDip.X * sx),
            _monitor.PhysicalBounds.Top + (int)Math.Round(fallbackLocalDip.Y * sy));
    }

    private WpfRect PhysicalRectToLocalDipRect(DrawingRect physical)
    {
        var (sx, sy) = GetDipToPhysicalScale();
        double left = (physical.Left - _monitor.PhysicalBounds.Left) / sx;
        double top = (physical.Top - _monitor.PhysicalBounds.Top) / sy;
        double width = physical.Width / sx;
        double height = physical.Height / sy;
        return new WpfRect(left, top, Math.Max(0, width), Math.Max(0, height));
    }

    private static bool IsDescendantOf(DependencyObject? source, DependencyObject ancestor)
    {
        while (source != null)
        {
            if (ReferenceEquals(source, ancestor)) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private bool IsToolbarHit(DependencyObject? source)
    {
        if (source == null) return false;
        return IsDescendantOf(source, DrawingToolbar)
            || IsDescendantOf(source, ActionToolbar)
            || IsDescendantOf(source, ColorPalettePopup)
            || IsDescendantOf(source, InlineTextBox);
    }

    private int HitTestResizeHandle(WpfPoint localDip)
    {
        if (!_session.IsEditingSelection || _session.SelectionPhysicalRect.IsEmpty)
            return -1;

        var intersected = DrawingRect.Intersect(_monitor.PhysicalBounds, _session.SelectionPhysicalRect);
        if (intersected.IsEmpty) return -1;

        var r = PhysicalRectToLocalDipRect(_session.SelectionPhysicalRect);
        double midX = r.Left + r.Width / 2.0;
        double midY = r.Top + r.Height / 2.0;

        WpfPoint[] handles =
        [
            new(r.Left, r.Top),     // 0: TL
            new(midX, r.Top),       // 1: T
            new(r.Right, r.Top),    // 2: TR
            new(r.Left, midY),      // 3: L
            new(r.Right, midY),     // 4: R
            new(r.Left, r.Bottom),  // 5: BL
            new(midX, r.Bottom),    // 6: B
            new(r.Right, r.Bottom)  // 7: BR
        ];

        const double tol = 8.5;
        for (int i = 0; i < handles.Length; i++)
        {
            if (Math.Abs(localDip.X - handles[i].X) <= tol && Math.Abs(localDip.Y - handles[i].Y) <= tol)
                return i;
        }
        return -1;
    }

    private static System.Windows.Input.Cursor CursorForResizeHandle(int handleIdx) => handleIdx switch
    {
        0 or 7 => System.Windows.Input.Cursors.SizeNWSE,
        2 or 5 => System.Windows.Input.Cursors.SizeNESW,
        1 or 6 => System.Windows.Input.Cursors.SizeNS,
        3 or 4 => System.Windows.Input.Cursors.SizeWE,
        _ => System.Windows.Input.Cursors.Arrow
    };

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsToolbarHit(e.OriginalSource as DependencyObject))
            return;

        if (_isEditingInlineText)
        {
            CommitInlineTextIfOpen();
            return;
        }

        var localDip = e.GetPosition(RootGrid);
        var physPt = GetPhysicalCursorPosition(localDip);

        if (_session.Mode == OverlaySelectionMode.Window)
        {
            _session.ConfirmHoveredWindow();
            return;
        }

        if (_session.IsEditingSelection)
        {
            // 1. Comprobar si agarró alguno de los 8 manejadores de redimensión
            int handleIdx = HitTestResizeHandle(localDip);
            if (handleIdx >= 0)
            {
                _session.StartResizingSelection(handleIdx, physPt);
                Mouse.Capture(this);
                return;
            }

            bool insideSelection = _session.SelectionPhysicalRect.Contains(physPt.X, physPt.Y);

            // 2. Si hay una herramienta de dibujo activa y hace clic dentro de la selección -> dibujar
            if (insideSelection && _session.ActiveTool != null)
            {
                _session.StartDrawingAnnotation(physPt);
                if (_session.Interaction == OverlayInteractionKind.DrawingAnnotation)
                    Mouse.Capture(this);
                return;
            }

            // 3. Sin herramienta activa dentro de la selección -> mover el recuadro
            if (insideSelection)
            {
                _session.StartMovingSelection(physPt);
                Mouse.Capture(this);
                return;
            }

            // 4. Clic fuera de la selección -> iniciar nueva selección
            _session.StartNewSelection(physPt);
            Mouse.Capture(this);
            return;
        }

        _session.StartNewSelection(physPt);
        Mouse.Capture(this);
    }

    private void Window_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var localDip = e.GetPosition(RootGrid);
        var physPt = GetPhysicalCursorPosition(localDip);

        switch (_session.Interaction)
        {
            case OverlayInteractionKind.Selecting:
                _session.UpdateSelectionDrag(physPt);
                return;

            case OverlayInteractionKind.MovingSelection:
                _session.UpdateMovingSelection(physPt);
                return;

            case OverlayInteractionKind.ResizingSelection:
                _session.UpdateResizingSelection(physPt);
                return;

            case OverlayInteractionKind.DrawingAnnotation:
                _session.UpdateDrawingAnnotation(physPt);
                return;
        }

        if (_session.IsEditingSelection)
        {
            if (IsToolbarHit(e.OriginalSource as DependencyObject))
            {
                Cursor = System.Windows.Input.Cursors.Arrow;
                return;
            }

            int handleIdx = HitTestResizeHandle(localDip);
            if (handleIdx >= 0)
            {
                Cursor = CursorForResizeHandle(handleIdx);
            }
            else if (_session.SelectionPhysicalRect.Contains(physPt.X, physPt.Y))
            {
                Cursor = _session.ActiveTool switch
                {
                    null => System.Windows.Input.Cursors.SizeAll,
                    EditorTool.Text or EditorTool.Callout => System.Windows.Input.Cursors.IBeam,
                    _ => System.Windows.Input.Cursors.Cross
                };
            }
            else
            {
                Cursor = System.Windows.Input.Cursors.Cross;
            }
            return;
        }

        Cursor = System.Windows.Input.Cursors.Cross;
        _session.UpdateHover(this, physPt);
    }

    private void Window_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_session.Interaction == OverlayInteractionKind.None) return;

        var physPt = GetPhysicalCursorPosition(e.GetPosition(RootGrid));
        _session.FinishCurrentInteraction(physPt);
        if (Mouse.Captured == this)
            Mouse.Capture(null);
    }

    private void Window_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_session.Interaction != OverlayInteractionKind.None)
        {
            _session.CancelCurrentInteraction();
        }
    }

    private void Window_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isEditingInlineText)
        {
            CancelInlineText();
            return;
        }
        _session.Cancel();
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_session.IsEditingSelection) return;
        e.Handled = true;
        _session.AdjustThickness(e.Delta > 0 ? 1 : -1);
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_isEditingInlineText)
            return;

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (ColorPalettePopup.Visibility == Visibility.Visible)
            {
                ColorPalettePopup.Visibility = Visibility.Collapsed;
                return;
            }
            _session.Cancel();
            return;
        }

        if (!_session.IsEditingSelection) return;

        if (ctrl && e.Key == Key.C)
        {
            e.Handled = true;
            _session.CompleteWithAction(OverlayResultAction.CopyToClipboard);
            return;
        }

        if (ctrl && shift && e.Key == Key.S)
        {
            e.Handled = true;
            _session.CompleteWithAction(OverlayResultAction.SaveQuick);
            return;
        }

        if (ctrl && e.Key == Key.S)
        {
            e.Handled = true;
            _session.CompleteWithAction(OverlayResultAction.SaveAs);
            return;
        }

        if (ctrl && e.Key == Key.Z)
        {
            e.Handled = true;
            _session.Undo();
            return;
        }

        if (!ctrl && e.Key == Key.E)
        {
            e.Handled = true;
            _session.CompleteWithAction(OverlayResultAction.OpenEditor);
            return;
        }

        if (!ctrl && e.Key == Key.Enter)
        {
            e.Handled = true;
            _session.CompleteWithAction(OverlayResultAction.CopyToClipboard);
            return;
        }

        if (!ctrl)
        {
            switch (e.Key)
            {
                case Key.N: _session.ToggleTool(EditorTool.StepNumber); e.Handled = true; break;
                case Key.A: _session.ToggleTool(EditorTool.Arrow); e.Handled = true; break;
                case Key.L: _session.ToggleTool(EditorTool.Line); e.Handled = true; break;
                case Key.R: _session.ToggleTool(EditorTool.Rectangle); e.Handled = true; break;
                case Key.T: _session.ToggleTool(EditorTool.Text); e.Handled = true; break;
                case Key.C: _session.ToggleTool(EditorTool.Callout); e.Handled = true; break;
                case Key.H: _session.ToggleTool(EditorTool.Highlighter); e.Handled = true; break;
                case Key.S: _session.ToggleTool(EditorTool.Spotlight); e.Handled = true; break;
                case Key.B: _session.ToggleTool(EditorTool.Blur); e.Handled = true; break;
                case Key.P: _session.ToggleTool(EditorTool.Pixelate); e.Handled = true; break;
            }
        }
    }

    // --- Eventos de barras flotantes estilo Lightshot ---

    private void InlineTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.Tag is string tag && Enum.TryParse<EditorTool>(tag, out var tool))
        {
            _session.ToggleTool(tool);
        }
    }

    private void ColorPickerBtn_Click(object sender, RoutedEventArgs e)
    {
        if (ColorPalettePopup.Visibility == Visibility.Visible)
        {
            ColorPalettePopup.Visibility = Visibility.Collapsed;
            return;
        }

        double barLeft = Canvas.GetLeft(DrawingToolbar);
        double barTop = Canvas.GetTop(DrawingToolbar);
        if (double.IsNaN(barLeft)) barLeft = 10;
        if (double.IsNaN(barTop)) barTop = 10;

        const double popupW = 110;
        const double popupH = 62;
        double left = barLeft - popupW - 6;
        if (left < 6) left = barLeft + DrawingToolbar.ActualWidth + 6;
        double top = Math.Clamp(barTop + 170, 6, Math.Max(6, ActualHeight - popupH - 6));

        Canvas.SetLeft(ColorPalettePopup, left);
        Canvas.SetTop(ColorPalettePopup, top);
        ColorPalettePopup.Visibility = Visibility.Visible;
    }

    private void ColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string hex)
        {
            var color = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            _session.SetActiveColor(color);
        }
    }

    private void FillToggleBtn_Click(object sender, RoutedEventArgs e) => _session.ToggleFill();
    private void ResetStepsBtn_Click(object sender, RoutedEventArgs e) => _session.ResetStepCounter();
    private void UndoBtn_Click(object sender, RoutedEventArgs e) => _session.Undo();
    private void ActionCopy_Click(object sender, RoutedEventArgs e) => _session.CompleteWithAction(OverlayResultAction.CopyToClipboard);
    private void ActionSaveAs_Click(object sender, RoutedEventArgs e) => _session.CompleteWithAction(OverlayResultAction.SaveAs);
    private void ActionSaveQuick_Click(object sender, RoutedEventArgs e) => _session.CompleteWithAction(OverlayResultAction.SaveQuick);
    private void ActionReadAloud_Click(object sender, RoutedEventArgs e) => _session.CompleteWithAction(OverlayResultAction.ReadAloud);
    private void ActionOpenEditor_Click(object sender, RoutedEventArgs e) => _session.CompleteWithAction(OverlayResultAction.OpenEditor);
    private void ActionCancel_Click(object sender, RoutedEventArgs e) => _session.Cancel();

    // --- Texto en vivo sobre el lienzo ---

    internal void BeginInlineTextInput(DrawingPoint physicalClick, WpfPoint relPos, EditorTool kind)
    {
        _isEditingInlineText = true;
        _inlineTextRelPos = relPos;
        _inlineTextKind = kind;

        var dipPos = PhysicalPointToLocalDip(physicalClick);
        var (sx, _) = GetDipToPhysicalScale();
        InlineTextBox.Text = string.Empty;
        if (kind == EditorTool.Callout)
        {
            InlineTextBox.Background = new SolidColorBrush(WpfColor.FromArgb(242, 255, 251, 235));
            InlineTextBox.Foreground = new SolidColorBrush(WpfColor.FromRgb(17, 24, 39));
            InlineTextBox.CaretBrush = System.Windows.Media.Brushes.Black;
            InlineTextBox.BorderBrush = new SolidColorBrush(_session.ActiveColor);
        }
        else
        {
            InlineTextBox.Background = new SolidColorBrush(WpfColor.FromArgb(215, 17, 24, 39));
            InlineTextBox.Foreground = new SolidColorBrush(_session.HasFill ? WpfColor.FromRgb(255, 255, 255) : _session.ActiveColor);
            InlineTextBox.CaretBrush = System.Windows.Media.Brushes.White;
            InlineTextBox.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(34, 197, 94));
        }
        InlineTextBox.FontSize = Math.Max(11, _session.FontSize / Math.Max(0.5, sx));

        Canvas.SetLeft(InlineTextBox, Math.Clamp(dipPos.X, 4, Math.Max(4, ActualWidth - 160)));
        Canvas.SetTop(InlineTextBox, Math.Clamp(dipPos.Y - 4, 4, Math.Max(4, ActualHeight - 44)));
        InlineTextBox.Visibility = Visibility.Visible;
        InlineTextBox.Focus();
    }

    private void InlineTextBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitInlineTextIfOpen();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelInlineText();
        }
    }

    internal void CommitInlineTextIfOpen()
    {
        if (!_isEditingInlineText) return;
        _isEditingInlineText = false;
        string text = InlineTextBox.Text;
        InlineTextBox.Visibility = Visibility.Collapsed;
        InlineTextBox.Text = string.Empty;

        if (!string.IsNullOrWhiteSpace(text))
        {
            _session.AddTextAnnotation(_inlineTextRelPos, text, _inlineTextKind);
        }
    }

    private void CancelInlineText()
    {
        _isEditingInlineText = false;
        InlineTextBox.Visibility = Visibility.Collapsed;
        InlineTextBox.Text = string.Empty;
    }

    // --- Visuales del overlay ---

    internal void SetEditingBanner(double strokeThickness, double fontSize)
    {
        BannerText.Text = $"Ctrl+C Copiar · Ctrl+S Guardar · Ctrl+Z Deshacer · Rueda: grosor ({(int)strokeThickness}px) · Esc Cancelar";
    }

    internal void HideColorPopup()
    {
        ColorPalettePopup.Visibility = Visibility.Collapsed;
    }

    internal void HideToolbarsOnly()
    {
        DrawingToolbar.Visibility = Visibility.Collapsed;
        ActionToolbar.Visibility = Visibility.Collapsed;
        ColorPalettePopup.Visibility = Visibility.Collapsed;
    }

    internal void HideInlineEditingChrome()
    {
        HideToolbarsOnly();
        CancelInlineText();
        ResizeHandlesCanvas.Visibility = Visibility.Collapsed;
        ResizeHandlesCanvas.Children.Clear();
        InlineAnnotationsImage.Visibility = Visibility.Collapsed;
        InlineAnnotationsImage.Source = null;
    }

    internal void SyncToolbarUi(EditorTool? activeTool, WpfColor activeColor, bool hasFill, bool canUndo)
    {
        ToolFreehandBtn.IsChecked = activeTool == EditorTool.Freehand;
        ToolStepBtn.IsChecked = activeTool == EditorTool.StepNumber;
        ToolArrowBtn.IsChecked = activeTool == EditorTool.Arrow;
        ToolLineBtn.IsChecked = activeTool == EditorTool.Line;
        ToolRectBtn.IsChecked = activeTool == EditorTool.Rectangle;
        ToolEllipseBtn.IsChecked = activeTool == EditorTool.Ellipse;
        ToolTextBtn.IsChecked = activeTool == EditorTool.Text;
        ToolCalloutBtn.IsChecked = activeTool == EditorTool.Callout;
        ToolMarkerBtn.IsChecked = activeTool == EditorTool.Highlighter;
        ToolSpotlightBtn.IsChecked = activeTool == EditorTool.Spotlight;
        ToolBlurBtn.IsChecked = activeTool == EditorTool.Blur;
        ToolPixelateBtn.IsChecked = activeTool == EditorTool.Pixelate;

        FillToggleBtn.IsChecked = hasFill;
        ActiveColorDot.Background = new SolidColorBrush(activeColor);
        UndoBtn.IsEnabled = canUndo;
    }

    internal void ShowAndPositionToolbars(DrawingRect selectionPhysical)
    {
        DrawingToolbar.Visibility = Visibility.Visible;
        ActionToolbar.Visibility = Visibility.Visible;

        DrawingToolbar.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        ActionToolbar.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));

        double drawW = DrawingToolbar.DesiredSize.Width > 0 ? DrawingToolbar.DesiredSize.Width : 76;
        double drawH = DrawingToolbar.DesiredSize.Height > 0 ? DrawingToolbar.DesiredSize.Height : 275;
        double actW = ActionToolbar.DesiredSize.Width > 0 ? ActionToolbar.DesiredSize.Width : 340;
        double actH = ActionToolbar.DesiredSize.Height > 0 ? ActionToolbar.DesiredSize.Height : 38;

        var selDip = PhysicalRectToLocalDipRect(selectionPhysical);
        const double gap = 8;
        const double margin = 6;

        // Barra horizontal de acciones: debajo de la selección (alineada a la derecha), o arriba si no cabe
        double actLeft = selDip.Right - actW;
        double actTop = selDip.Bottom + gap;
        if (actTop + actH > ActualHeight - margin)
        {
            actTop = selDip.Top - actH - gap;
            if (actTop < margin)
                actTop = Math.Max(margin, selDip.Bottom - actH - gap);
        }
        actLeft = Math.Clamp(actLeft, margin, Math.Max(margin, ActualWidth - actW - margin));
        actTop = Math.Clamp(actTop, margin, Math.Max(margin, ActualHeight - actH - margin));

        Canvas.SetLeft(ActionToolbar, actLeft);
        Canvas.SetTop(ActionToolbar, actTop);

        // Barra vertical de dibujo: a la derecha de la selección (alineada abajo), o a la izquierda si no cabe
        double drawLeft = selDip.Right + gap;
        if (drawLeft + drawW > ActualWidth - margin)
        {
            drawLeft = selDip.Left - drawW - gap;
            if (drawLeft < margin)
                drawLeft = Math.Max(margin, selDip.Right - drawW - gap);
        }
        double drawTop = selDip.Bottom - drawH;
        drawLeft = Math.Clamp(drawLeft, margin, Math.Max(margin, ActualWidth - drawW - margin));
        drawTop = Math.Clamp(drawTop, margin, Math.Max(margin, ActualHeight - drawH - margin));

        Canvas.SetLeft(DrawingToolbar, drawLeft);
        Canvas.SetTop(DrawingToolbar, drawTop);
    }

    internal void RenderInlineAnnotations(
        DrawingRect selectionPhysical,
        IReadOnlyList<AnnotationItem> annotations,
        AnnotationItem? draft)
    {
        if ((annotations.Count == 0 && draft == null) || selectionPhysical.IsEmpty)
        {
            InlineAnnotationsImage.Visibility = Visibility.Collapsed;
            InlineAnnotationsImage.Source = null;
            return;
        }

        var intersected = DrawingRect.Intersect(_monitor.PhysicalBounds, selectionPhysical);
        if (intersected.IsEmpty || intersected.Width < 1 || intersected.Height < 1)
        {
            InlineAnnotationsImage.Visibility = Visibility.Collapsed;
            InlineAnnotationsImage.Source = null;
            return;
        }

        var dipRect = PhysicalRectToLocalDipRect(intersected);

        var dg = new DrawingGroup();
        using (var dc = dg.Open())
        {
            // Asegurar que las dimensiones naturales del DrawingImage coincidan 1:1 con el recorte físico
            dc.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new WpfRect(0, 0, intersected.Width, intersected.Height));
            dc.PushClip(new RectangleGeometry(new WpfRect(0, 0, intersected.Width, intersected.Height)));
            dc.PushTransform(new TranslateTransform(-(intersected.Left - selectionPhysical.Left), -(intersected.Top - selectionPhysical.Top)));

            // 0. Filtros de privacidad (Blur / Pixelate) en vivo sobre el área afectada
            foreach (var item in annotations)
            {
                if (item.Kind is EditorTool.Blur or EditorTool.Pixelate)
                {
                    DrawPrivacyPatch(dc, selectionPhysical, item);
                }
            }
            if (draft != null && draft.Kind is EditorTool.Blur or EditorTool.Pixelate)
            {
                var previewPen = new System.Windows.Media.Pen(new SolidColorBrush(WpfColor.FromRgb(56, 189, 248)), 1.5)
                {
                    DashStyle = DashStyles.Dash
                };
                dc.DrawRectangle(new SolidColorBrush(WpfColor.FromArgb(95, 15, 23, 42)), previewPen, draft.Bounds);
            }

            // 1. Resaltadores
            foreach (var item in annotations)
            {
                if (item.Kind == EditorTool.Highlighter)
                    AnnotationRenderer.DrawAnnotation(dc, item);
            }
            if (draft != null && draft.Kind == EditorTool.Highlighter)
            {
                AnnotationRenderer.DrawAnnotation(dc, draft);
            }

            // 2. Efecto Foco (Spotlight)
            var spotlights = new List<AnnotationItem>();
            foreach (var item in annotations)
            {
                if (item.Kind == EditorTool.Spotlight)
                    spotlights.Add(item);
            }
            if (draft != null && draft.Kind == EditorTool.Spotlight)
            {
                spotlights.Add(draft);
            }
            if (spotlights.Count > 0)
            {
                AnnotationRenderer.DrawSpotlights(dc, selectionPhysical.Width, selectionPhysical.Height, spotlights);
            }

            // 3. Resto de anotaciones vectoriales
            foreach (var item in annotations)
            {
                if (item.Kind is EditorTool.Blur or EditorTool.Pixelate or EditorTool.Highlighter or EditorTool.Spotlight)
                    continue;
                AnnotationRenderer.DrawAnnotation(dc, item);
            }
            if (draft != null && draft.Kind is not (EditorTool.Blur or EditorTool.Pixelate or EditorTool.Highlighter or EditorTool.Spotlight))
            {
                AnnotationRenderer.DrawAnnotation(dc, draft);
            }

            dc.Pop();
            dc.Pop();
        }
        dg.Freeze();

        InlineAnnotationsImage.Source = new DrawingImage(dg);
        Canvas.SetLeft(InlineAnnotationsImage, dipRect.Left);
        Canvas.SetTop(InlineAnnotationsImage, dipRect.Top);
        InlineAnnotationsImage.Width = dipRect.Width;
        InlineAnnotationsImage.Height = dipRect.Height;
        InlineAnnotationsImage.Visibility = Visibility.Visible;
    }

    private void DrawPrivacyPatch(DrawingContext dc, DrawingRect selectionPhysical, AnnotationItem item)
    {
        var b = item.Bounds;
        int relX = (int)Math.Round(b.X);
        int relY = (int)Math.Round(b.Y);
        int w = Math.Max(1, (int)Math.Round(b.Width));
        int h = Math.Max(1, (int)Math.Round(b.Height));

        var srcRect = new DrawingRect(
            selectionPhysical.Left - _virtualBounds.Left + relX,
            selectionPhysical.Top - _virtualBounds.Top + relY,
            w,
            h);

        var clipped = DrawingRect.Intersect(new DrawingRect(0, 0, _frozenScreen.Width, _frozenScreen.Height), srcRect);
        if (clipped.Width < 2 || clipped.Height < 2) return;

        var cacheKey = (item.Id, clipped);
        if (!_privacyPatchCache.TryGetValue(cacheKey, out var bmpSource))
        {
            using var patch = new Bitmap(clipped.Width, clipped.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(patch))
            {
                g.DrawImage(_frozenScreen, new DrawingRect(0, 0, clipped.Width, clipped.Height), clipped, GraphicsUnit.Pixel);
            }

            using var filtered = item.Kind == EditorTool.Blur
                ? PrivacyFilters.ApplyBoxBlur(patch, new DrawingRect(0, 0, patch.Width, patch.Height), item.BlurRadius, passes: 2)
                : PrivacyFilters.ApplyPixelate(patch, new DrawingRect(0, 0, patch.Width, patch.Height), item.PixelBlockSize);

            bmpSource = ScreenCaptureService.ToBitmapSource(filtered);
            _privacyPatchCache[cacheKey] = bmpSource;
        }

        double drawX = clipped.Left - (selectionPhysical.Left - _virtualBounds.Left);
        double drawY = clipped.Top - (selectionPhysical.Top - _virtualBounds.Top);
        dc.DrawImage(bmpSource, new WpfRect(drawX, drawY, clipped.Width, clipped.Height));
    }

    internal void UpdateCrosshairAtPhysicalPoint(DrawingPoint physicalCursor)
    {
        var pos = PhysicalPointToLocalDip(physicalCursor);
        CrosshairH.Visibility = Visibility.Visible;
        CrosshairV.Visibility = Visibility.Visible;

        CrosshairH.X1 = 0;
        CrosshairH.X2 = ActualWidth;
        CrosshairH.Y1 = pos.Y;
        CrosshairH.Y2 = pos.Y;

        CrosshairV.Y1 = 0;
        CrosshairV.Y2 = ActualHeight;
        CrosshairV.X1 = pos.X;
        CrosshairV.X2 = pos.X;
    }

    internal void HideCrosshair()
    {
        CrosshairH.Visibility = Visibility.Collapsed;
        CrosshairV.Visibility = Visibility.Collapsed;
    }

    internal void RenderGlobalSelection(DrawingRect globalPhysicalRect, string label, bool showBadge, bool showResizeHandles)
    {
        var intersected = DrawingRect.Intersect(_monitor.PhysicalBounds, globalPhysicalRect);
        if (intersected.IsEmpty || intersected.Width < 1 || intersected.Height < 1)
        {
            ClearSelectionVisual();
            return;
        }

        var dipRect = PhysicalRectToLocalDipRect(intersected);

        SelectionRect.Visibility = Visibility.Visible;
        Canvas.SetLeft(SelectionRect, dipRect.Left);
        Canvas.SetTop(SelectionRect, dipRect.Top);
        SelectionRect.Width = Math.Max(1, dipRect.Width);
        SelectionRect.Height = Math.Max(1, dipRect.Height);

        if (showResizeHandles)
        {
            DrawResizeHandles(PhysicalRectToLocalDipRect(globalPhysicalRect));
        }
        else
        {
            ResizeHandlesCanvas.Visibility = Visibility.Collapsed;
            ResizeHandlesCanvas.Children.Clear();
        }

        if (showBadge)
        {
            SizeBadge.Visibility = Visibility.Visible;
            SizeBadgeText.Text = label;

            double badgeTop = dipRect.Top - 28;
            if (badgeTop < 8) badgeTop = dipRect.Top + 6;
            double badgeLeft = Math.Clamp(dipRect.Left, 8, Math.Max(8, ActualWidth - 180));
            Canvas.SetLeft(SizeBadge, badgeLeft);
            Canvas.SetTop(SizeBadge, badgeTop);
        }
        else
        {
            SizeBadge.Visibility = Visibility.Collapsed;
        }

        UpdateDimOverlay(dipRect);
    }

    private void DrawResizeHandles(WpfRect r)
    {
        ResizeHandlesCanvas.Children.Clear();
        ResizeHandlesCanvas.Visibility = Visibility.Visible;

        double midX = r.Left + r.Width / 2.0;
        double midY = r.Top + r.Height / 2.0;

        WpfPoint[] pts =
        [
            new(r.Left, r.Top),
            new(midX, r.Top),
            new(r.Right, r.Top),
            new(r.Left, midY),
            new(r.Right, midY),
            new(r.Left, r.Bottom),
            new(midX, r.Bottom),
            new(r.Right, r.Bottom)
        ];

        const double size = 8;
        foreach (var pt in pts)
        {
            if (pt.X < -size || pt.Y < -size || pt.X > ActualWidth + size || pt.Y > ActualHeight + size)
                continue;

            var rect = new WpfRectangle
            {
                Width = size,
                Height = size,
                Fill = System.Windows.Media.Brushes.White,
                Stroke = new SolidColorBrush(WpfColor.FromRgb(34, 197, 94)),
                StrokeThickness = 1.4
            };
            Canvas.SetLeft(rect, pt.X - size / 2.0);
            Canvas.SetTop(rect, pt.Y - size / 2.0);
            ResizeHandlesCanvas.Children.Add(rect);
        }
    }

    internal void ClearSelectionVisual()
    {
        SelectionRect.Visibility = Visibility.Collapsed;
        SizeBadge.Visibility = Visibility.Collapsed;
        ResizeHandlesCanvas.Visibility = Visibility.Collapsed;
        ResizeHandlesCanvas.Children.Clear();
        UpdateDimOverlay(WpfRect.Empty);
    }

    private void UpdateDimOverlay(WpfRect hole)
    {
        var full = new RectangleGeometry(new WpfRect(0, 0, Math.Max(1, ActualWidth), Math.Max(1, ActualHeight)));
        if (hole.IsEmpty || hole.Width < 1 || hole.Height < 1)
        {
            DimOverlayPath.Data = full;
            return;
        }

        var holeGeom = new RectangleGeometry(hole);
        DimOverlayPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, full, holeGeom);
    }

    internal void HideMagnifier()
    {
        MagnifierPanel.Visibility = Visibility.Collapsed;
    }

    internal void UpdateMagnifierAtPhysicalPoint(DrawingPoint physicalCursor)
    {
        var cursorDip = PhysicalPointToLocalDip(physicalCursor);
        int cx = Math.Clamp(physicalCursor.X - _virtualBounds.Left, 0, _frozenScreen.Width - 1);
        int cy = Math.Clamp(physicalCursor.Y - _virtualBounds.Top, 0, _frozenScreen.Height - 1);

        const int half = 9; // 19x19 píxeles
        const int size = half * 2 + 1;

        using var patch = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(patch))
        {
            g.Clear(DrawingColor.Black);
            int srcX = Math.Max(0, cx - half);
            int srcY = Math.Max(0, cy - half);
            int srcRight = Math.Min(_frozenScreen.Width, cx + half + 1);
            int srcBottom = Math.Min(_frozenScreen.Height, cy + half + 1);
            int dstX = srcX - (cx - half);
            int dstY = srcY - (cy - half);
            int w = srcRight - srcX;
            int h = srcBottom - srcY;
            if (w > 0 && h > 0)
            {
                g.DrawImage(_frozenScreen, new DrawingRect(dstX, dstY, w, h), new DrawingRect(srcX, srcY, w, h), GraphicsUnit.Pixel);
            }
        }

        MagnifierImage.Source = ScreenCaptureService.ToBitmapSource(patch);

        var pixelColor = _frozenScreen.GetPixel(cx, cy);
        ColorSwatch.Background = new SolidColorBrush(WpfColor.FromRgb(pixelColor.R, pixelColor.G, pixelColor.B));
        MagnifierInfoText.Text = $"#{pixelColor.R:X2}{pixelColor.G:X2}{pixelColor.B:X2} ({physicalCursor.X},{physicalCursor.Y})";

        MagnifierPanel.Visibility = Visibility.Visible;

        double panelW = 132;
        double panelH = 148;
        double left = cursorDip.X + 20;
        double top = cursorDip.Y + 20;
        if (left + panelW > ActualWidth - 10) left = cursorDip.X - panelW - 16;
        if (top + panelH > ActualHeight - 10) top = cursorDip.Y - panelH - 16;

        Canvas.SetLeft(MagnifierPanel, Math.Max(8, left));
        Canvas.SetTop(MagnifierPanel, Math.Max(8, top));
    }
}

using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;
using System.Windows.Media;
using GreenCap.App.Editor;
using GreenCap.App.Services;
using GreenCap.App.Windows;
using GreenCap.Core.Models;
using GreenCap.Core.Services;

namespace GreenCap.App;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private SettingsService _settingsService = null!;
    private StartupService _startupService = null!;
    private GlobalHotkeyService _hotkeyService = null!;
    private TrayIconService _trayService = null!;
    private AppSettings _settings = null!;

    private bool _isCapturing;
    private bool _isHandlingUnhandledException;
    private QuickPostCaptureWindow? _activeQuickWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Evita bloqueos del hilo UI de WPF (DirectX/D3D9 SyncFlush) cuando el editor queda abierto
        // tras suspensión de monitor, bloqueo de sesión, cambios de DPI o reinicio del driver de video.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            LogUnhandledException("DispatcherUnhandledException", args.Exception);

            if (_isHandlingUnhandledException)
                return;

            _isHandlingUnhandledException = true;
            try
            {
                _trayService?.ShowBalloon(
                    "Error inesperado en screenCap",
                    args.Exception.Message,
                    ToolTipIcon.Error,
                    4000);
            }
            catch
            {
                // Ignorar si la bandeja aún no está inicializada o falló
            }
            finally
            {
                _isHandlingUnhandledException = false;
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogUnhandledException("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        _singleInstanceMutex = new Mutex(true, @"Local\screenCap_SingleInstance_Mutex", out bool createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        _settingsService = new SettingsService();
        _startupService = new StartupService();
        _settings = _settingsService.Load();

        // Sincronizar registro de inicio con Windows si es la primera ejecución o está habilitado
        if (!File.Exists(_settingsService.SettingsPath))
        {
            _startupService.SetEnabled(_settings.StartWithWindows);
            _settingsService.Save(_settings);
        }
        else
        {
            _settings.StartWithWindows = _startupService.IsEnabled();
        }

        _trayService = new TrayIconService(_settings);
        _trayService.CaptureRegionRequested += (_, _) => Dispatcher.BeginInvoke(async () => await StartRegionCaptureAsync(OverlaySelectionMode.Region));
        _trayService.CaptureScrollRequested += (_, _) => Dispatcher.BeginInvoke(async () => await StartScrollCaptureAsync());
        _trayService.CaptureWindowRequested += (_, _) => Dispatcher.BeginInvoke(async () => await StartRegionCaptureAsync(OverlaySelectionMode.Window));
        _trayService.CaptureFullScreenRequested += (_, _) => Dispatcher.BeginInvoke(async () => await CaptureFullScreenAsync());
        _trayService.ReadAloudRequested += (_, _) => Dispatcher.BeginInvoke(async () => await StartReadAloudCaptureAsync());
        _trayService.OpenFolderRequested += (_, _) => Dispatcher.BeginInvoke(OpenCapturesFolder);
        _trayService.OpenSettingsRequested += (_, _) => Dispatcher.BeginInvoke(OpenSettings);
        _trayService.ExitRequested += (_, _) => Dispatcher.BeginInvoke(() => Shutdown());

        if (!_settings.RegionHotkeyMigratedToPrintScreen)
        {
            if (_settings.RegionHotkeyModifiers == 0x0002 && _settings.RegionHotkeyKey == 0x2C)
            {
                _settings.RegionHotkeyModifiers = 0; // Cambiar a solo Impr Pant
            }
            _settings.RegionHotkeyMigratedToPrintScreen = true;
            _settingsService.Save(_settings);
            _trayService.UpdateShortcutLabels(_settings);
        }

        if (_settings.ReadAloudHotkeyKey == 0)
        {
            _settings.ReadAloudHotkeyModifiers = 0x0002 | 0x0004; // Ctrl + Shift
            _settings.ReadAloudHotkeyKey = 0x52;                  // R
            _trayService.UpdateShortcutLabels(_settings);
        }

        _hotkeyService = new GlobalHotkeyService();
        _hotkeyService.HotkeyPressed += (_, action) => Dispatcher.BeginInvoke(() => OnHotkeyPressed(action));
        var (rOk, sOk, wOk, raOk) = _hotkeyService.RegisterAll(_settings);

        bool silentBoot = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
        if (!silentBoot && _settings.ShowNotifications)
        {
            var regionKey = GlobalHotkeyService.FormatHotkey(_settings.RegionHotkeyModifiers, _settings.RegionHotkeyKey);
            var scrollKey = GlobalHotkeyService.FormatHotkey(_settings.ScrollHotkeyModifiers, _settings.ScrollHotkeyKey);
            var readKey = GlobalHotkeyService.FormatHotkey(_settings.ReadAloudHotkeyModifiers, _settings.ReadAloudHotkeyKey);
            string msg = $"Listo en la bandeja del sistema.\nÁrea: {regionKey} · Scroll: {scrollKey}\nLeer voz alta: {readKey}";
            if (!rOk || !sOk || !wOk || !raOk)
                msg += "\n(Algunos atajos ya estaban en uso por otra app; ajústalos en Configuración).";

            _trayService.ShowBalloon("screenCap activo", msg, ToolTipIcon.Info, 3000);
        }
    }

    private async void OnHotkeyPressed(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.CaptureRegion:
                await StartRegionCaptureAsync(OverlaySelectionMode.Region);
                break;
            case HotkeyAction.CaptureScroll:
                await StartScrollCaptureAsync();
                break;
            case HotkeyAction.CaptureWindow:
                await StartRegionCaptureAsync(OverlaySelectionMode.Window);
                break;
            case HotkeyAction.ReadAloud:
                await StartReadAloudCaptureAsync();
                break;
        }
    }

    private void CloseActiveQuickWindowIfAny()
    {
        if (_activeQuickWindow != null)
        {
            try
            {
                _activeQuickWindow.Close();
            }
            catch { }
            _activeQuickWindow = null;
        }
    }

    private async Task StartRegionCaptureAsync(OverlaySelectionMode mode)
    {
        if (_isCapturing) return;
        CloseActiveQuickWindowIfAny();
        _isCapturing = true;

        Bitmap? captured = null;
        OverlaySelectionResult? selection = null;
        try
        {
            await Task.Delay(80); // Dejar cerrar menú contextual de bandeja si se invocó desde ahí
            var virtualBounds = ScreenCaptureService.GetVirtualScreenBounds();
            using var frozen = ScreenCaptureService.CaptureVirtualScreen();
            var windows = ScreenCaptureService.EnumerateVisibleWindows();

            selection = await SelectionOverlayWindow.SelectRegionAsync(frozen, virtualBounds, mode, windows);

            if (!selection.Confirmed || selection.PhysicalRect.IsEmpty)
                return;

            var sel = selection.PhysicalRect;
            // Recortar directamente del bitmap congelado (captura instantánea incluso de menús efímeros)
            var relativeRect = new Rectangle(
                sel.Left - virtualBounds.Left,
                sel.Top - virtualBounds.Top,
                sel.Width,
                sel.Height);

            var clipped = Rectangle.Intersect(new Rectangle(0, 0, frozen.Width, frozen.Height), relativeRect);
            if (clipped.Width < 2 || clipped.Height < 2) return;

            captured = new Bitmap(clipped.Width, clipped.Height);
            using (var g = Graphics.FromImage(captured))
            {
                g.DrawImage(frozen, new Rectangle(0, 0, clipped.Width, clipped.Height), clipped, GraphicsUnit.Pixel);
            }
        }
        finally
        {
            // Liberar _isCapturing antes de diálogos post-captura para que Impr Pant nunca quede bloqueado
            _isCapturing = false;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
        }

        if (captured == null || selection == null) return;
        using (captured)
        {
            if (selection.Action != OverlayResultAction.ConfirmSelection)
            {
                await HandleLightshotActionAsync(captured, selection.Action, selection.Annotations);
                return;
            }

            HandlePostCapture(captured, subtitle: mode == OverlaySelectionMode.Window ? "Ventana" : "Área");
        }
    }

    private async Task StartScrollCaptureAsync()
    {
        if (_isCapturing) return;
        CloseActiveQuickWindowIfAny();
        _isCapturing = true;

        GreenCap.Core.Stitching.StitchResult? result = null;
        try
        {
            await Task.Delay(80);
            var virtualBounds = ScreenCaptureService.GetVirtualScreenBounds();
            using var frozen = ScreenCaptureService.CaptureVirtualScreen();
            var windows = ScreenCaptureService.EnumerateVisibleWindows();

            var selection = await SelectionOverlayWindow.SelectRegionAsync(frozen, virtualBounds, OverlaySelectionMode.ScrollRegion, windows);

            if (!selection.Confirmed || selection.PhysicalRect.IsEmpty)
                return;

            result = await ScrollingCaptureService.CaptureAsync(selection.PhysicalRect, _settings);
        }
        catch (Exception ex)
        {
            _trayService.ShowBalloon("Error en captura con scroll", ex.Message, ToolTipIcon.Error, 3500);
        }
        finally
        {
            _isCapturing = false;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
        }

        if (result == null) return;
        using (result)
        {
            string subtitle = $"Scroll ({result.FrameCount} frames)";
            if (result.StickyHeaderHeight > 0 || result.StickyFooterHeight > 0)
                subtitle += " · Sticky limpio";

            string? notice = result.Warnings.Count > 0 ? string.Join(" | ", result.Warnings) : null;
            HandlePostCapture(result.Image, subtitle, notice);
        }
    }

    private async Task CaptureFullScreenAsync()
    {
        if (_isCapturing) return;
        CloseActiveQuickWindowIfAny();
        _isCapturing = true;

        Bitmap? full = null;
        try
        {
            await Task.Delay(120);
            full = ScreenCaptureService.CaptureVirtualScreen();
        }
        finally
        {
            _isCapturing = false;
        }

        if (full == null) return;
        using (full)
        {
            HandlePostCapture(full, subtitle: "Pantalla completa");
        }
    }

    private async Task StartReadAloudCaptureAsync()
    {
        if (_isCapturing) return;
        CloseActiveQuickWindowIfAny();
        _isCapturing = true;
        try
        {
            await Task.Delay(80);
            var virtualBounds = ScreenCaptureService.GetVirtualScreenBounds();
            using var frozen = ScreenCaptureService.CaptureVirtualScreen();
            var windows = ScreenCaptureService.EnumerateVisibleWindows();

            var selection = await SelectionOverlayWindow.SelectRegionAsync(frozen, virtualBounds, OverlaySelectionMode.ReadAloud, windows);

            if (!selection.Confirmed || selection.PhysicalRect.IsEmpty)
                return;

            var sel = selection.PhysicalRect;
            var relativeRect = new Rectangle(
                sel.Left - virtualBounds.Left,
                sel.Top - virtualBounds.Top,
                sel.Width,
                sel.Height);

            var clipped = Rectangle.Intersect(new Rectangle(0, 0, frozen.Width, frozen.Height), relativeRect);
            if (clipped.Width < 4 || clipped.Height < 4) return;

            using var cropped = new Bitmap(clipped.Width, clipped.Height);
            using (var g = Graphics.FromImage(cropped))
            {
                g.DrawImage(frozen, new Rectangle(0, 0, clipped.Width, clipped.Height), clipped, GraphicsUnit.Pixel);
            }

            string text = await OcrSpeechService.RecognizeTextAsync(cropped);

            var reader = new ReadAloudWindow(text);
            reader.Show();
            reader.Activate();
        }
        catch (Exception ex)
        {
            _trayService.ShowBalloon("Error en lectura en voz alta", ex.Message, ToolTipIcon.Error, 3500);
        }
        finally
        {
            _isCapturing = false;
        }
    }

    private void HandlePostCapture(Bitmap captured, string? subtitle = null, string? editorNotice = null)
    {
        switch (_settings.DefaultPostCaptureAction)
        {
            case PostCaptureAction.OpenEditor:
                OpenEditor(captured, editorNotice);
                break;

            case PostCaptureAction.CopyToClipboard:
                ScreenCaptureService.CopyToClipboard(captured);
                Notify("Copiado al portapapeles", $"{captured.Width} × {captured.Height} px");
                break;

            case PostCaptureAction.SaveQuick:
                var savedPath = SaveQuick(captured);
                Notify("Captura guardada", Path.GetFileName(savedPath));
                break;

            case PostCaptureAction.CopyAndSave:
                ScreenCaptureService.CopyToClipboard(captured);
                var pathBoth = SaveQuick(captured);
                Notify("Copiada y guardada", Path.GetFileName(pathBoth));
                break;

            default:
                CloseActiveQuickWindowIfAny();
                var quick = new QuickPostCaptureWindow(captured, subtitle);
                _activeQuickWindow = quick;
                try
                {
                    quick.ShowDialog();
                }
                finally
                {
                    if (ReferenceEquals(_activeQuickWindow, quick))
                        _activeQuickWindow = null;
                }
                switch (quick.Choice)
                {
                    case QuickMenuChoice.OpenEditor:
                        OpenEditor(captured, editorNotice);
                        break;
                    case QuickMenuChoice.CopyToClipboard:
                        ScreenCaptureService.CopyToClipboard(captured);
                        Notify("Copiado al portapapeles", $"{captured.Width} × {captured.Height} px");
                        break;
                    case QuickMenuChoice.SaveQuick:
                        var p = SaveQuick(captured);
                        Notify("Captura guardada", Path.GetFileName(p));
                        break;
                    case QuickMenuChoice.SaveAs:
                        SaveAs(captured);
                        break;
                }
                break;
        }
    }

    private async Task HandleLightshotActionAsync(
        Bitmap captured,
        OverlayResultAction action,
        List<AnnotationItem>? annotations)
    {
        bool hasAnnotations = annotations != null && annotations.Count > 0;

        switch (action)
        {
            case OverlayResultAction.CopyToClipboard:
                if (hasAnnotations)
                {
                    var flattened = AnnotationRenderer.RenderFlattened(captured, annotations!, addBorder: false, addDropShadow: false);
                    ScreenCaptureService.CopyToClipboard(flattened);
                }
                else
                {
                    ScreenCaptureService.CopyToClipboard(captured);
                }
                Notify("Copiado al portapapeles", $"{captured.Width} × {captured.Height} px");
                break;

            case OverlayResultAction.SaveQuick:
            {
                var path = _settingsService.BuildDefaultFilePath(_settings);
                if (hasAnnotations)
                {
                    var flattened = AnnotationRenderer.RenderFlattened(captured, annotations!, addBorder: false, addDropShadow: false);
                    ScreenCaptureService.SaveBitmapSource(flattened, path, _settings.ImageFormat, _settings.JpegQuality);
                }
                else
                {
                    ScreenCaptureService.SaveBitmap(captured, path, _settings.ImageFormat, _settings.JpegQuality);
                }
                Notify("Captura guardada", Path.GetFileName(path));
                break;
            }

            case OverlayResultAction.SaveAs:
                if (hasAnnotations)
                {
                    var flattened = AnnotationRenderer.RenderFlattened(captured, annotations!, addBorder: false, addDropShadow: false);
                    SaveAsBitmapSource(flattened);
                }
                else
                {
                    SaveAs(captured);
                }
                break;

            case OverlayResultAction.ReadAloud:
            {
                try
                {
                    string text = await OcrSpeechService.RecognizeTextAsync(captured);
                    var reader = new ReadAloudWindow(text);
                    reader.Show();
                    reader.Activate();
                }
                catch (Exception ex)
                {
                    _trayService.ShowBalloon("Error en lectura en voz alta", ex.Message, ToolTipIcon.Error, 3500);
                }
                break;
            }

            case OverlayResultAction.OpenEditor:
                OpenEditor(captured, notice: null, initialAnnotations: annotations);
                break;
        }
    }

    private void OpenEditor(Bitmap bitmap, string? notice = null, IEnumerable<AnnotationItem>? initialAnnotations = null)
    {
        var editor = new EditorWindow(bitmap, _settings, _settingsService, notice, initialAnnotations);
        editor.Show();
        editor.Activate();
    }

    private string SaveQuick(Bitmap bitmap)
    {
        var path = _settingsService.BuildDefaultFilePath(_settings);
        ScreenCaptureService.SaveBitmap(bitmap, path, _settings.ImageFormat, _settings.JpegQuality);
        return path;
    }

    private void SaveAs(Bitmap bitmap)
    {
        Directory.CreateDirectory(_settings.SaveDirectory);
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Guardar captura de screenCap",
            InitialDirectory = _settings.SaveDirectory,
            FileName = Path.GetFileName(_settingsService.BuildDefaultFilePath(_settings)),
            Filter = "PNG (*.png)|*.png|JPEG (*.jpg)|*.jpg|BMP (*.bmp)|*.bmp"
        };

        if (dlg.ShowDialog() == true)
        {
            var ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
            var fmt = ext switch
            {
                ".jpg" or ".jpeg" => SaveImageFormat.Jpg,
                ".bmp" => SaveImageFormat.Bmp,
                _ => SaveImageFormat.Png
            };
            ScreenCaptureService.SaveBitmap(bitmap, dlg.FileName, fmt, _settings.JpegQuality);
            Notify("Captura guardada", Path.GetFileName(dlg.FileName));
        }
    }

    private void SaveAsBitmapSource(System.Windows.Media.Imaging.BitmapSource source)
    {
        Directory.CreateDirectory(_settings.SaveDirectory);
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Guardar captura de screenCap",
            InitialDirectory = _settings.SaveDirectory,
            FileName = Path.GetFileName(_settingsService.BuildDefaultFilePath(_settings)),
            Filter = "PNG (*.png)|*.png|JPEG (*.jpg)|*.jpg|BMP (*.bmp)|*.bmp"
        };

        if (dlg.ShowDialog() == true)
        {
            var ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
            var fmt = ext switch
            {
                ".jpg" or ".jpeg" => SaveImageFormat.Jpg,
                ".bmp" => SaveImageFormat.Bmp,
                _ => SaveImageFormat.Png
            };
            ScreenCaptureService.SaveBitmapSource(source, dlg.FileName, fmt, _settings.JpegQuality);
            Notify("Captura guardada", Path.GetFileName(dlg.FileName));
        }
    }

    private void OpenCapturesFolder()
    {
        Directory.CreateDirectory(_settings.SaveDirectory);
        Process.Start(new ProcessStartInfo
        {
            FileName = _settings.SaveDirectory,
            UseShellExecute = true
        });
    }

    private void OpenSettings()
    {
        var win = new SettingsWindow(_settings);
        if (win.ShowDialog() == true)
        {
            _settings = win.ResultSettings;
            _settingsService.Save(_settings);
            _startupService.SetEnabled(_settings.StartWithWindows);
            _hotkeyService.RegisterAll(_settings);
            _trayService.UpdateShortcutLabels(_settings);
            Notify("Configuración guardada", "Los cambios se aplicaron correctamente.");
        }
    }

    private void Notify(string title, string message)
    {
        if (_settings.ShowNotifications)
            _trayService.ShowBalloon(title, message, ToolTipIcon.Info, 2200);
    }

    private static void LogUnhandledException(string source, Exception ex)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "screenCap");
            Directory.CreateDirectory(dir);
            var logPath = Path.Combine(dir, "error.log");
            var entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}: {ex}{Environment.NewLine}{new string('-', 60)}{Environment.NewLine}";
            File.AppendAllText(logPath, entry);
        }
        catch
        {
            // No bloquear si no se puede escribir el log
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CloseActiveQuickWindowIfAny();
        _hotkeyService?.Dispose();
        _trayService?.Dispose();
        if (_ownsMutex)
        {
            try
            {
                _singleInstanceMutex?.ReleaseMutex();
            }
            catch { }
            _ownsMutex = false;
        }
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}

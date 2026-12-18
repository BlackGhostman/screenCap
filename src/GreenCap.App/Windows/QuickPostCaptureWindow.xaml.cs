using System.Drawing;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using GreenCap.App.Native;
using GreenCap.App.Services;

namespace GreenCap.App.Windows;

public enum QuickMenuChoice
{
    Discard,
    OpenEditor,
    CopyToClipboard,
    SaveQuick,
    SaveAs
}

public partial class QuickPostCaptureWindow : Window
{
    public QuickMenuChoice Choice { get; private set; } = QuickMenuChoice.Discard;

    public QuickPostCaptureWindow(Bitmap captured, string? subtitle = null)
    {
        InitializeComponent();

        PreviewImage.Source = ScreenCaptureService.ToBitmapSource(captured);
        InfoText.Text = string.IsNullOrWhiteSpace(subtitle)
            ? $"{captured.Width} × {captured.Height} px"
            : $"{captured.Width} × {captured.Height} px · {subtitle}";

        Loaded += OnLoaded;
        Closed += (_, _) => PreviewImage.Source = null;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Posicionar en coordenadas físicas reales cerca del cursor (seguro en multimonitor con DPI mixto)
        NativeMethods.GetCursorPos(out var cursor);
        var workArea = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(cursor.X, cursor.Y)).WorkingArea;

        var hwnd = new WindowInteropHelper(this).Handle;
        var source = PresentationSource.FromVisual(this);
        double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

        int winW = Math.Max(200, (int)Math.Round(ActualWidth * dpiX));
        int winH = Math.Max(200, (int)Math.Round(ActualHeight * dpiY));

        int left = cursor.X + 12;
        int top = cursor.Y + 12;

        if (left + winW > workArea.Right - 8)
            left = workArea.Right - winW - 8;
        if (top + winH > workArea.Bottom - 8)
            top = workArea.Bottom - winH - 8;

        left = Math.Max(workArea.Left + 8, left);
        top = Math.Max(workArea.Top + 8, top);

        if (hwnd != IntPtr.Zero)
        {
            NativeMethods.SetWindowPos(
                hwnd,
                NativeMethods.HWND_TOPMOST,
                left,
                top,
                winW,
                winH,
                NativeMethods.SWP_SHOWWINDOW);
        }

        Activate();
        Focus();
    }

    private void OpenEditor_Click(object sender, RoutedEventArgs e) => Finish(QuickMenuChoice.OpenEditor);
    private void Copy_Click(object sender, RoutedEventArgs e) => Finish(QuickMenuChoice.CopyToClipboard);
    private void SaveQuick_Click(object sender, RoutedEventArgs e) => Finish(QuickMenuChoice.SaveQuick);
    private void SaveAs_Click(object sender, RoutedEventArgs e) => Finish(QuickMenuChoice.SaveAs);
    private void Discard_Click(object sender, RoutedEventArgs e) => Finish(QuickMenuChoice.Discard);

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
            case Key.E:
                Finish(QuickMenuChoice.OpenEditor);
                break;
            case Key.C:
                Finish(QuickMenuChoice.CopyToClipboard);
                break;
            case Key.S:
                Finish(QuickMenuChoice.SaveQuick);
                break;
            case Key.A:
                Finish(QuickMenuChoice.SaveAs);
                break;
            case Key.Escape:
                Finish(QuickMenuChoice.Discard);
                break;
        }
    }

    private void Finish(QuickMenuChoice choice)
    {
        Choice = choice;
        Close();
    }
}

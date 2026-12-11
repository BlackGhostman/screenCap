using System.Text.Json.Serialization;

namespace GreenCap.Core.Models;

public enum PostCaptureAction
{
    QuickMenu = 0,
    OpenEditor = 1,
    CopyToClipboard = 2,
    SaveQuick = 3,
    CopyAndSave = 4
}

public enum SaveImageFormat
{
    Png = 0,
    Jpg = 1,
    Bmp = 2
}

public sealed class AppSettings
{
    public bool StartWithWindows { get; set; } = true;
    public string SaveDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        "screenCap");

    public SaveImageFormat ImageFormat { get; set; } = SaveImageFormat.Png;
    public int JpegQuality { get; set; } = 92;
    public string FileNamePrefix { get; set; } = "screenCap";

    public PostCaptureAction DefaultPostCaptureAction { get; set; } = PostCaptureAction.QuickMenu;
    public bool ShowNotifications { get; set; } = true;

    // Configuración de captura con scroll
    public int ScrollDelayMs { get; set; } = 220;
    public int ScrollWheelNotches { get; set; } = 4;
    public int MaxScrollFrames { get; set; } = 50;
    public int MaxScrollHeightPx { get; set; } = 30000;
    public int ScrollbarExcludeWidthPx { get; set; } = 24;
    public bool DetectStickyElements { get; set; } = true;

    // Preferencias del editor
    public string DefaultAnnotationColor { get; set; } = "#FFEF4444";
    public double DefaultStrokeThickness { get; set; } = 3.0;
    public double DefaultFontSize { get; set; } = 16.0;

    // Atajos globales (Win32 Virtual-Key + Modifiers)
    // MOD_ALT=1, MOD_CONTROL=2, MOD_SHIFT=4, MOD_WIN=8
    // VK_SNAPSHOT = 0x2C (44)
    public uint RegionHotkeyModifiers { get; set; } = 0; // Solo Impr Pant
    public uint RegionHotkeyKey { get; set; } = 0x2C;    // Impr Pant
    public bool RegionHotkeyMigratedToPrintScreen { get; set; }

    public uint ScrollHotkeyModifiers { get; set; } = 0x0002 | 0x0004; // Ctrl + Shift
    public uint ScrollHotkeyKey { get; set; } = 0x2C;                  // Impr Pant

    public uint WindowHotkeyModifiers { get; set; } = 0x0002 | 0x0001; // Ctrl + Alt
    public uint WindowHotkeyKey { get; set; } = 0x2C;                  // Impr Pant

    public uint ReadAloudHotkeyModifiers { get; set; } = 0x0002 | 0x0004; // Ctrl + Shift
    public uint ReadAloudHotkeyKey { get; set; } = 0x52;                  // R

    [JsonIgnore]
    public string Extension => ImageFormat switch
    {
        SaveImageFormat.Jpg => ".jpg",
        SaveImageFormat.Bmp => ".bmp",
        _ => ".png"
    };

    public AppSettings Clone() => (AppSettings)MemberwiseClone();
}

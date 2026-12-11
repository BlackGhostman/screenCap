using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GreenCap.App.Native;
using GreenCap.App.Services;
using GreenCap.Core.Models;

namespace GreenCap.App.Windows;

public partial class SettingsWindow : Window
{
    public AppSettings ResultSettings { get; private set; }

    private uint _regionMod, _regionVk;
    private uint _scrollMod, _scrollVk;
    private uint _windowMod, _windowVk;

    public SettingsWindow(AppSettings current)
    {
        InitializeComponent();
        ResultSettings = current.Clone();
        LoadValues(ResultSettings);
    }

    private void LoadValues(AppSettings s)
    {
        StartWithWindowsCheck.IsChecked = s.StartWithWindows;
        ShowNotificationsCheck.IsChecked = s.ShowNotifications;
        SaveDirBox.Text = s.SaveDirectory;
        PrefixBox.Text = s.FileNamePrefix;
        JpegQualitySlider.Value = s.JpegQuality;
        JpegQualityLabel.Text = $"Calidad JPEG: {s.JpegQuality}%";

        SelectComboByTag(PostActionCombo, s.DefaultPostCaptureAction.ToString());
        SelectComboByTag(FormatCombo, s.ImageFormat.ToString());

        ScrollDelayBox.Text = s.ScrollDelayMs.ToString();
        ScrollNotchesBox.Text = s.ScrollWheelNotches.ToString();
        MaxFramesBox.Text = s.MaxScrollFrames.ToString();
        MaxHeightBox.Text = s.MaxScrollHeightPx.ToString();
        ScrollbarExcludeBox.Text = s.ScrollbarExcludeWidthPx.ToString();
        DetectStickyCheck.IsChecked = s.DetectStickyElements;

        _regionMod = s.RegionHotkeyModifiers;
        _regionVk = s.RegionHotkeyKey;
        _scrollMod = s.ScrollHotkeyModifiers;
        _scrollVk = s.ScrollHotkeyKey;
        _windowMod = s.WindowHotkeyModifiers;
        _windowVk = s.WindowHotkeyKey;

        RefreshHotkeyBoxes();
    }

    private void RefreshHotkeyBoxes()
    {
        RegionHotkeyBox.Text = GlobalHotkeyService.FormatHotkey(_regionMod, _regionVk);
        ScrollHotkeyBox.Text = GlobalHotkeyService.FormatHotkey(_scrollMod, _scrollVk);
        WindowHotkeyBox.Text = GlobalHotkeyService.FormatHotkey(_windowMod, _windowVk);
    }

    private static void SelectComboByTag(System.Windows.Controls.ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }

    private void JpegQualitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (JpegQualityLabel != null)
            JpegQualityLabel.Text = $"Calidad JPEG: {(int)e.NewValue}%";
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Selecciona la carpeta de guardado de screenCap",
            SelectedPath = SaveDirBox.Text
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            SaveDirBox.Text = dlg.SelectedPath;
        }
    }

    private void HotkeyBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        CaptureHotkeyFromEvent(sender, e);
    }

    private void HotkeyBox_PreviewKeyUp(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // En Windows, la tecla Impr Pant (VK_SNAPSHOT) suele disparar solo KeyUp y no KeyDown
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Snapshot)
        {
            CaptureHotkeyFromEvent(sender, e);
        }
    }

    private void CaptureHotkeyFromEvent(object sender, System.Windows.Input.KeyEventArgs e)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        // Ignorar teclas modificadoras solas
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            return;

        uint mods = 0;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) mods |= NativeMethods.MOD_CONTROL;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) mods |= NativeMethods.MOD_SHIFT;
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) mods |= NativeMethods.MOD_ALT;
        if ((Keyboard.Modifiers & ModifierKeys.Windows) != 0) mods |= NativeMethods.MOD_WIN;

        uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;

        if (sender is System.Windows.Controls.TextBox tb)
        {
            switch (tb.Tag?.ToString())
            {
                case "Region": _regionMod = mods; _regionVk = vk; break;
                case "Scroll": _scrollMod = mods; _scrollVk = vk; break;
                case "Window": _windowMod = mods; _windowVk = vk; break;
            }
            RefreshHotkeyBoxes();
        }
    }

    private void ResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        LoadValues(new AppSettings());
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var s = ResultSettings;
        s.StartWithWindows = StartWithWindowsCheck.IsChecked == true;
        s.ShowNotifications = ShowNotificationsCheck.IsChecked == true;
        s.SaveDirectory = SaveDirBox.Text.Trim();
        s.FileNamePrefix = string.IsNullOrWhiteSpace(PrefixBox.Text) ? "screenCap" : PrefixBox.Text.Trim();
        s.JpegQuality = (int)JpegQualitySlider.Value;

        if (PostActionCombo.SelectedItem is ComboBoxItem postItem &&
            Enum.TryParse<PostCaptureAction>(postItem.Tag?.ToString(), out var postAction))
        {
            s.DefaultPostCaptureAction = postAction;
        }

        if (FormatCombo.SelectedItem is ComboBoxItem fmtItem &&
            Enum.TryParse<SaveImageFormat>(fmtItem.Tag?.ToString(), out var fmt))
        {
            s.ImageFormat = fmt;
        }

        if (int.TryParse(ScrollDelayBox.Text, out int delay)) s.ScrollDelayMs = delay;
        if (int.TryParse(ScrollNotchesBox.Text, out int notches)) s.ScrollWheelNotches = notches;
        if (int.TryParse(MaxFramesBox.Text, out int maxF)) s.MaxScrollFrames = maxF;
        if (int.TryParse(MaxHeightBox.Text, out int maxH)) s.MaxScrollHeightPx = maxH;
        if (int.TryParse(ScrollbarExcludeBox.Text, out int sbW)) s.ScrollbarExcludeWidthPx = sbW;
        s.DetectStickyElements = DetectStickyCheck.IsChecked == true;

        s.RegionHotkeyModifiers = _regionMod;
        s.RegionHotkeyKey = _regionVk;
        s.ScrollHotkeyModifiers = _scrollMod;
        s.ScrollHotkeyKey = _scrollVk;
        s.WindowHotkeyModifiers = _windowMod;
        s.WindowHotkeyKey = _windowVk;

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}

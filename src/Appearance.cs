using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace MicroManager;

public partial class MainWindow
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    int scanCode;
    IntPtr WindowMessage(IntPtr h, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message is 0x0100 or 0x0104) scanCode = (int)((lParam.ToInt64() >> 16) & 0x1FF);
        if (message == 0x001A) Dispatcher.InvokeAsync(ApplyTheme); // WM_SETTINGCHANGE
        return IntPtr.Zero;
    }

    static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    static double Light(Color value)
    {
        static double Channel(double x) => x <= .04045 ? x / 12.92 : Math.Pow((x + .055) / 1.055, 2.4);
        return .2126 * Channel(value.R / 255d) + .7152 * Channel(value.G / 255d) + .0722 * Channel(value.B / 255d);
    }

    static Color Mix(Color a, Color b, double t)
    {
        byte Part(byte x, byte y) => (byte)(x * (1 - t) + y * t);
        return Color.FromRgb(Part(a.R, b.R), Part(a.G, b.G), Part(a.B, b.B));
    }

    void ApplyTheme()
    {
        bool high = SystemParameters.HighContrast;
        bool dark = prefs.Theme == "dark" || (prefs.Theme == "auto" &&
            Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is 0);
        Color Pick(string light, string night, Color contrast) => high ? contrast : Parse(dark ? night : light);
        void Set(string key, Color value) => Resources[key] = new SolidColorBrush(value);
        var surface = Pick("#FFFFFF", "#212429", SystemColors.WindowColor);
        var ink = Pick("#172431", "#F3F6FA", SystemColors.WindowTextColor);
        var accent = high ? SystemColors.HighlightColor : Parse(prefs.Color);
        var emphasis = accent;
        if (!high)
            while ((Math.Max(Light(emphasis), Light(surface)) + .05) / (Math.Min(Light(emphasis), Light(surface)) + .05) < 4.5)
                emphasis = Mix(emphasis, ink, .15);
        Set("Base", Pick("#F4F6F9", "#191B1F", SystemColors.WindowColor));
        Set("Surface", surface);
        Set("Raised", Pick("#FFFFFF", "#292C32", SystemColors.WindowColor));
        Set("Ink", ink);
        Set("Muted", Pick("#536274", "#B7C2D1", SystemColors.WindowTextColor));
        Set("Disabled", Pick("#E5E9EE", "#3B4049", SystemColors.ControlColor));
        Set("Edge", Pick("#CFD7E2", "#3C424C", SystemColors.WindowTextColor));
        Set("Wire", Pick("#758598", "#7C8A9F", SystemColors.WindowTextColor));
        Set("Accent", accent);
        Set("PressFill", Color.FromArgb(102, accent.R, accent.G, accent.B));
        Set("OnAccent", high ? SystemColors.HighlightTextColor : Light(accent) > .179 ? Colors.Black : Colors.White);
        Set("AccentEdge", high || accent == emphasis ? accent : Mix(accent, emphasis, .65));
        Set("Emphasis", emphasis);
        Set("Warning", Pick("#C62333", "#FF6472", SystemColors.HighlightColor));
        Set("Tint", high ? surface : Mix(surface, accent, dark ? .23 : .10));
        Set("Blue", Pick("#1565C9", "#82B9FF", SystemColors.HighlightColor));
        Set("BlueTint", Pick("#E4EFFF", "#152D4B", SystemColors.WindowColor));
        ThemeName.Text = prefs.Theme switch { "auto" => "自動", "dark" => "ダーク", _ => "ライト" };
        var handle = new WindowInteropHelper(this).Handle;
        int title = dark && !high ? 1 : 0;
        if (handle != IntPtr.Zero) DwmSetWindowAttribute(handle, 20, ref title, sizeof(int));
    }

    void ChangeTheme(object sender, RoutedEventArgs e)
    {
        prefs.Theme = (string)((Button)sender).Tag;
        FinishTheme();
    }

    void DefaultColor(object sender, RoutedEventArgs e)
    {
        prefs.Color = new Preferences().Color;
        FinishTheme();
    }

    void PickColor(object sender, RoutedEventArgs e)
    {
        ShowPane(ColorPane);
        HexField.Text = prefs.Color;
        HexField.Focus();
        HexField.SelectAll();
    }

    string? ColorCode()
    {
        string text = HexField.Text.Trim();
        if (text.StartsWith('#')) text = text[1..];
        return text.Length == 6 && text.All(Uri.IsHexDigit) ? "#" + text.ToUpperInvariant() : null;
    }

    void PreviewColor(object sender, TextChangedEventArgs e)
    {
        string? hex = ColorCode();
        ApplyColor.IsEnabled = hex != null;
        ColorHint.Text = hex == null ? "6桁の16進数を入力してください（例 #197998）。" : "";
        ColorPreview.Background = new SolidColorBrush(Parse(hex ?? prefs.Color));
    }

    void ChooseColor(object sender, RoutedEventArgs e)
    {
        using var picker = new System.Windows.Forms.ColorDialog
        {
            FullOpen = true,
            Color = System.Drawing.ColorTranslator.FromHtml(ColorCode() ?? prefs.Color)
        };
        if (picker.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        HexField.Text = $"#{picker.Color.R:X2}{picker.Color.G:X2}{picker.Color.B:X2}";
    }

    void AcceptColor(object sender, RoutedEventArgs e)
    {
        if (ColorCode() is not { } hex) return;
        prefs.Color = hex;
        ClosePane();
        FinishTheme();
    }

    void FinishTheme()
    {
        HideMenus();
        ApplyTheme();
        Persist();
    }

    void ShowMenu(object sender, RoutedEventArgs e)
    {
        bool list = sender == ProfilesButton;
        bool connection = sender == ConnectionMenu || sender == UseHere;
        ConnectionPanel.Visibility = connection ? Visibility.Visible : Visibility.Collapsed;
        ThemePanel.Margin = new Thickness(0, 62, Main.ActualWidth - ColorButton.TranslatePoint(new Point(), Main).X, 0);
        ProfilesPanel.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
        ThemePanel.Visibility = list || connection ? Visibility.Collapsed : Visibility.Visible;
        Menus.Visibility = Visibility.Visible;
        if (list) DrawProfiles();
        else (connection ? ConnectionPanel : ThemePanel).MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    void DismissMenu(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == Menus) HideMenus();
    }

    void HideMenus() => Menus.Visibility = Visibility.Collapsed;
}

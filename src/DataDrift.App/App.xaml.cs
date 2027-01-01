using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace DataDrift.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Palette();
        SystemEvents.UserPreferenceChanged += PreferencesChanged;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= PreferencesChanged;
        base.OnExit(e);
    }

    private void PreferencesChanged(object sender, UserPreferenceChangedEventArgs e) =>
        Dispatcher.InvokeAsync(Palette);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, in int value, int size);

    internal bool UseGlass { get; private set; }

    private void ApplyBackdrop(Window window)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621)) return;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;

        // Fluent extends the frame. Keep its Mica backdrop when transparency is unavailable.
        const int systemBackdrop = 38, acrylic = 3, mica = 2;
        int material = UseGlass ? acrylic : mica;
        if (DwmSetWindowAttribute(handle, systemBackdrop, in material, sizeof(int)) < 0)
            window.SetResourceReference(Window.BackgroundProperty, "Header");
        else
            window.ClearValue(Window.BackgroundProperty);
    }

    private void WindowLoaded(object sender, RoutedEventArgs e) => ApplyBackdrop((Window)sender);

    // .NET 10 marks programmatic Fluent theme switching as experimental.
#pragma warning disable WPF0001
    private void Palette()
    {
        bool contrast = SystemParameters.HighContrast;
        bool dark = ThemeMode == ThemeMode.Dark || (ThemeMode == ThemeMode.System &&
            Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0);
        bool solid = !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621) || SystemParameters.IsRemoteSession || RenderCapability.Tier == 0 ||
            Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 1) is 0;
        UseGlass = !solid && !contrast;
        foreach (Window window in Windows) ApplyBackdrop(window);

        void Brush(string key, string light, string night, Brush accessible)
        {
            if (contrast) { Resources[key] = accessible; return; }
            var color = (Color)ColorConverter.ConvertFromString(dark ? night : light);
            if (solid) color.A = 255;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            Resources[key] = brush;
        }
        Resources["DisabledOpacity"] = contrast ? 1d : .58;
        Resources["Hover"] = contrast ? Brushes.Transparent : new SolidColorBrush(dark ? Color.FromArgb(26, 255, 255, 255) : Color.FromArgb(13, 0, 0, 0));
        Resources["Press"] = contrast ? Brushes.Transparent : new SolidColorBrush(dark ? Color.FromArgb(42, 255, 255, 255) : Color.FromArgb(32, 0, 0, 0));
        Brush("FocusRing", "#123968", "#D3E3FF", SystemColors.WindowTextBrush);
        Brush("Action", "#2359DB", "#98B8FF", SystemColors.HighlightBrush);
        Brush("ActionText", "#FFFFFF", "#0D1931", SystemColors.HighlightTextBrush);
        Brush("Ink", "#191A20", "#F3F3F5", SystemColors.WindowTextBrush);
        Brush("Muted", "#626570", "#AFAFB9", SystemColors.WindowTextBrush);
        Brush("Accent", "#184FCF", "#A4C1FF", SystemColors.WindowTextBrush);
        Brush("Surface", "#FFFFFF", "#191A1E", SystemColors.WindowBrush);
        Brush("Rule", "#EBECF0", "#2B2C32", SystemColors.WindowTextBrush);
        Brush("Header", "#F7F8FA", "#212227", SystemColors.ControlBrush);
        Brush("Tint", "#E5EDFF", "#263656", SystemColors.HighlightBrush);
        Brush("Frost", "#CFFFFFFF", "#CE101114", SystemColors.WindowBrush);
        Brush("Edge", "#DFE1E7", "#35363C", SystemColors.WindowTextBrush);
        Brush("Lens", "#D9FFFFFF", "#C72A2B30", SystemColors.WindowBrush);
        Brush("Wash", "#C8FBFBFD", "#DB0B0C0F", SystemColors.WindowBrush);
        Brush("Dialog", "#BFFFFFFF", "#CE202125", SystemColors.WindowBrush);
        Brush("Warn", "#985000", "#FFC27E", SystemColors.WindowTextBrush);
        Brush("Danger", "#B02138", "#FF9CA7", SystemColors.WindowTextBrush);
        Resources["Lift"] = UseGlass ? new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = Colors.Black, Opacity = dark ? .24 : .09, BlurRadius = 8, ShadowDepth = 2, Direction = 270
        } : null;
    }

    public string SwitchTheme()
    {
        ThemeMode = ThemeMode == ThemeMode.System ? ThemeMode.Dark :
            ThemeMode == ThemeMode.Dark ? ThemeMode.Light : ThemeMode.System;
        Palette();
        return ThemeMode == ThemeMode.System ? "跟随系统" : ThemeMode == ThemeMode.Dark ? "深色" : "浅色";
    }
}
#pragma warning restore WPF0001

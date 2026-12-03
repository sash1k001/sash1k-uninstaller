using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Sash1k.Uninstaller;

internal static class Appearance
{
    private static readonly (string Key, string Light, string Dark)[] Palette =
    [
        ("WindowBrush",       "#FFFCFF", "#14181F"),
        ("SidebarBrush",      "#E6F0FC", "#1A2330"),
        ("SurfaceBrush",      "#FFFFFF", "#1D2530"),
        ("SurfaceAltBrush",   "#F0F5FC", "#212B39"),
        ("BorderBrush",       "#D7E1EF", "#3B4D63"),
        ("TextBrush",         "#182231", "#F1F4F9"),
        ("MutedTextBrush",    "#4E5C70", "#BECADB"),
        ("AccentBrush",       "#0B57D0", "#A9CBFF"),
        ("OnAccentBrush",     "#FFFFFF", "#142C51"),
        ("SelectionBrush",    "#D3E5FD", "#2B4568"),
        ("SelectionTextBrush","#0A3B83", "#DBE9FF"),
        ("HoverBrush",        "#E5EFFC", "#304052"),
        ("FocusBrush",        "#0B57D0", "#A9CBFF")
    ];

    internal static void Apply(bool dark)
    {
        foreach (var (key, light, darkValue) in Palette)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? darkValue : light));
            brush.Freeze();
            Application.Current.Resources[key] = brush;
        }
    }

    internal static void ApplyCaption(Window window, bool dark)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
            return;

        int darkMode = dark ? 1 : 0;
        if (DwmSetWindowAttribute(handle, 20, ref darkMode, sizeof(int)) != 0)
            DwmSetWindowAttribute(handle, 19, ref darkMode, sizeof(int));

        int captionColor = dark ? 0x0030231A : 0x00FCEFE3;
        int textColor = dark ? 0x00F9F4F1 : 0x00312218;
        DwmSetWindowAttribute(handle, 35, ref captionColor, sizeof(int));
        DwmSetWindowAttribute(handle, 36, ref textColor, sizeof(int));
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);
}

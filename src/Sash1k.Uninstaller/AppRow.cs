using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sash1k.Uninstaller.Core;

namespace Sash1k.Uninstaller;

public sealed class AppRow
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private readonly Lazy<ImageSource?> icon;

    internal AppRow(InstalledApp model)
    {
        Model = model;
        icon = new Lazy<ImageSource?>(() => ReadIcon(model.IconLocation));
    }

    internal InstalledApp Model { get; }
    public string Name => Model.Name;
    public string Publisher => Model.Publisher;
    public string? BlockReason => Model.BlockReason;
    public ImageSource? Icon => icon.Value;

    public string SizeText => Model.SizeBytes switch
    {
        null or <= 0 => "—",
        < 1024 => Size(Model.SizeBytes.Value, "Б"),
        < 1024 * 1024 => Size(Model.SizeBytes.Value / 1024.0, "КБ"),
        < 1024L * 1024 * 1024 => Size(Model.SizeBytes.Value / (1024.0 * 1024), "МБ"),
        _ => Size(Model.SizeBytes.Value / (1024.0 * 1024 * 1024), "ГБ")
    };

    private static string Size(double value, string unit) => $"{value.ToString("0.#", Russian)} {unit}";

    private static ImageSource? ReadIcon(string? location)
    {
        if (string.IsNullOrWhiteSpace(location))
            return null;

        string path = location.Trim().TrimStart('@');
        int index = 0;
        int separator = path.LastIndexOf(',');
        if (separator > 0 && int.TryParse(path.AsSpan(separator + 1), out int parsedIndex))
        {
            index = parsedIndex;
            path = path[..separator];
        }
        path = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));

        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            path[2] != '\\' || !File.Exists(path))
            return null;

        try
        {
            if (Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
            {
                using var stream = File.OpenRead(path);
                var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                frame.Freeze();
                return frame;
            }

            ExtractIconEx(path, index, out IntPtr handle, IntPtr.Zero, 1);
            if (handle == IntPtr.Zero)
                return null;

            try
            {
                var image = Imaging.CreateBitmapSourceFromHIcon(handle, Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(48, 48));
                image.Freeze();
                return image;
            }
            finally
            {
                DestroyIcon(handle);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                           ArgumentException or FormatException or NotSupportedException or COMException)
        {
            return null;
        }
    }

    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, out IntPtr largeIcon, IntPtr smallIcon, uint count);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);
}

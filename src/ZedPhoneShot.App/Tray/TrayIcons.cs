using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace ZedPhoneShot.App.Tray;

public enum TrayIconKind { Connected, Working, Idle, Problem }

/// <summary>A phone outline with a coloured status dot, drawn once per state and released on dispose.</summary>
internal sealed class TrayIcons : IDisposable
{
    private readonly Dictionary<TrayIconKind, (Icon Icon, IntPtr Handle)> _icons = new();

    public TrayIcons()
    {
        _icons[TrayIconKind.Connected] = Draw(Color.FromArgb(46, 204, 113));
        _icons[TrayIconKind.Working] = Draw(Color.FromArgb(243, 156, 18));
        _icons[TrayIconKind.Idle] = Draw(Color.FromArgb(149, 165, 166));
        _icons[TrayIconKind.Problem] = Draw(Color.FromArgb(231, 76, 60));
    }

    public Icon this[TrayIconKind kind] => _icons[kind].Icon;

    public void Dispose()
    {
        foreach (var (icon, handle) in _icons.Values)
        {
            icon.Dispose();
            DestroyIcon(handle);
        }

        _icons.Clear();
    }

    private static (Icon, IntPtr) Draw(Color status)
    {
        using var bitmap = new Bitmap(32, 32);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var body = new SolidBrush(Color.FromArgb(44, 62, 80));
            using var screen = new SolidBrush(Color.FromArgb(236, 240, 241));
            using var edge = new Pen(Color.White, 2);
            using var dot = new SolidBrush(status);
            graphics.FillRectangle(body, 5, 1, 18, 30);
            graphics.DrawRectangle(edge, 5, 1, 18, 30);
            graphics.FillRectangle(screen, 8, 5, 12, 20);
            graphics.FillEllipse(dot, 14, 14, 17, 17);
            graphics.DrawEllipse(edge, 14, 14, 17, 17);
        }

        var handle = bitmap.GetHicon();
        return (Icon.FromHandle(handle), handle);
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}

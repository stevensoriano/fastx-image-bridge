using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using FastXImageBridge.Core;

namespace FastXImageBridge.UI;

internal sealed class StatusIconSet : IDisposable
{
    internal StatusIconSet(Icon small, Icon large)
    {
        Small = small;
        Large = large;
    }

    internal Icon Small { get; }

    internal Icon Large { get; }

    public void Dispose()
    {
        Small.Dispose();
        Large.Dispose();
    }
}

internal static class StatusIconFactory
{
    internal static StatusIconSet Create(BridgeState state)
    {
        Color color = GetColor(state);
        return new StatusIconSet(CreateIcon(16, color), CreateIcon(32, color));
    }

    internal static Color GetColor(BridgeState state)
    {
        return state switch
        {
            BridgeState.Connected => Color.LimeGreen,
            BridgeState.Connecting or BridgeState.Reconnecting => Color.Goldenrod,
            BridgeState.Error or BridgeState.Disconnected => Color.Firebrick,
            BridgeState.Stopping => Color.Gray,
            _ => throw new ArgumentOutOfRangeException(nameof(state)),
        };
    }

    private static Icon CreateIcon(int size, Color color)
    {
        using var bitmap = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.Transparent);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float inset = Math.Max(1, size / 16f);
            using var border = new Pen(Color.FromArgb(220, 40, 40, 40), Math.Max(1, size / 16f));
            using var fill = new SolidBrush(color);
            var bounds = new RectangleF(inset, inset, size - (2 * inset), size - (2 * inset));
            graphics.FillEllipse(fill, bounds);
            graphics.DrawEllipse(border, bounds);
        }

        IntPtr nativeHandle = bitmap.GetHicon();
        try
        {
            using Icon borrowed = Icon.FromHandle(nativeHandle);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            _ = DestroyIcon(nativeHandle);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr iconHandle);
}

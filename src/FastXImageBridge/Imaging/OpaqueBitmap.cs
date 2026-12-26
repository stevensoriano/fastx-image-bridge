using System.Drawing;
using System.Drawing.Imaging;

namespace FastXImageBridge.Imaging;

internal static class OpaqueBitmap
{
    /// <summary>
    /// Copies an image onto an opaque background. The Windows bitmap clipboard format has no
    /// alpha channel, so transparency must be resolved before the echo fingerprint is computed.
    /// Light gray matches the background Windows Forms applies when it renders that format.
    /// </summary>
    internal static Bitmap Create(Image image)
    {
        ArgumentNullException.ThrowIfNull(image);

        var opaque = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppArgb);
        try
        {
            using Graphics graphics = Graphics.FromImage(opaque);
            graphics.Clear(Color.LightGray);
            graphics.DrawImage(image, 0, 0, image.Width, image.Height);
            return opaque;
        }
        catch
        {
            opaque.Dispose();
            throw;
        }
    }
}

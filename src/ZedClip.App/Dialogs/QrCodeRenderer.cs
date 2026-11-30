using QRCoder;

namespace ZedClip.App.Dialogs;

/// <summary>Turns text into a QR code image. The caller disposes the image.</summary>
public static class QrCodeRenderer
{
    private const int PixelsPerModule = 8;

    public static Bitmap Render(string payload)
    {
        using var stream = new MemoryStream(RenderPng(payload));
        using var image = Image.FromStream(stream);
        return new Bitmap(image);
    }

    public static byte[] RenderPng(string payload)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        using var code = new PngByteQRCode(data);
        return code.GetGraphic(PixelsPerModule);
    }
}

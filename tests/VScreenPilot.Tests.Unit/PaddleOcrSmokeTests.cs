using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using VScreenPilot.Perception;
using Xunit;

namespace VScreenPilot.Tests;

public sealed class PaddleOcrSmokeTests
{
    [Fact]
    public void ReadsPrintedTextWithHighPrecisionEngine()
    {
        using var bitmap = new Bitmap(640, 160);

        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.White);
            using var font = new Font("Arial", 48, FontStyle.Bold);
            graphics.DrawString("ABC123", font, Brushes.Black, 20, 40);
        }

        BitmapData data = bitmap.LockBits(
            new Rectangle(0, 0, bitmap.Width, bitmap.Height),
            ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);
        byte[] bgra = new byte[data.Stride * data.Height];

        try
        {
            Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        using var service = new PaddleOcrService();
        List<ScreenTextLine> lines = service.Read(
            new OcrBitmap(bgra, bitmap.Width, bitmap.Height),
            "ABC123",
            preferLatin: true,
            CancellationToken.None,
            out string engine,
            out string language);

        Assert.Equal("paddleocr", engine);
        Assert.False(string.IsNullOrWhiteSpace(language));
        Assert.Contains(lines, line => line.Text.Contains("ABC", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(lines, line => line.Confidence is > 0);
    }
}

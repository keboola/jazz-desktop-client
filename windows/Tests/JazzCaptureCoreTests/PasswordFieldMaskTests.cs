using JazzCaptureCore;
using JazzCaptureCore.Screen;

namespace JazzCaptureCoreTests;

/// <summary>
/// Pins the password-field mask: screen rectangles become black pixels, and a lookup that
/// cannot be trusted drops the frame.
/// </summary>
public sealed class PasswordFieldMaskTests
{
    private static readonly BoundingBox Window = new(100, 50, 200, 100);

    [Fact]
    public void AFieldInsideTheWindowMapsToLocalPixels()
    {
        PixelRect? rect = PasswordFieldMask.ToFramePixels(
            new BoundingBox(120, 70, 40, 20),
            Window,
            frameWidth: 200,
            frameHeight: 100);

        Assert.Equal(new PixelRect(20, 20, 40, 20), rect);
    }

    [Fact]
    public void DpiScaleDoublesThePixelRectangle()
    {
        // Window is 200x100 points; the frame is 400x200 pixels, so every edge doubles.
        PixelRect? rect = PasswordFieldMask.ToFramePixels(
            new BoundingBox(120, 70, 40, 20),
            Window,
            frameWidth: 400,
            frameHeight: 200);

        Assert.Equal(new PixelRect(40, 40, 80, 40), rect);
    }

    [Fact]
    public void AMonitorLeftOfThePrimaryKeepsNegativeScreenOrigins()
    {
        var capture = new BoundingBox(-1920, 0, 800, 600);
        PixelRect? rect = PasswordFieldMask.ToFramePixels(
            new BoundingBox(-1900, 40, 100, 24),
            capture,
            frameWidth: 800,
            frameHeight: 600);

        Assert.Equal(new PixelRect(20, 40, 100, 24), rect);
    }

    [Fact]
    public void AFieldClippedByTheWindowEdgeStaysInsideTheFrame()
    {
        PixelRect? rect = PasswordFieldMask.ToFramePixels(
            new BoundingBox(280, 70, 40, 20),
            Window,
            frameWidth: 200,
            frameHeight: 100);

        Assert.Equal(new PixelRect(180, 20, 20, 20), rect);
    }

    [Fact]
    public void MaskingPaintsTheFieldBlackAndLeavesTheRest()
    {
        byte[] pixels = WhiteFrame(8, 4);
        var capture = new BoundingBox(0, 0, 8, 4);
        var lookup = new PasswordFieldLookup.Found([new BoundingBox(2, 1, 3, 2)]);

        Assert.True(PasswordFieldMask.TryMask(pixels, 8, 4, 32, capture, lookup));

        Assert.True(IsBlack(pixels, 8, 2, 1));
        Assert.True(IsBlack(pixels, 8, 4, 2));
        Assert.False(IsBlack(pixels, 8, 0, 0));
        Assert.False(IsBlack(pixels, 8, 7, 3));
    }

    [Fact]
    public void AFailedLookupRefusesTheFrame()
    {
        byte[] pixels = WhiteFrame(4, 4);
        byte[] original = (byte[])pixels.Clone();

        Assert.False(PasswordFieldMask.TryMask(
            pixels,
            4,
            4,
            16,
            new BoundingBox(0, 0, 4, 4),
            new PasswordFieldLookup.Failed()));
        Assert.Equal(original, pixels);
    }

    [Fact]
    public void APasswordFieldWithoutBoundsRefusesTheFrame()
    {
        byte[] pixels = WhiteFrame(4, 4);

        Assert.False(PasswordFieldMask.TryMask(
            pixels,
            4,
            4,
            16,
            new BoundingBox(0, 0, 4, 4),
            new PasswordFieldLookup.Found([null])));
    }

    [Fact]
    public void AnEmptyLookupLeavesTheFrameUnchanged()
    {
        byte[] pixels = WhiteFrame(4, 4);
        byte[] original = (byte[])pixels.Clone();

        Assert.True(PasswordFieldMask.TryMask(
            pixels,
            4,
            4,
            16,
            new BoundingBox(0, 0, 4, 4),
            new PasswordFieldLookup.Found([])));
        Assert.Equal(original, pixels);
    }

    private static byte[] WhiteFrame(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)255);
        return pixels;
    }

    private static bool IsBlack(byte[] pixels, int width, int x, int y)
    {
        int offset = ((y * width) + x) * 4;
        return pixels[offset] == 0 && pixels[offset + 1] == 0 && pixels[offset + 2] == 0;
    }
}

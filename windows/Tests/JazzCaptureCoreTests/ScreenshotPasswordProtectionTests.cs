using JazzCaptureCore;
using JazzCaptureCore.Screen;

namespace JazzCaptureCoreTests;

/// <summary>
/// Fail-closed password masking, driven by a fake locator so the test does not need UI Automation.
/// </summary>
public sealed class ScreenshotPasswordProtectionTests
{
    [Fact]
    public void AFakeLocatorMasksTheReportedField()
    {
        byte[] pixels = WhiteFrame(8, 4);
        var locator = new FakePasswordFieldLocator(
            new PasswordFieldLookup.Found([new BoundingBox(2, 1, 3, 2)]));

        Assert.True(ScreenshotPasswordProtection.TryProtect(
            pixels, 8, 4, 32, new BoundingBox(0, 0, 8, 4), windowId: 1, locator));
        Assert.Equal(1, locator.Calls);
        Assert.True(IsBlack(pixels, 8, 2, 1));
        Assert.False(IsBlack(pixels, 8, 0, 0));
    }

    [Fact]
    public void AFailedLookupDropsTheFrame()
    {
        byte[] pixels = WhiteFrame(4, 4);
        var locator = new FakePasswordFieldLocator(new PasswordFieldLookup.Failed());

        Assert.False(ScreenshotPasswordProtection.TryProtect(
            pixels, 4, 4, 16, new BoundingBox(0, 0, 4, 4), windowId: 1, locator));
    }

    [Fact]
    public void ALocatorTimeoutDropsTheFrame()
    {
        byte[] pixels = WhiteFrame(4, 4);
        var locator = new FakePasswordFieldLocator(new PasswordFieldLookup.Failed());

        Assert.False(ScreenshotPasswordProtection.TryProtect(
            pixels, 4, 4, 16, new BoundingBox(0, 0, 4, 4), windowId: 7, locator));
        Assert.Equal(7, locator.LastWindowId);
    }

    [Fact]
    public void ALocatorThatThrowsDropsTheFrame()
    {
        byte[] pixels = WhiteFrame(4, 4);
        var locator = new FakePasswordFieldLocator(error: new InvalidOperationException("uia"));

        Assert.False(ScreenshotPasswordProtection.TryProtect(
            pixels, 4, 4, 16, new BoundingBox(0, 0, 4, 4), windowId: 1, locator));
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

    private sealed class FakePasswordFieldLocator : IPasswordFieldLocator
    {
        private readonly PasswordFieldLookup? _lookup;
        private readonly Exception? _error;

        public FakePasswordFieldLocator(PasswordFieldLookup lookup) => _lookup = lookup;

        public FakePasswordFieldLocator(Exception error) => _error = error;

        public int Calls { get; private set; }

        public long LastWindowId { get; private set; }

        public PasswordFieldLookup Find(long windowId)
        {
            Calls++;
            LastWindowId = windowId;
            if (_error is not null)
            {
                throw _error;
            }

            return _lookup!;
        }
    }
}

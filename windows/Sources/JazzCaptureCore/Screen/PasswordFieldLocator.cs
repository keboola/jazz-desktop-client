namespace JazzCaptureCore.Screen;

/// <summary>
/// Finds password fields in one captured window. Production uses UI Automation; tests use a fake.
/// </summary>
public interface IPasswordFieldLocator
{
    /// <summary>
    /// Looks up password fields in <paramref name="windowId"/>.
    /// </summary>
    /// <param name="windowId">The captured window handle, truncated to 32 bits like the picker.</param>
    /// <returns>
    /// The field rectangles, or <see cref="PasswordFieldLookup.Failed"/> when the lookup cannot
    /// prove what is on screen.
    /// </returns>
    PasswordFieldLookup Find(long windowId);
}

/// <summary>
/// Applies a password-field lookup to a captured BGRA frame before the frame is encoded.
/// </summary>
public static class ScreenshotPasswordProtection
{
    /// <summary>
    /// Masks password fields in <paramref name="pixels"/>, or returns false so the caller drops
    /// the frame.
    /// </summary>
    public static bool TryProtect(
        byte[] pixels,
        int width,
        int height,
        int stride,
        BoundingBox capture,
        long windowId,
        IPasswordFieldLocator locator)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(locator);

        PasswordFieldLookup lookup;
        try
        {
            lookup = locator.Find(windowId);
        }
        catch (Exception)
        {
            // A locator that throws is a failed lookup. Never encode the unmasked frame.
            return false;
        }

        return PasswordFieldMask.TryMask(pixels, width, height, stride, capture, lookup);
    }
}

namespace JazzCaptureCore.Screen;

/// <summary>
/// The outcome of looking up password fields in the window a screenshot just captured.
/// </summary>
/// <remarks>
/// A failed lookup is not the same as "no password fields". The capture path must drop the frame
/// when it cannot prove the password rectangles, because an unmasked frame may contain the secret.
/// </remarks>
public abstract record PasswordFieldLookup
{
    private PasswordFieldLookup()
    {
    }

    /// <summary>The lookup finished. An empty list means the window has no password field.</summary>
    /// <param name="Fields">
    /// Password-field rectangles in screen coordinates. A <see langword="null"/> entry means a
    /// password field was found but its rectangle could not be read, which is a failed lookup.
    /// </param>
    public sealed record Found(IReadOnlyList<BoundingBox?> Fields) : PasswordFieldLookup;

    /// <summary>The lookup errored, timed out, or could not read a password field.</summary>
    public sealed record Failed : PasswordFieldLookup;
}

/// <summary>An axis-aligned rectangle in frame pixels, origin at the top-left of the frame.</summary>
/// <param name="X">Left edge, inclusive.</param>
/// <param name="Y">Top edge, inclusive.</param>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
public readonly record struct PixelRect(int X, int Y, int Width, int Height);

/// <summary>
/// Maps password-field screen rectangles onto a captured frame and paints those pixels black.
/// </summary>
/// <remarks>
/// <para>
/// UI Automation reports rectangles in physical screen pixels. The origin is the top-left of the
/// primary monitor, and a monitor placed above or to the left of it has negative coordinates. The
/// captured frame may be a different size from the window rectangle when DPI scaling changes the
/// pixel grid, so the conversion subtracts the capture origin and then scales by
/// <c>frameSize / captureSize</c>.
/// </para>
/// <para>
/// The arithmetic lives here so it can be tested without a screen. The host only supplies the
/// lookup result and the raw BGRA buffer.
/// </para>
/// </remarks>
public static class PasswordFieldMask
{
    /// <summary>Bytes per pixel of the 32-bit BGRA/BGRX buffers the Windows capture path produces.</summary>
    public const int BytesPerPixel = 4;

    /// <summary>
    /// Converts one password-field rectangle from screen coordinates into frame pixels.
    /// </summary>
    /// <param name="field">The field rectangle in screen coordinates.</param>
    /// <param name="capture">The captured window or display rectangle in the same screen coordinates.</param>
    /// <param name="frameWidth">Captured frame width in pixels.</param>
    /// <param name="frameHeight">Captured frame height in pixels.</param>
    /// <returns>
    /// The clipped pixel rectangle, or <see langword="null"/> when the field does not overlap the
    /// frame or the inputs are not finite.
    /// </returns>
    public static PixelRect? ToFramePixels(
        BoundingBox field,
        BoundingBox capture,
        int frameWidth,
        int frameHeight)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(capture);

        if (frameWidth <= 0
            || frameHeight <= 0
            || capture.Width <= 0
            || capture.Height <= 0
            || !IsFinite(field)
            || !IsFinite(capture)
            || field.Width <= 0
            || field.Height <= 0)
        {
            return null;
        }

        // Scale maps capture units onto the frame. A 2x DPI mismatch doubles both axes.
        double scaleX = frameWidth / capture.Width;
        double scaleY = frameHeight / capture.Height;

        double left = (field.X - capture.X) * scaleX;
        double top = (field.Y - capture.Y) * scaleY;
        double right = (field.X + field.Width - capture.X) * scaleX;
        double bottom = (field.Y + field.Height - capture.Y) * scaleY;

        // Floor the start and ceil the end so a fractional edge still covers the whole field.
        int x0 = (int)Math.Floor(left);
        int y0 = (int)Math.Floor(top);
        int x1 = (int)Math.Ceiling(right);
        int y1 = (int)Math.Ceiling(bottom);

        x0 = Math.Clamp(x0, 0, frameWidth);
        y0 = Math.Clamp(y0, 0, frameHeight);
        x1 = Math.Clamp(x1, 0, frameWidth);
        y1 = Math.Clamp(y1, 0, frameHeight);

        if (x1 <= x0 || y1 <= y0)
        {
            return null;
        }

        return new PixelRect(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>
    /// Paints every password field black, or refuses the frame when the lookup cannot be trusted.
    /// </summary>
    /// <param name="pixels">Mutable BGRA/BGRX buffer. Painted in place.</param>
    /// <param name="width">Frame width in pixels.</param>
    /// <param name="height">Frame height in pixels.</param>
    /// <param name="stride">Bytes per row; at least <paramref name="width"/> * 4.</param>
    /// <param name="capture">The captured rectangle in screen coordinates.</param>
    /// <param name="lookup">The password-field lookup for this frame.</param>
    /// <returns>
    /// <see langword="true"/> when the buffer is safe to encode. <see langword="false"/> when the
    /// caller must drop the frame.
    /// </returns>
    public static bool TryMask(
        byte[] pixels,
        int width,
        int height,
        int stride,
        BoundingBox capture,
        PasswordFieldLookup lookup)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(lookup);

        if (lookup is PasswordFieldLookup.Failed)
        {
            return false;
        }

        if (lookup is not PasswordFieldLookup.Found found)
        {
            return false;
        }

        if (width <= 0
            || height <= 0
            || stride < width * BytesPerPixel
            || pixels.Length < ((height - 1) * stride) + (width * BytesPerPixel))
        {
            return false;
        }

        foreach (BoundingBox? field in found.Fields)
        {
            // A password field whose rectangle is missing cannot be painted. Drop the frame.
            if (field is null)
            {
                return false;
            }

            PixelRect? rect = ToFramePixels(field, capture, width, height);
            if (rect is { } paint)
            {
                FillBlack(pixels, stride, paint);
            }
        }

        return true;
    }

    /// <summary>Fills <paramref name="rect"/> with opaque black.</summary>
    public static void FillBlack(byte[] pixels, int stride, PixelRect rect)
    {
        ArgumentNullException.ThrowIfNull(pixels);

        for (int y = rect.Y; y < rect.Y + rect.Height; y++)
        {
            int row = y * stride;
            for (int x = rect.X; x < rect.X + rect.Width; x++)
            {
                int offset = row + (x * BytesPerPixel);
                pixels[offset] = 0;
                pixels[offset + 1] = 0;
                pixels[offset + 2] = 0;
                pixels[offset + 3] = 255;
            }
        }
    }

    private static bool IsFinite(BoundingBox box) =>
        double.IsFinite(box.X)
        && double.IsFinite(box.Y)
        && double.IsFinite(box.Width)
        && double.IsFinite(box.Height);
}

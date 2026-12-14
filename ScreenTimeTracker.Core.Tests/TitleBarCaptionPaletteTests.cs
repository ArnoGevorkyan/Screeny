using ScreenTimeTracker.Helpers;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public class TitleBarCaptionPaletteTests
{
    private static readonly CaptionColor StandardLightTitleBarSurface = new(0xFF, 0xF3, 0xF3, 0xF3);
    private static readonly CaptionColor StandardDarkTitleBarSurface = new(0xFF, 0x20, 0x20, 0x20);

    [TestMethod]
    public void ForTheme_LightNormal_ReturnsOpaqueBlackForegroundAndSubtleStates()
    {
        var palette = TitleBarCaptionPalette.ForTheme(isDark: false, highContrast: false);

        Assert.AreEqual(TitleBarCaptionPalette.Light, palette);
        Assert.AreEqual(new CaptionColor(0xFF, 0x00, 0x00, 0x00), palette.Foreground);
        Assert.AreEqual(new CaptionColor(0xFF, 0x00, 0x00, 0x00), palette.HoverForeground);
        Assert.IsNotNull(palette.HoverBackground);
        Assert.IsNotNull(palette.PressedForeground);
        Assert.IsNotNull(palette.PressedBackground);
        Assert.IsNotNull(palette.InactiveForeground);
    }

    [TestMethod]
    public void ForTheme_DarkNormal_ReturnsOpaqueWhiteForegroundAndSubtleStates()
    {
        var palette = TitleBarCaptionPalette.ForTheme(isDark: true, highContrast: false);

        Assert.AreEqual(TitleBarCaptionPalette.Dark, palette);
        Assert.AreEqual(new CaptionColor(0xFF, 0xFF, 0xFF, 0xFF), palette.Foreground);
        Assert.AreEqual(new CaptionColor(0xFF, 0xFF, 0xFF, 0xFF), palette.HoverForeground);
        Assert.IsNotNull(palette.HoverBackground);
        Assert.IsNotNull(palette.PressedForeground);
        Assert.IsNotNull(palette.PressedBackground);
        Assert.IsNotNull(palette.InactiveForeground);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ForTheme_HighContrast_ReturnsNullColorsToUseNativeSystemColors(bool isDark)
    {
        var palette = TitleBarCaptionPalette.ForTheme(isDark, highContrast: true);

        Assert.AreEqual(TitleBarCaptionPalette.SystemDefault, palette);
        Assert.IsNull(palette.Foreground);
        Assert.IsNull(palette.HoverForeground);
        Assert.IsNull(palette.HoverBackground);
        Assert.IsNull(palette.PressedForeground);
        Assert.IsNull(palette.PressedBackground);
        Assert.IsNull(palette.InactiveForeground);
    }

    [TestMethod]
    public void ForTheme_LightAndDark_MeetWcagAaContrastAgainstStandardSurfaces()
    {
        var light = TitleBarCaptionPalette.ForTheme(isDark: false, highContrast: false);
        var dark = TitleBarCaptionPalette.ForTheme(isDark: true, highContrast: false);

        AssertContrastAtLeast(4.5, light.Foreground!.Value, StandardLightTitleBarSurface, "light active");
        AssertContrastAtLeast(4.5, light.InactiveForeground!.Value, StandardLightTitleBarSurface, "light inactive");
        AssertContrastAtLeast(4.5, dark.Foreground!.Value, StandardDarkTitleBarSurface, "dark active");
        AssertContrastAtLeast(4.5, dark.InactiveForeground!.Value, StandardDarkTitleBarSurface, "dark inactive");
    }

    private static void AssertContrastAtLeast(double minimum, CaptionColor foreground, CaptionColor background, string label)
    {
        double ratio = ContrastRatio(foreground, background);
        Assert.IsTrue(ratio >= minimum, $"Expected {label} contrast >= {minimum:F1}:1, got {ratio:F2}:1.");
    }

    private static double ContrastRatio(CaptionColor foreground, CaptionColor background)
    {
        double alpha = foreground.A / 255.0;
        double r = foreground.R * alpha + background.R * (1.0 - alpha);
        double g = foreground.G * alpha + background.G * (1.0 - alpha);
        double b = foreground.B * alpha + background.B * (1.0 - alpha);

        double l1 = RelativeLuminance(r, g, b);
        double l2 = RelativeLuminance(background.R, background.G, background.B);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    private static double RelativeLuminance(double r, double g, double b) =>
        0.2126 * Linearize(r) + 0.7152 * Linearize(g) + 0.0722 * Linearize(b);

    private static double Linearize(double channel)
    {
        double srgb = channel / 255.0;
        return srgb <= 0.03928 ? srgb / 12.92 : Math.Pow((srgb + 0.055) / 1.055, 2.4);
    }
}

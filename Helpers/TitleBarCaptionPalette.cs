namespace ScreenTimeTracker.Helpers;

internal readonly record struct CaptionColor(byte A, byte R, byte G, byte B);

internal readonly record struct TitleBarCaptionPalette(
    CaptionColor? Foreground,
    CaptionColor? HoverForeground,
    CaptionColor? HoverBackground,
    CaptionColor? PressedForeground,
    CaptionColor? PressedBackground,
    CaptionColor? InactiveForeground)
{
    public static TitleBarCaptionPalette SystemDefault { get; } = default;

    public static TitleBarCaptionPalette Light { get; } = new(
        Foreground: new CaptionColor(0xFF, 0x00, 0x00, 0x00),
        HoverForeground: new CaptionColor(0xFF, 0x00, 0x00, 0x00),
        HoverBackground: new CaptionColor(0x09, 0x00, 0x00, 0x00),
        PressedForeground: new CaptionColor(0x9B, 0x00, 0x00, 0x00),
        PressedBackground: new CaptionColor(0x06, 0x00, 0x00, 0x00),
        InactiveForeground: new CaptionColor(0x9B, 0x00, 0x00, 0x00));

    public static TitleBarCaptionPalette Dark { get; } = new(
        Foreground: new CaptionColor(0xFF, 0xFF, 0xFF, 0xFF),
        HoverForeground: new CaptionColor(0xFF, 0xFF, 0xFF, 0xFF),
        HoverBackground: new CaptionColor(0x0F, 0xFF, 0xFF, 0xFF),
        PressedForeground: new CaptionColor(0xC5, 0xFF, 0xFF, 0xFF),
        PressedBackground: new CaptionColor(0x0A, 0xFF, 0xFF, 0xFF),
        InactiveForeground: new CaptionColor(0x9B, 0xFF, 0xFF, 0xFF));

    public static TitleBarCaptionPalette ForTheme(bool isDark, bool highContrast) =>
        highContrast ? SystemDefault : isDark ? Dark : Light;
}

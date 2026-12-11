using Jalium.UI.Media;
using Jalium.UI.Controls.Themes;

namespace Jalium.UI.Controls.DevTools;

/// <summary>
/// Colors and metrics for DevTools visuals drawn directly by the renderer.
/// Shared colors match the theme resources in DevToolsPrimitives.jalxaml.
/// </summary>
internal static class DevToolsTheme
{
    // --- Surface palette ---------------------------------------------------
    public static readonly Color ChromeColor       = Color.FromRgb(0x10, 0x11, 0x19); // window chrome / toolbars / tab strip
    public static readonly Color SurfaceColor       = Color.FromRgb(0x15, 0x17, 0x20); // primary tab surface
    public static readonly Color SurfaceAltColor    = Color.FromRgb(0x1C, 0x1F, 0x2B); // cards / secondary pane
    public static readonly Color SurfaceRaisedColor = Color.FromRgb(0x25, 0x29, 0x3A); // hero panels / active rows
    public static readonly Color RowAltColor        = Color.FromRgb(0x20, 0x24, 0x31); // zebra striping
    public static readonly Color ControlColor       = Color.FromRgb(0x27, 0x2B, 0x3B); // input/button idle bg

    // --- Lines & dividers --------------------------------------------------
    public static readonly Color BorderColor       = Color.FromRgb(0x3C, 0x41, 0x57);
    public static readonly Color BorderSubtleColor = Color.FromRgb(0x2E, 0x32, 0x44);
    public static readonly Color BorderStrongColor = Color.FromRgb(0x56, 0x5D, 0x77);
    public static readonly Color GridLineColor     = Color.FromRgb(0x28, 0x2C, 0x3D); // faint instrument grid

    // --- Text hierarchy ----------------------------------------------------
    public static readonly Color TextPrimaryColor   = Color.FromRgb(0xF1, 0xF2, 0xFA);
    public static readonly Color TextSecondaryColor = Color.FromRgb(0xB3, 0xB9, 0xCD);
    public static readonly Color TextMutedColor     = Color.FromRgb(0x93, 0x9B, 0xB4);
    public static readonly Color TextDisabledColor  = Color.FromRgb(0x72, 0x7A, 0x90);

    // Selection, focus and primary actions.
    public static readonly Color AccentColor        = Color.FromRgb(0xB5, 0xA4, 0xFF);
    public static readonly Color AccentHoverColor   = Color.FromRgb(0xCB, 0xBD, 0xFF);
    public static readonly Color AccentPressedColor = Color.FromRgb(0x9E, 0x8B, 0xEA);
    public static readonly Color AccentSoftColor    = Color.FromArgb(0x29, 0xB5, 0xA4, 0xFF); // active-fill wash

    // --- Semantic palette (logs, stats, diagnostics) ----------------------
    public static readonly Color SuccessColor = Color.FromRgb(0x56, 0xD9, 0x8D); // phosphor green
    public static readonly Color WarningColor = Color.FromRgb(0xED, 0xA6, 0x3C); // caution amber-orange
    public static readonly Color ErrorColor   = Color.FromRgb(0xF2, 0x65, 0x5C);
    public static readonly Color InfoColor    = Color.FromRgb(0x5F, 0xB7, 0xCB); // muted gauge cyan

    // --- Syntax tokens for live data ------------------------------------
    public static readonly Color TokenStringColor   = Color.FromRgb(0xD7, 0xA2, 0x6B);
    public static readonly Color TokenNumberColor   = Color.FromRgb(0x8F, 0xD6, 0x9E);
    public static readonly Color TokenKeywordColor  = Color.FromRgb(0xC9, 0x9B, 0xD6);
    public static readonly Color TokenTypeColor     = Color.FromRgb(0x5B, 0xC8, 0xBE);
    public static readonly Color TokenBoolColor     = Color.FromRgb(0x5F, 0xB7, 0xCB);
    public static readonly Color TokenPropertyColor = Color.FromRgb(0xB7, 0xC3, 0xD2);
    public static readonly Color TokenEnumColor     = Color.FromRgb(0xE0, 0xC3, 0x6A);

    // --- Brushes (pre-allocated, shared) ----------------------------------
    public static readonly SolidColorBrush Chrome        = new(ChromeColor);
    public static readonly SolidColorBrush Surface       = new(SurfaceColor);
    public static readonly SolidColorBrush SurfaceAlt    = new(SurfaceAltColor);
    public static readonly SolidColorBrush SurfaceRaised = new(SurfaceRaisedColor);
    public static readonly SolidColorBrush RowAlt        = new(RowAltColor);
    public static readonly SolidColorBrush Control        = new(ControlColor);
    public static readonly SolidColorBrush ControlHover   = new(Color.FromRgb(0x34, 0x39, 0x4D));
    public static readonly SolidColorBrush ControlPressed = new(Color.FromRgb(0x20, 0x23, 0x32));
    public static readonly SolidColorBrush Border         = new(BorderColor);
    public static readonly SolidColorBrush BorderSubtle   = new(BorderSubtleColor);
    public static readonly SolidColorBrush BorderStrong   = new(BorderStrongColor);
    public static readonly SolidColorBrush GridLine       = new(GridLineColor);

    public static readonly SolidColorBrush TextPrimary   = new(TextPrimaryColor);
    public static readonly SolidColorBrush TextSecondary = new(TextSecondaryColor);
    public static readonly SolidColorBrush TextMuted     = new(TextMutedColor);
    public static readonly SolidColorBrush TextDisabled  = new(TextDisabledColor);

    public static readonly SolidColorBrush Accent        = new(AccentColor);
    public static readonly SolidColorBrush AccentHover   = new(AccentHoverColor);
    public static readonly SolidColorBrush AccentPressed = new(AccentPressedColor);
    public static readonly SolidColorBrush AccentSoft    = new(AccentSoftColor);

    public static readonly SolidColorBrush Success = new(SuccessColor);
    public static readonly SolidColorBrush Warning = new(WarningColor);
    public static readonly SolidColorBrush Error   = new(ErrorColor);
    public static readonly SolidColorBrush Info    = new(InfoColor);

    public static readonly SolidColorBrush TokenString   = new(TokenStringColor);
    public static readonly SolidColorBrush TokenNumber   = new(TokenNumberColor);
    public static readonly SolidColorBrush TokenKeyword  = new(TokenKeywordColor);
    public static readonly SolidColorBrush TokenType     = new(TokenTypeColor);
    public static readonly SolidColorBrush TokenBool     = new(TokenBoolColor);
    public static readonly SolidColorBrush TokenProperty = new(TokenPropertyColor);
    public static readonly SolidColorBrush TokenEnum     = new(TokenEnumColor);

    // --- Type scale --------------------------------------------------------
    public static readonly FontFamily UiFont          = new(FrameworkElement.DefaultFontFamilyName);
    public static readonly FontFamily MonoFont         = new(ThemeManager.CurrentMonospaceFontFamily);

    // Explicit constant sizes — use these instead of inlined literals.
    public const double FontXS   = 10;  // badge / meta
    public const double FontSm   = 11;  // secondary body / table cell
    public const double FontBase = 12;  // default body
    public const double FontLg   = 13;  // section title
    public const double FontXL   = 15;  // panel heading
    public const double Font2XL  = 20;  // sub-readout
    public const double FontHero = 30;  // hero readout (FPS, distance)

    // --- Spacing -----------------------------------------------------------
    public const double GutterXS  = 2;
    public const double GutterSm  = 4;
    public const double GutterBase = 8;
    public const double GutterLg  = 12;
    public const double GutterXL  = 16;
    public const double Gutter2XL = 24;

    // --- Radii -------------------------------------------------------------
    public static readonly CornerRadius RadiusSm   = new(3);
    public static readonly CornerRadius RadiusBase = new(4);
    public static readonly CornerRadius RadiusLg   = new(7);

    // --- Thicknesses (single object reuse where possible) -----------------
    public static readonly Thickness ThicknessHairline = new(1);
    public static readonly Thickness ThicknessBottom   = new(0, 0, 0, 1);
    public static readonly Thickness ThicknessRight    = new(0, 0, 1, 0);
    public static readonly Thickness ThicknessLeftRail = new(2, 0, 0, 0); // accent rail on hero/tool cards
}

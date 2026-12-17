#include "jalium_backend.h"

// Keep these definitions out of line. Android's RTLD_LOCAL renderers and
// the text engine share this one copy of each interface's vtable and RTTI.
namespace jalium {

AlphaMaskEffectProvider::~AlphaMaskEffectProvider() = default;
Bitmap::~Bitmap() = default;
BlendEffectProvider::~BlendEffectProvider() = default;
BlurKernelProvider::~BlurKernelProvider() = default;
Brush::~Brush() = default;
ColorMatrixChainProvider::~ColorMatrixChainProvider() = default;
CpuFramebufferStorageProvider::~CpuFramebufferStorageProvider() = default;
CssBoxShadowProvider::~CssBoxShadowProvider() = default;
CssShadowLayerProvider::~CssShadowLayerProvider() = default;
CssTextShadowProvider::~CssTextShadowProvider() = default;
DevicePrewarmBackend::~DevicePrewarmBackend() = default;
EllipticalClipProvider::~EllipticalClipProvider() = default;
EllipticalEffectProvider::~EllipticalEffectProvider() = default;
FilterDropShadowProvider::~FilterDropShadowProvider() = default;
FontMathConstantsProvider::~FontMathConstantsProvider() = default;
FontUnitMetricsProvider::~FontUnitMetricsProvider() = default;
GradientColorInterpolationProvider::~GradientColorInterpolationProvider() = default;
GradientPaintTransformProvider::~GradientPaintTransformProvider() = default;
IRenderBackend::~IRenderBackend() = default;
InsetShadowLayerProvider::~InsetShadowLayerProvider() = default;
PathClipProvider::~PathClipProvider() = default;
RadialGradientGeometryProvider::~RadialGradientGeometryProvider() = default;
RenderTarget::~RenderTarget() = default;
ShaderEffectStatusProvider::~ShaderEffectStatusProvider() = default;
SpreadShadowProvider::~SpreadShadowProvider() = default;
StrokePathClipProvider::~StrokePathClipProvider() = default;
TextDirectionProvider::~TextDirectionProvider() = default;
TextFontCapsContextProvider::~TextFontCapsContextProvider() = default;
TextFontCapsContinuationProvider::~TextFontCapsContinuationProvider() = default;
TextFontCapsProvider::~TextFontCapsProvider() = default;
TextFontCharacterProvider::~TextFontCharacterProvider() = default;
TextFontEmojiProvider::~TextFontEmojiProvider() = default;
TextFontFaceMetricsProvider::~TextFontFaceMetricsProvider() = default;
TextFontFallbackProvider::~TextFontFallbackProvider() = default;
TextFontFeatureProvider::~TextFontFeatureProvider() = default;
TextFontFeatureQueryProvider::~TextFontFeatureQueryProvider() = default;
TextFontInkBoundsProvider::~TextFontInkBoundsProvider() = default;
TextFontOpticalVariationProvider::~TextFontOpticalVariationProvider() = default;
TextFontPositionProvider::~TextFontPositionProvider() = default;
TextFontSizeAdjustProvider::~TextFontSizeAdjustProvider() = default;
TextFontVariationProvider::~TextFontVariationProvider() = default;
TextFormat::~TextFormat() = default;
TextFormatWidthFactory::~TextFormatWidthFactory() = default;
TextGlyphRangeRenderProvider::~TextGlyphRangeRenderProvider() = default;
TextLineMetricsProvider::~TextLineMetricsProvider() = default;
TextOrientationProvider::~TextOrientationProvider() = default;
TextParagraph::~TextParagraph() = default;
TextParagraphAdvanceProvider::~TextParagraphAdvanceProvider() = default;
TextParagraphBrushRenderProvider::~TextParagraphBrushRenderProvider() = default;
TextParagraphCapsOperationsProvider::~TextParagraphCapsOperationsProvider() = default;
TextParagraphCombineProvider::~TextParagraphCombineProvider() = default;
TextParagraphContextProvider::~TextParagraphContextProvider() = default;
TextParagraphNavigationProvider::~TextParagraphNavigationProvider() = default;
TextParagraphPositionProvider::~TextParagraphPositionProvider() = default;
TextParagraphProvider::~TextParagraphProvider() = default;
TextParagraphRenderProvider::~TextParagraphRenderProvider() = default;
TextParagraphSliceRenderProvider::~TextParagraphSliceRenderProvider() = default;
TextParagraphSourceBoundsProvider::~TextParagraphSourceBoundsProvider() = default;
TextParagraphSpacingProvider::~TextParagraphSpacingProvider() = default;
TextParagraphUprightProvider::~TextParagraphUprightProvider() = default;
TextParagraphVerticalAdvanceProvider::~TextParagraphVerticalAdvanceProvider() = default;
TextParagraphVerticalProvider::~TextParagraphVerticalProvider() = default;
TextParagraphWrappingProvider::~TextParagraphWrappingProvider() = default;
TextRangeMetricsProvider::~TextRangeMetricsProvider() = default;
VideoSurface::~VideoSurface() = default;

} // namespace jalium

#include "jalium_api.h"
#include <algorithm>
#include <array>
#include <cstdio>
#include <cstdlib>
#include <stdexcept>
#include <vector>

namespace {
void Check(bool value,const char* message){if(!value)throw std::runtime_error(message);}
const wchar_t* U(const char16_t* text){return reinterpret_cast<const wchar_t*>(text);}
void BackendEnvironment(const char* value){
#ifdef _WIN32
    _putenv_s("JALIUM_RENDER_BACKEND",value);
#else
    setenv("JALIUM_RENDER_BACKEND",value,1);
#endif
}

// Compare the cached native raster with an independent per-sample reference.
void CheckRoundedMask(JaliumContext* context, int dpi, float stroke)
{
    const int width = 56 * dpi;
    const int height = 42 * dpi;
    constexpr float x = 4.375f, y = 6.125f, w = 39.5f, h = 24.75f;
    constexpr std::array<float, 4> radii = {9.25f, 2.5f, 12.375f, 0.0f};
    auto* target = jalium_render_target_create_offscreen(context, width, height);
    auto* brush = jalium_brush_create_solid(context, 1, 1, 1, 1);
    Check(target && brush, "Rounded mask target and brush");
    jalium_render_target_set_dpi(target, 96 * dpi, 96 * dpi);
    Check(jalium_render_target_request_readback(target) == JALIUM_OK, "Rounded mask readback request");
    Check(jalium_render_target_begin_draw(target) == JALIUM_OK, "Begin rounded mask frame");
    jalium_render_target_clear(target, 0, 0, 0, 0);
    jalium_push_clip(target, 6, 7, 35, 28);
    if (stroke > 0) {
        jalium_draw_per_corner_rounded_rectangle(target, x, y, w, h,
            radii[0], radii[1], radii[2], radii[3], brush, stroke);
    } else {
        jalium_fill_per_corner_rounded_rectangle(target, x, y, w, h,
            radii[0], radii[1], radii[2], radii[3], brush);
    }
    jalium_pop_clip(target);
    Check(jalium_render_target_end_draw(target) == JALIUM_OK, "End rounded mask frame");
    std::vector<uint8_t> pixels(static_cast<size_t>(width) * height * 4);
    int32_t actualWidth = 0, actualHeight = 0;
    Check(jalium_render_target_fetch_readback(target, pixels.data(), width * 4,
        &actualWidth, &actualHeight) == JALIUM_OK && actualWidth == width && actualHeight == height,
        "Rounded mask pixels");

    auto contains = [&](float px, float py, float inset) {
        px -= inset;
        py -= inset;
        const float innerW = w - 2 * inset;
        const float innerH = h - 2 * inset;
        if (px < 0 || py < 0 || px > innerW || py > innerH) return false;
        for (int corner = 0; corner < 4; ++corner) {
            const float radius = std::max(0.0f, radii[corner] - inset);
            if (radius == 0) continue;
            const bool left = corner == 0 || corner == 3;
            const bool top = corner < 2;
            const float cx = left ? radius : innerW - radius;
            const float cy = top ? radius : innerH - radius;
            if ((left ? px < cx : px > cx) && (top ? py < cy : py > cy)) {
                const float dx = (px - cx) / radius;
                const float dy = (py - cy) / radius;
                return dx * dx + dy * dy <= 1;
            }
        }
        return true;
    };
    const bool hasHole = stroke > 0 && 2 * stroke < std::min(w, h);
    for (int py = 0; py < height; ++py) {
        for (int px = 0; px < width; ++px) {
            int hits = 0;
            if (px >= 6 * dpi && px < 41 * dpi && py >= 7 * dpi && py < 35 * dpi) {
                for (int sy = 0; sy < 4; ++sy) {
                    const float sampleY = (py + (sy + .5f) * .25f) / dpi - y;
                    for (int sx = 0; sx < 4; ++sx) {
                        const float sampleX = (px + (sx + .5f) * .25f) / dpi - x;
                        if (contains(sampleX, sampleY, 0) &&
                            (!hasHole || !contains(sampleX, sampleY, stroke))) ++hits;
                    }
                }
            }
            const auto alpha = static_cast<uint8_t>((hits * 255 + 8) / 16);
            Check(pixels[(static_cast<size_t>(py) * width + px) * 4 + 3] == alpha,
                "Fractional per-corner coverage and clipped stroke match sixteen-sample reference");
        }
    }
    jalium_brush_destroy(brush);
    jalium_render_target_destroy(target);
}
}
int main(){
    int count=0;
    try {
        // A private glyph rasterizer must ignore the window's backend override.
        BackendEnvironment("metal");
        auto* context=jalium_context_create_rasterizer();Check(context,"Private rasterizer context");
        Check(jalium_context_get_backend(context)==JALIUM_BACKEND_SOFTWARE,"Actual rasterizer backend");
        Check(!jalium_render_target_create_offscreen(context,0,32),"Zero size rejected");++count;
        Check(!jalium_render_target_create_offscreen(context,16385,32),"Oversize rejected");++count;
        Check(!jalium_render_target_create_offscreen(context,16384,16384),"Pixel budget enforced");++count;
        for (int dpi : {1, 2}) {
            for (float stroke : {0.0f, .375f, 1.125f, 13.0f}) {
                CheckRoundedMask(context, dpi, stroke);
                ++count;
            }
        }
        for(int dpi:{1,2})for(float size:{14.f,28.f,40.f}){
            const int width=192*dpi,height=96*dpi;
            auto* target=jalium_render_target_create_offscreen(context,width,height);Check(target,"Headless target");
            auto* font=jalium_text_format_create(context,U(u"Georgia"),size,400,0);
            auto* brush=jalium_brush_create_solid(context,1,1,1,1);Check(font&&brush,"Native text inputs");
            jalium_render_target_set_dpi(target,96*dpi,96*dpi);
            Check(jalium_render_target_request_readback(target)==JALIUM_OK,"Readback request");
            Check(jalium_render_target_begin_draw(target)==JALIUM_OK,"Begin headless frame");
            jalium_render_target_clear(target,0,0,0,0);
            constexpr char16_t text[]=u"CSS A\u0301 \u4e2d\u6587";
            jalium_draw_text(target,U(text),sizeof(text)/sizeof(char16_t)-1,font,4,5,180,85,brush);
            Check(jalium_render_target_end_draw(target)==JALIUM_OK,"End without presentation surface");
            std::vector<uint8_t> pixels(size_t(width)*height*4);int32_t w=0,h=0;
            Check(jalium_render_target_fetch_readback(target,pixels.data(),width*4,&w,&h)==JALIUM_OK&&w==width&&h==height,"Headless readback");
            int ink=0,transparent=0;
            for(size_t i=3;i<pixels.size();i+=4){ink+=pixels[i]!=0;transparent+=pixels[i]==0;}
            Check(ink>30&&transparent>100,"Real glyph coverage, not an empty or filled rectangle");
            jalium_brush_destroy(brush);jalium_text_format_destroy(font);jalium_render_target_destroy(target);++count;
        }
        jalium_context_destroy(context);
        std::printf("{\"count\":%d,\"failed\":0,\"headless\":true,\"environmentOverrideIgnored\":true}\n",count);return 0;
    }catch(const std::exception& error){std::fprintf(stderr,"Offscreen rasterizer: %s\n",error.what());return 1;}
}

// Run on Android alongside the packaged shared libraries. Do not link any
// Jalium DSO into this executable: that would mask separate dlopen groups.
#include "jalium_api.h"
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <dlfcn.h>

namespace {
void* Load(const char* library) {
    auto handle = dlopen(library, RTLD_NOW | RTLD_LOCAL);
    if (!handle) {
        std::fprintf(stderr, "%s: %s\n", library, dlerror());
        std::exit(2);
    }
    return handle;
}

template<class F>
F Symbol(void* library, const char* name) {
    auto address = dlsym(library, name);
    if (!address) {
        std::fprintf(stderr, "%s: %s\n", name, dlerror());
        std::exit(2);
    }
    return reinterpret_cast<F>(address);
}

bool CheckBackend(void* core, JaliumBackend backend) {
#define API(fn) Symbol<decltype(&fn)>(core, #fn)
    auto context = API(jalium_context_create)(backend);
    if (!context || API(jalium_context_get_backend)(context) != backend) {
        std::fprintf(stderr, "Could not create backend %d\n", backend);
        return false;
    }
    const JaliumGradientStop stops[] = {{0, 1, 0, 0, 1}, {1, 0, 0, 1, 1}};
    const JaliumMatrix transform{1, 0, 0, 1, 3, 4};
    auto linear = API(jalium_brush_create_linear_gradient)(context, 0, 0, 8, 0, stops, 2, 0);
    auto radial = API(jalium_brush_create_radial_gradient)(context, 4, 4, 4, 4, 4, 4, stops, 2, 0);
    bool ok = true;
    auto check = [&](const char* operation, JaliumResult result, JaliumResult expected = JALIUM_OK) {
        if (result != expected) {
            std::fprintf(stderr, "Backend %d, %s: expected %d, got %d\n", backend, operation, expected, result);
            ok = false;
        }
    };
    check("linear interpolation", API(jalium_brush_set_color_interpolation_mode)(linear, 1));
    check("linear transform", API(jalium_brush_set_paint_transform)(linear, &transform));
    check("radial interpolation", API(jalium_brush_set_color_interpolation_mode)(radial, 0));
    check("radial transform", API(jalium_brush_set_paint_transform)(radial, &transform));
    check("radial geometry", API(jalium_brush_set_radial_geometry)(radial, 1, 1));
    check("non-radial brush", API(jalium_brush_set_radial_geometry)(linear, 1, 1), JALIUM_ERROR_NOT_SUPPORTED);
    check("invalid mode", API(jalium_brush_set_color_interpolation_mode)(linear, 2), JALIUM_ERROR_INVALID_ARGUMENT);
    API(jalium_brush_destroy)(linear);
    API(jalium_brush_destroy)(radial);

    // Exercises the type_info shared between core, the renderer and text.
    auto format = API(jalium_text_format_create)(context, L"sans-serif", 16, 400, 0);
    JaliumFontUnitMetrics metrics{};
    metrics.structSize = sizeof(metrics);
    check("font units", API(jalium_text_format_get_font_unit_metrics)(format, &metrics));
    API(jalium_text_format_destroy)(format);
    API(jalium_context_destroy)(context);
    return ok;
#undef API
}
}

int main(int argc, char** argv) {
    // AndroidActivityBridge loads Software, then Vulkan. Reverse the order
    // in a fresh process as well, so neither backend can borrow the first's RTTI.
    const bool reverse = argc > 1 && std::strcmp(argv[1], "--vulkan-first") == 0;
    const bool preload = argc > 1 && std::strcmp(argv[1], "--core-first") == 0;
    if (preload) {
        Load("libjalium.native.core.so");
        Load("libjalium.native.text.so");
    }
    const char* software = "libjalium.native.software.so";
    const char* vulkan = "libjalium.native.vulkan.so";
    Load(reverse ? vulkan : software);
    Load(reverse ? software : vulkan);
    auto core = Load("libjalium.native.core.so");
    bool sw = CheckBackend(core, JALIUM_BACKEND_SOFTWARE);
    bool vk = CheckBackend(core, JALIUM_BACKEND_VULKAN);
    std::printf("%s first: Software=%s Vulkan=%s\n", preload ? "Core" : reverse ? "Vulkan" : "Software",
                sw ? "PASS" : "FAIL", vk ? "PASS" : "FAIL");
    return sw && vk ? 0 : 1;
}

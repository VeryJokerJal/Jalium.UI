project(jalium.native.d3d12)

set(HEADERS
    include/d3d12_backend.h
    include/d3d12_coverage_rect.h
    include/d3d12_brush_shader.h
    include/d3d12_direct_renderer.h
    include/d3d12_glyph_atlas.h
    include/d3d12_frame_latency_selection.h
    include/d3d12_impeller_engine.h
    include/d3d12_stroke_mask_cache.h
    include/d3d12_stroke_mesh.h
    include/d3d12_ink_layer.h
    include/d3d12_pipeline.h
    include/d3d12_path_engine_selection.h
    include/d3d12_render_target.h
    include/d3d12_window_composition.h
    include/d3d12_resources.h
    include/d3d12_shader_bytecode.h
    include/d3d12_shader_source.h
    include/d3d12_simple_stroke.h
    include/d3d12_triangulate.h
    include/d3d12_vello.h
    include/d3d12_vello_engine.h
    include/d3dx12.h
)

set(SOURCES
    src/d3d12_backend.cpp
    src/d3d12_bitmap.cpp
    src/d3d12_brush.cpp
    src/d3d12_brush_shader.cpp
    src/d3d12_direct_renderer.cpp
    src/d3d12_glyph_atlas.cpp
    src/d3d12_impeller_engine.cpp
    src/d3d12_ink_layer.cpp
    src/d3d12_init.cpp
    src/d3d12_path_pipeline.cpp
    src/d3d12_pipeline.cpp
    src/d3d12_render_target.cpp
    src/d3d12_window_composition.cpp
    src/d3d12_text.cpp
    src/d3d12_video_surface.cpp
    src/d3d12_vello.cpp
    src/d3d12_vello_engine.cpp
)

set(SHADER_SOURCES
    shaders/coverage_rect.ps.hlsl
    shaders/coverage_rect.vs.hlsl
    shaders/rounded_clip.hlsli
    shaders/sdf_rect.ps.hlsl
    shaders/sdf_rect.vs.hlsl
    shaders/stroke_mesh.vs.hlsl
    ../jalium.native.core/shaders/continuous_corner.hlsli
    ../jalium.native.core/shaders/elliptical_clip.hlsli
)
set_source_files_properties(${SHADER_SOURCES} PROPERTIES HEADER_FILE_ONLY TRUE)
source_group("Shaders" FILES ${SHADER_SOURCES})

add_library(${PROJECT_NAME} ${JALIUM_LIB_TYPE}
    ${HEADERS}
    ${SOURCES}
    ${SHADER_SOURCES}
)

target_include_directories(${PROJECT_NAME}
    PUBLIC
        $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
        $<INSTALL_INTERFACE:include>
    PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include
)

if(NOT JALIUM_BUILD_STATIC)
    target_compile_definitions(${PROJECT_NAME}
        PRIVATE
            JALIUM_D3D12_EXPORTS
    )
endif()

# Link against jalium.native.core and Windows libraries
target_link_libraries(${PROJECT_NAME}
    PRIVATE
        jalium.native.core
        d3d12
        dxgi
        d3dcompiler
        dwrite
        d2d1
        dcomp
        dxguid
)

# Set output name
set_target_properties(${PROJECT_NAME} PROPERTIES
    OUTPUT_NAME "jalium.native.d3d12"
    DEBUG_POSTFIX ""
)

option(JALIUM_D3D12_BUILD_TESTS "Build D3D12 WARP ink regression tests" OFF)
if(JALIUM_D3D12_BUILD_TESTS)
    add_subdirectory(tests)
endif()

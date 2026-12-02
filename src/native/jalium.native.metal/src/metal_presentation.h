#pragma once

#import <Metal/Metal.h>

namespace jalium {

inline id<MTLRenderPipelineState> CreatePresentationPipeline(id<MTLDevice> device,
    id<MTLLibrary> library, NSError** error)
{
    MTLRenderPipelineDescriptor* descriptor = [MTLRenderPipelineDescriptor new];
    descriptor.vertexFunction = [library newFunctionWithName:@"jalium_present_vertex"];
    descriptor.fragmentFunction = [library newFunctionWithName:@"jalium_present_fragment"];
    descriptor.colorAttachments[0].pixelFormat = MTLPixelFormatBGRA8Unorm;
    return [device newRenderPipelineStateWithDescriptor:descriptor error:error];
}

inline bool EncodePresentationCopy(id<MTLCommandBuffer> command, id<MTLTexture> output,
    id<MTLTexture> scene, id<MTLRenderPipelineState> pipeline)
{
    MTLRenderPassDescriptor* pass = [MTLRenderPassDescriptor renderPassDescriptor];
    pass.colorAttachments[0].texture = output;
    pass.colorAttachments[0].loadAction = MTLLoadActionDontCare;
    pass.colorAttachments[0].storeAction = MTLStoreActionStore;
    id<MTLRenderCommandEncoder> encoder = [command renderCommandEncoderWithDescriptor:pass];
    if (!encoder) return false;

    // Framebuffer textures use physical pixels. Equal extents can read the
    // matching scene texel directly. Keep filtering for drawable-size changes.
    float inverseDrawableSize[2]{};
    if (output.width != scene.width || output.height != scene.height) {
        inverseDrawableSize[0] = 1.0f / static_cast<float>(output.width);
        inverseDrawableSize[1] = 1.0f / static_cast<float>(output.height);
    }
    encoder.label = @"Jalium presentation";
    [encoder setRenderPipelineState:pipeline];
    [encoder setFragmentTexture:scene atIndex:0];
    [encoder setFragmentBytes:inverseDrawableSize length:sizeof(inverseDrawableSize) atIndex:0];
    [encoder drawPrimitives:MTLPrimitiveTypeTriangle vertexStart:0 vertexCount:3];
    [encoder endEncoding];
    return true;
}

} // namespace jalium

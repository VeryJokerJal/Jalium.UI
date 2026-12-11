cbuffer FrameConstants : register(b0)
{
    float2 screenSize;
    float2 invScreenSize;
};

struct VsInput
{
    float2 position : POSITION;
    float coverage  : COVERAGE;
    float2 offset   : OFFSET;
    float4 color    : COLOR0;
    float scale     : SCALE;
};

struct VsOutput
{
    float4 clipPos : SV_Position;
    float4 color   : COLOR0;
};

VsOutput main(VsInput input)
{
    // Match the CPU path's translation and DPI conversion before projection.
    precise float2 position = (input.position + input.offset) * input.scale;
    VsOutput o;
    o.clipPos = float4(
        position.x * invScreenSize.x * 2.0 - 1.0,
        1.0 - position.y * invScreenSize.y * 2.0,
        0.0, 1.0);
    o.color = input.color * input.coverage;
    return o;
}

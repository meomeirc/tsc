#if defined(SM6) || defined(VULKAN)
#define VS_SHADERMODEL vs_6_0
#define PS_SHADERMODEL ps_6_0
#define PS_OUTPUT_SEMANTIC SV_Target0
Texture2D Texture : register(t0);
SamplerState TextureSampler : register(s0);
#if defined(VULKAN)
// MonoGame's Vulkan Alpha8 path is R8_UNORM.
#define SAMPLE_ALPHA(uv) Texture.Sample(TextureSampler, uv).r
#else
// DirectX Alpha8 is A8_UNORM and returns its sample in alpha.
#define SAMPLE_ALPHA(uv) Texture.Sample(TextureSampler, uv).a
#endif
#elif OPENGL
#define VS_SHADERMODEL vs_3_0
#define PS_SHADERMODEL ps_3_0
#define PS_OUTPUT_SEMANTIC COLOR0
#if TSC_ANDROID
#define SV_POSITION POSITION
#endif
texture Texture;
sampler TextureSampler = sampler_state
{
    Texture = <Texture>;
    MinFilter = Linear;
    MagFilter = Linear;
    MipFilter = Linear;
    AddressU = Clamp;
    AddressV = Clamp;
};
// MonoGame 3.8.6.1 maps Alpha8 to GL_LUMINANCE on DesktopGL, so luminance
// is replicated into RGB and must be read from .r (the .a component is 1).
#define SAMPLE_ALPHA(uv) tex2D(TextureSampler, uv).r
#else
#define VS_SHADERMODEL vs_4_0_level_9_1
#define PS_SHADERMODEL ps_4_0_level_9_1
#define PS_OUTPUT_SEMANTIC COLOR0
texture Texture;
sampler TextureSampler = sampler_state
{
    Texture = <Texture>;
    MinFilter = Linear;
    MagFilter = Linear;
    MipFilter = Linear;
    AddressU = Clamp;
    AddressV = Clamp;
};
// DirectX A8_UNORM samples through alpha.
#define SAMPLE_ALPHA(uv) tex2D(TextureSampler, uv).a
#endif

// Single Alpha8 atlas layout (for even video dimensions):
//   top H rows:       Y plane, W x H
//   bottom H/2 rows:  U in the left W/2 columns, V in the right W/2 columns
// Keeping all planes in one texture avoids separate sampler bindings on GL.
float4x4 MatrixTransform;
float ColorMatrix; // 0 = BT.601, 1 = BT.709, 2 = BT.2020
float FullRange;   // 0 = limited/video range, 1 = full/PC range
float DebugPlane;  // 0 = RGB, 1 = luma, 2 = U, 3 = V
float2 AtlasSize;  // packed Alpha8 atlas dimensions in texels

struct VSInput
{
    float4 Position : POSITION0;
    float4 Color : COLOR0;
    float2 TexCoord : TEXCOORD0;
};

struct VSOutput
{
    float4 Position : SV_POSITION;
    float4 Color : COLOR0;
    float2 TexCoord : TEXCOORD0;
};

#if OPENGL
struct PSInput
{
    float4 Color : COLOR0;
    float2 TexCoord : TEXCOORD0;
};
#else
struct PSInput
{
    float4 FragmentPosition : SV_POSITION;
    float4 Color : COLOR0;
    float2 TexCoord : TEXCOORD0;
};
#endif

VSOutput MainVS(VSInput input)
{
    VSOutput output;
    output.Position = mul(input.Position, MatrixTransform);
    output.Color = input.Color;
    output.TexCoord = input.TexCoord;
    return output;
}

float4 MainPS(PSInput input) : PS_OUTPUT_SEMANTIC
{
    // SpriteBatch UVs refer to the visible Y rectangle (top 2/3 of the atlas).
    // Recover normalized video coordinates before mapping into compact U/V
    // rectangles in the bottom third. Clamp chroma to texel centers so linear
    // filtering cannot bleed between the U and V regions.
    float2 videoUv = float2(input.TexCoord.x, input.TexCoord.y * 1.5f);
    float rawY = SAMPLE_ALPHA(input.TexCoord);
    float chromaWidth = AtlasSize.x * 0.5f;
    float yPlaneHeight = AtlasSize.y * (2.0f / 3.0f);
    float videoXMin = 0.5f / AtlasSize.x;
    float videoXMax = 1.0f - videoXMin;
    float videoYMin = 0.5f / yPlaneHeight;
    float videoYMax = 1.0f - videoYMin;
    float centeredVideoX = saturate((videoUv.x - videoXMin) / (videoXMax - videoXMin));
    float centeredVideoY = saturate((videoUv.y - videoYMin) / (videoYMax - videoYMin));
    float chromaY = lerp(
        (yPlaneHeight + 0.5f) / AtlasSize.y,
        (AtlasSize.y - 0.5f) / AtlasSize.y,
        centeredVideoY);
    float uMinX = 0.5f / AtlasSize.x;
    float uMaxX = (chromaWidth - 0.5f) / AtlasSize.x;
    float vMinX = (chromaWidth + 0.5f) / AtlasSize.x;
    float vMaxX = (AtlasSize.x - 0.5f) / AtlasSize.x;
    float2 uvU = float2(lerp(uMinX, uMaxX, centeredVideoX), chromaY);
    float2 uvV = float2(lerp(vMinX, vMaxX, centeredVideoX), chromaY);
    float rawU = SAMPLE_ALPHA(uvU);
    float rawV = SAMPLE_ALPHA(uvV);

    if (DebugPlane > 0.5f && DebugPlane < 1.5f)
        return float4(rawY, rawY, rawY, 1.0f) * input.Color;
    if (DebugPlane > 1.5f && DebugPlane < 2.5f)
        return float4(rawU, rawU, rawU, 1.0f) * input.Color;
    if (DebugPlane > 2.5f)
        return float4(rawV, rawV, rawV, 1.0f) * input.Color;

    float y = rawY;
    float u = rawU - (128.0f / 255.0f);
    float v = rawV - (128.0f / 255.0f);
    if (FullRange < 0.5f)
    {
        y = (y - (16.0f / 255.0f)) * (255.0f / 219.0f);
        u *= (255.0f / 224.0f);
        v *= (255.0f / 224.0f);
    }

    float3 rgb;
    if (ColorMatrix > 1.5f)
    {
        rgb.r = y + 1.4746f * v;
        rgb.g = y - 0.16455f * u - 0.57135f * v;
        rgb.b = y + 1.8814f * u;
    }
    else if (ColorMatrix > 0.5f)
    {
        rgb.r = y + 1.5748f * v;
        rgb.g = y - 0.187324f * u - 0.468124f * v;
        rgb.b = y + 1.8556f * u;
    }
    else
    {
        rgb.r = y + 1.596027f * v;
        rgb.g = y - 0.391762f * u - 0.812968f * v;
        rgb.b = y + 2.017232f * u;
    }

    return float4(saturate(rgb), 1.0f) * input.Color;
}

technique YuvVideo
{
    pass P0
    {
        VertexShader = compile VS_SHADERMODEL MainVS();
        PixelShader = compile PS_SHADERMODEL MainPS();
    }
}

struct Vertex {
    float4 position : SV_Position;
    float2 uv : TEXCOORD;
};

Vertex VertexMain(uint index : SV_VertexID) {
    Vertex output;
    output.uv = float2((index << 1) & 2, index & 2);
    output.position = float4(output.uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return output;
}

Texture2D layer : register(t0);
SamplerState linearClamp : register(s0);

float4 PixelMain(Vertex input) : SV_Target {
    // WIC's PBGRA bytes are uploaded as RGBA for compatibility with non-BGRA devices.
    float4 color = layer.Sample(linearClamp, input.uv).bgra;
    if (color.a == 0) discard;
    return color;
}

float4 PixelSRGB(Vertex input) : SV_Target {
    float4 source = PixelMain(input);
    float3 srgb = saturate(source.rgb / source.a);
    float3 linearColor = lerp(srgb / 12.92, pow((srgb + .055) / 1.055, 2.4), step(.04045, srgb));
    return float4(linearColor * source.a, source.a);
}

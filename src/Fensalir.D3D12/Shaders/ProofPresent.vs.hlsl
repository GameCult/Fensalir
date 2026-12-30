// SM 6.6 Bindless Fullscreen Triangle Vertex Shader

struct VsOut
{
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
};

VsOut main(uint vertexId : SV_VertexID)
{
    VsOut o;
    float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
    o.Uv = uv;
    o.Position = float4(uv * float2(2.0f, -2.0f) + float2(-1.0f, 1.0f), 0.0f, 1.0f);
    return o;
}

// 1.9.0: pikseloza podglądu rozmycia – każdy piksel = średnia swojego bloku (16 próbek), jak scale=…:flags=area w FFmpeg.
// Skompilowane do Pixelate.ps: fxc /T ps_2_0 /E main /Fo Pixelate.ps Pixelate.fx
sampler2D input : register(s0);
float2 cells : register(c0); // liczba bloków w poziomie i pionie

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 size = 1.0 / cells;
    float2 o = floor(uv * cells) * size;
    float4 acc = 0;
    [unroll] for (int y = 0; y < 4; y++)
        [unroll] for (int x = 0; x < 4; x++)
            acc += tex2D(input, o + size * ((float2(x, y) + 0.5) / 4.0));
    return acc / 16.0;
}

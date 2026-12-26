// 1.9.0: pikseloza podglądu rozmycia – każdy piksel = średnia swojego bloku (16 próbek), jak scale=…:flags=area w FFmpeg.
// 2.1.2: obraz wejściowy to dokładnie prostokąt rozmycia rozciągnięty na cały element; element jest większy o margines
// (bloki wokół), a bloki marginesu powielają brzegowe bloki prostokąta – jak przy konwersji, gdzie rozmycie liczone jest
// tylko z wnętrza prostokąta. Nic przezroczystego: alfa zawsze 1, więc spod rozmycia nie prześwituje ostry obraz.
// Skompilowane do Pixelate.ps: fxc /T ps_2_0 /E main /Fo Pixelate.ps Pixelate.fx
sampler2D input : register(s0);
float2 cells : register(c0); // liczba bloków elementu w poziomie i pionie (z marginesem)
float4 inner : register(c1); // margines w blokach (x, y) i liczba bloków samego prostokąta (z, w)

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 c = clamp(floor(uv * cells) - inner.xy, 0, inner.zw - 1);
    float2 size = 1.0 / inner.zw;
    float3 acc = 0;
    [unroll] for (int y = 0; y < 4; y++)
        [unroll] for (int x = 0; x < 4; x++)
            acc += tex2D(input, (c + (float2(x, y) + 0.5) / 4.0) * size).rgb;
    return float4(acc / 16.0, 1);
}

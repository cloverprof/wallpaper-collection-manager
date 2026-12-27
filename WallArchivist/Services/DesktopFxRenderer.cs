using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace WallArchivist.Services;

/// <summary>
/// Pure C# zero-dependency Direct3D 11 + DirectComposition single-pass HLSL shader renderer.
/// Uses ONLY inbox Windows 10/11 system DLLs (d3d11.dll, dcomp.dll, d3dcompiler_47.dll).
/// All COM lifetimes are deterministically managed via explicit IUnknown::Release with zero RCW leaks.
/// </summary>
internal sealed class DesktopFxRenderer : IDisposable
{
    // --- Shader Compilation & Verification Entrypoint ---
    internal const string VertexEntryPoint = "VSMain";
    internal const string PixelEntryPoint = "PSMain";
    internal const string VertexProfile = "vs_4_0";
    internal const string PixelProfile = "ps_4_0";

    /// <summary>
    /// Single-pass premultiplied-alpha HLSL shader implementing:
    /// Temperature/Tint wash, Black Point matte lift/deepen, Night Dim,
    /// Static Mist (Bottom/Top/Edges/Full), 4-octave volumetric FBM Drift Fog,
    /// 2-layer procedural Ambient Dust/Bokeh motes, smooth elliptical Vignette,
    /// sin-free 35mm hash Film Grain (static or 24fps), and CRT Scanlines.
    /// </summary>
    internal const string ShaderSource = """
cbuffer FxParams : register(b0)
{
    float4 uViewport;      // xy = width, height; z = timeSeconds; w = aspect (width / height)
    float4 uColorTone;     // x = temp [-1..1], y = tint [-1..1], z = blackPoint [-0.5..1], w = nightDim [0..0.8]
    float4 uVignette;      // x = vigStrength [0..1], y = vigRadius [0.20..0.95], z = grainStrength [0..1], w = grainScale [0.5..2.5]
    float4 uGrainScan;     // x = grainAnimated (0/1), y = scanStrength [0..1], z = scanDensity [1..4], w = reserved
    float4 uStaticFog;     // xyz = rgb [0..1], w = density [0..1]
    float4 uStaticFogGeom; // x = height [0.15..1.0], y = placement (0=Bottom,1=Top,2=Edges,3=Full), z = 0, w = 0
    float4 uDynFogColor;   // xyz = rgb [0..1], w = density [0..1]
    float4 uDynFogGeom;    // x = speed [0.1..2.0], y = scale [0.4..2.0], z = height [0.2..1.0], w = angleRad
    float4 uDustColor;     // xyz = rgb [0..1], w = density [0..1]
    float4 uDustGeom;      // x = speed [0.1..2.0], y = size [0.5..2.0], z = 0, w = 0
    float4 uScanlineColor; // xyz = rgb [0..1], w = orientation (0=H, 1=V, 2=Grid)
    float4 uScanlineAnim;  // x = flicker [0..1], y = flickerSpeed [0.2..2.5], z = 0, w = 0
};

struct VSOut
{
    float4 pos : SV_Position;
    float2 uv  : TEXCOORD0;
};

VSOut VSMain(uint id : SV_VertexID)
{
    VSOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.uv = uv;
    o.pos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
    return o;
}

// Precision-stable sin-free hash functions (safe across 4K / ultrawide coordinates)
float Hash12(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.x + p3.y) * p3.z);
}

float Hash13(float3 p3)
{
    p3 = frac(p3 * 0.1031);
    p3 += dot(p3, p3.zyx + 31.32);
    return frac((p3.x + p3.y) * p3.z);
}

float2 Hash22(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * float3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.xx + p3.yz) * p3.zy);
}

float ValueNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);

    float a = Hash12(i + float2(0.0, 0.0));
    float b = Hash12(i + float2(1.0, 0.0));
    float c = Hash12(i + float2(0.0, 1.0));
    float d = Hash12(i + float2(1.0, 1.0));

    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

// 4-octave rotated FBM to avoid axis-aligned banding
float Fbm4(float2 p)
{
    float2x2 rot = float2x2(0.80, 0.60, -0.60, 0.80);
    float v = 0.0;
    float amp = 0.50;
    v += amp * ValueNoise(p); p = mul(rot, p) * 2.03 + float2(17.1, 31.7); amp *= 0.50;
    v += amp * ValueNoise(p); p = mul(rot, p) * 2.02 + float2(11.3, 47.2); amp *= 0.50;
    v += amp * ValueNoise(p); p = mul(rot, p) * 2.01 + float2(29.4, 19.8); amp *= 0.50;
    v += amp * ValueNoise(p);
    return v;
}

float4 OverPremul(float4 dst, float3 srcRgb, float srcA)
{
    float a = saturate(srcA);
    float3 premul = saturate(srcRgb) * a;
    return float4(premul + dst.rgb * (1.0 - a), a + dst.a * (1.0 - a));
}

float EvalDustLayer(float2 aspectUv, float gridScale, float time, float speed, float sizeScale, float density, float layerSeed)
{
    float2 drift = float2(-0.045, -0.095) * (speed * time) + float2(layerSeed * 13.7, layerSeed * 7.3);
    float2 p = aspectUv * gridScale + drift;
    float2 cell = floor(p);
    float2 local = frac(p);

    float acc = 0.0;
    // Check 3x3 neighborhood so motes drift smoothly across cell borders without clipping
    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            float2 c = cell + float2(dx, dy);
            float spawn = Hash12(c + float2(layerSeed * 53.1, layerSeed * 91.7));
            float threshold = saturate(density * 0.72);
            if (spawn < threshold)
            {
                float2 rnd = Hash22(c + float2(layerSeed * 17.3, 23.9));
                float phase = rnd.x * 6.2831853 + rnd.y * 4.1;
                float2 sway = float2(
                    sin(time * speed * 0.85 + phase) * 0.22,
                    cos(time * speed * 0.65 + phase * 1.3) * 0.16);
                float2 center = float2(dx, dy) + clamp(rnd * 0.64 + 0.18 + sway, 0.08, 0.92);
                float dist = length(local - center);

                float moteRadius = (0.045 + rnd.y * 0.065) * sizeScale;
                float bokeh = smoothstep(moteRadius, moteRadius * 0.12, dist);
                float twinkle = 0.55 + 0.45 * sin(time * (1.1 + rnd.x * 1.4) + phase);
                float intensity = bokeh * bokeh * twinkle * (0.45 + 0.55 * rnd.x);
                acc = max(acc, intensity);
            }
        }
    }
    return acc;
}

float4 PSMain(VSOut input) : SV_Target
{
    float2 uv = input.uv;
    float2 pixelPos = input.pos.xy;
    float time = uViewport.z;
    float aspect = max(0.25, uViewport.w);

    float4 acc = float4(0.0, 0.0, 0.0, 0.0);

    // 1. Temperature optical wash (cool moonlight blue <-> warm golden amber)
    float temp = uColorTone.x;
    if (abs(temp) > 0.001)
    {
        float3 tempRgb = temp > 0.0
            ? float3(1.00, 0.72, 0.36)
            : float3(0.30, 0.56, 1.00);
        acc = OverPremul(acc, tempRgb, abs(temp) * 0.16);
    }

    // 2. Tint optical wash (emerald/cyan <-> rose/magenta)
    float tint = uColorTone.y;
    if (abs(tint) > 0.001)
    {
        float3 tintRgb = tint > 0.0
            ? float3(0.96, 0.44, 0.74)
            : float3(0.28, 0.84, 0.70);
        acc = OverPremul(acc, tintRgb, abs(tint) * 0.12);
    }

    // 3. Black Point / Matte Fade lift (+0..1) or Dark Deepening (-0.5..0)
    float bp = uColorTone.z;
    if (bp > 0.001)
    {
        acc = OverPremul(acc, float3(0.135, 0.140, 0.155), bp * 0.24);
    }
    else if (bp < -0.001)
    {
        acc = OverPremul(acc, float3(0.0, 0.0, 0.0), abs(bp) * 0.36);
    }

    // 4. Night Dim eye-care neutral veil
    float nightDim = uColorTone.w;
    if (nightDim > 0.001)
    {
        acc = OverPremul(acc, float3(0.018, 0.020, 0.028), nightDim * 0.88);
    }

    // 5. Static Mist (Bottom / Top / Edges / Full smooth hermite gradient)
    float staticFogDens = uStaticFog.w;
    if (staticFogDens > 0.001)
    {
        float fogH = max(0.15, uStaticFogGeom.x);
        int placement = (int)(uStaticFogGeom.y + 0.5);
        float mask = 0.0;
        if (placement == 0)
        {
            float m = smoothstep(fogH, 0.0, 1.0 - uv.y);
            mask = m * m * (0.65 + 0.35 * m);
        }
        else if (placement == 1)
        {
            float m = smoothstep(fogH, 0.0, uv.y);
            mask = m * m * (0.65 + 0.35 * m);
        }
        else if (placement == 2)
        {
            float2 c = (uv - 0.5) * 2.0;
            float edgeDist = max(abs(c.x), abs(c.y));
            float radial = length(c) * 0.82;
            float border = lerp(edgeDist, radial, 0.55);
            mask = smoothstep(1.0 - fogH * 0.85, 1.08, border);
        }
        else
        {
            mask = 0.58 + 0.42 * smoothstep(0.0, 1.0, uv.y);
        }
        acc = OverPremul(acc, uStaticFog.rgb, staticFogDens * 0.62 * mask);
    }

    // 6. Dynamic Volumetric FBM Drift Fog (4-octave dual-drift billowing mist)
    float dynFogDens = uDynFogColor.w;
    if (dynFogDens > 0.001)
    {
        float speed = uDynFogGeom.x;
        float scale = max(0.4, uDynFogGeom.y);
        float dynH = max(0.20, uDynFogGeom.z);
        float angle = uDynFogGeom.w;

        float2 dir = float2(cos(angle), sin(angle));
        float2 aspectUv = float2(uv.x * aspect, uv.y);
        float freq = 2.4 / scale;

        float2 flowA = aspectUv * freq - dir * (time * speed * 0.085);
        float2 flowB = aspectUv * (freq * 1.65) - dir * (time * speed * 0.14) + float2(7.3, -4.1);
        float nA = Fbm4(flowA);
        float nB = Fbm4(flowB + float2(nA * 0.45, -nA * 0.30));
        float clouds = smoothstep(0.22, 0.82, nA * 0.62 + nB * 0.38);

        float vMask = smoothstep(dynH, 0.0, 1.0 - uv.y);
        vMask = vMask * (0.45 + 0.55 * vMask);
        // Gentle horizontal vignette softness at extreme edges
        float hSoft = 0.82 + 0.18 * sin(saturate(uv.x) * 3.14159265);
        float fogAlpha = dynFogDens * 0.66 * clouds * vMask * hSoft;
        acc = OverPremul(acc, uDynFogColor.rgb, fogAlpha);
    }

    // 7. Ambient Dust / Bokeh Motes (2-layer procedural cell-grid parallax particles)
    float dustDens = uDustColor.w;
    if (dustDens > 0.001)
    {
        float dustSpeed = uDustGeom.x;
        float dustSize = uDustGeom.y;
        float2 aspectUv = float2(uv.x * aspect, uv.y);

        float farLayer = EvalDustLayer(aspectUv, 14.0, time, dustSpeed * 0.65, dustSize * 0.78, dustDens, 1.0);
        float nearLayer = EvalDustLayer(aspectUv, 7.5, time, dustSpeed * 1.15, dustSize * 1.10, dustDens, 2.0);
        float mote = saturate(farLayer * 0.55 + nearLayer * 0.85);
        if (mote > 0.001)
        {
            float dustAlpha = mote * (0.45 + 0.45 * dustDens);
            acc = OverPremul(acc, uDustColor.rgb, dustAlpha);
        }
    }

    // 8. Smooth Elliptical Vignette
    float vigStrength = uVignette.x;
    if (vigStrength > 0.001)
    {
        float vigRadius = clamp(uVignette.y, 0.20, 0.95);
        float2 centered = (uv - 0.5) * float2(lerp(1.0, aspect, 0.22), 1.0);
        float dist = length(centered) * 1.41421356;
        float vig = smoothstep(vigRadius, vigRadius + 0.52, dist);
        acc = OverPremul(acc, float3(0.010, 0.010, 0.015), vig * vigStrength * 0.78);
    }

    // 9. Authentic 35mm Hash-Based Film Grain (static or 24fps cinema shutter)
    float grainStrength = uVignette.z;
    if (grainStrength > 0.001)
    {
        float grainPx = max(1.0, uVignette.w * 1.25);
        float2 grainCell = floor(pixelPos / grainPx);
        float shutter = uGrainScan.x > 0.5 ? floor(time * 24.0) : 1.0;
        float h = Hash13(float3(grainCell, shutter * 0.37 + 1.0));
        float centered = h - 0.5;
        float3 grainRgb = centered >= 0.0 ? float3(0.95, 0.94, 0.91) : float3(0.03, 0.03, 0.04);
        float grainA = abs(centered) * grainStrength * 0.34;
        acc = OverPremul(acc, grainRgb, grainA);
    }

    // 10. CRT / Terminal Scanlines (Horizontal / Vertical / Grid + optional Amadeus dynamic flicker)
    float scanStrength = uGrainScan.y;
    if (scanStrength > 0.001)
    {
        float pitch = max(1.0, uGrainScan.z);
        float orient = uScanlineColor.w;
        float3 scanRgb = uScanlineColor.rgb;
        float scanLum = dot(scanRgb, float3(0.299, 0.587, 0.114));
        bool isDarkScan = scanLum < 0.12;

        float waveH = 0.5 - 0.5 * sin(pixelPos.y * (3.14159265 / pitch));
        float waveV = 0.5 - 0.5 * sin(pixelPos.x * (3.14159265 / pitch));
        float troughH = pow(saturate(waveH), 1.35);
        float troughV = pow(saturate(waveV), 1.35);
        float pattern = orient > 1.5 ? max(troughH, troughV)
            : (orient > 0.5 ? troughV : troughH);

        float alpha = pattern * scanStrength * (isDarkScan ? 0.42 : 0.28);
        float flicker = uScanlineAnim.x;
        if (flicker > 0.001)
        {
            float speed = clamp(uScanlineAnim.y, 0.2, 2.5);
            float tStep = floor(time * 12.0 * speed);
            bool verticalOnly = orient > 0.5 && orient < 1.5;
            float axisCoord = verticalOnly ? pixelPos.x : pixelPos.y;
            float crossCoord = verticalOnly ? pixelPos.y : pixelPos.x;
            float bandIdx = floor(axisCoord / max(2.0, pitch * 2.0));
            float bandHash = Hash12(float2(bandIdx * 1.13 + 7.1, tStep * 0.71));
            float pulse = 0.78 + 0.44 * bandHash;
            alpha = saturate(alpha * lerp(1.0, pulse, flicker));

            float burstSeed = Hash12(float2(floor(axisCoord / max(3.0, pitch * 3.0)), tStep * 1.37 + 19.4));
            float burstMask = smoothstep(0.955 - 0.075 * flicker, 0.995, burstSeed);
            float dashHash = Hash12(float2(floor(crossCoord / 48.0), tStep * 2.11 + bandIdx * 0.37));
            float dashMask = smoothstep(0.25, 0.65, dashHash);
            float streakA = burstMask * dashMask * flicker * scanStrength * 0.38;
            float3 streakRgb = isDarkScan ? float3(0.76, 0.94, 0.88) : lerp(scanRgb, float3(1.0, 1.0, 1.0), 0.35);

            acc = OverPremul(acc, scanRgb, saturate(alpha));
            acc = OverPremul(acc, streakRgb, saturate(streakA));
        }
        else
        {
            acc = OverPremul(acc, scanRgb, saturate(alpha));
        }
    }

    // Strictly enforce valid premultiplied-alpha invariant for DirectComposition (0 <= rgb <= a <= 1)
    acc.a = saturate(acc.a);
    acc.rgb = min(saturate(acc.rgb), acc.aaa);
    return acc;
}
""";

    private const uint D3DCOMPILE_ENABLE_STRICTNESS = 1u << 11;
    private const uint D3DCOMPILE_OPTIMIZATION_LEVEL3 = 1u << 15;

    private const uint D3D_DRIVER_TYPE_HARDWARE = 1;
    private const uint D3D_DRIVER_TYPE_WARP = 5;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;

    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const uint DXGI_USAGE_RENDER_TARGET_OUTPUT = 0x20;
    private const uint DXGI_SCALING_STRETCH = 0;
    private const uint DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL = 3;
    private const uint DXGI_ALPHA_MODE_PREMULTIPLIED = 1;
    private const uint DCOMPOSITION_BITMAP_INTERPOLATION_MODE_LINEAR = 1;
    private const double CrispEffectEpsilon = 0.01;

    private const uint D3D11_USAGE_DYNAMIC = 2;
    private const uint D3D11_BIND_CONSTANT_BUFFER = 4;
    private const uint D3D11_CPU_ACCESS_WRITE = 0x10000;
    private const uint D3D11_MAP_WRITE_DISCARD = 4;
    private const uint D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST = 4;

    internal const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
    internal const int DXGI_ERROR_DEVICE_HUNG = unchecked((int)0x887A0006);
    internal const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);

    private static readonly uint[] FeatureLevels = [0xb100, 0xb000, 0xa100, 0xa000];
    private static readonly float[] ClearTransparent = [0f, 0f, 0f, 0f];

    private static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IID_IDXGIFactory2 = new("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid IID_IDCompositionDevice = new("C37EA93A-E7AA-450D-B16F-9746CB0407F3");

    private static byte[]? _cachedVsBytecode;
    private static byte[]? _cachedPsBytecode;
    private static readonly object ShaderCacheGate = new();

    private nint _d3dDevice;
    private nint _d3dContext;
    private nint _dxgiDevice;
    private nint _dxgiFactory2;
    private nint _dcompDevice;
    private nint _vertexShader;
    private nint _pixelShader;
    private nint _constantBuffer;

    private readonly float[] _cbScratch = new float[48]; // 12 float4s = 192 bytes
    private string? _cachedStaticFogHex, _cachedDynamicFogHex, _cachedDustHex;
    private (float R, float G, float B) _cachedStaticFogRgb, _cachedDynamicFogRgb, _cachedDustRgb;
    private readonly Dictionary<nint, SurfaceSlot> _surfaces = new();
    private HotPathDelegates? _hotPath;
    private bool _deviceLost;
    private bool _disposed;
    private int _deviceGeneration;

    private sealed class HotPathDelegates
    {
        public required ComCall.D3DMapFn Map;
        public required ComCall.D3DUnmapFn Unmap;
        public required ComCall.D3DOMSetRenderTargetsFn OMSetRenderTargets;
        public required ComCall.D3DClearRtvFn ClearRtv;
        public required ComCall.D3DRSSetViewportsFn RSSetViewports;
        public required ComCall.D3DIASetInputLayoutFn IASetInputLayout;
        public required ComCall.D3DIASetPrimitiveTopologyFn IASetPrimitiveTopology;
        public required ComCall.D3DSetShaderFn VSSetShader;
        public required ComCall.D3DSetShaderFn PSSetShader;
        public required ComCall.D3DPSSetConstantBuffersFn PSSetConstantBuffers;
        public required ComCall.D3DDrawFn Draw;
        public required ComCall.DCompCommitFn DCompCommit;
    }

    private sealed class SurfaceSlot
    {
        public nint Hwnd;
        public int Width;
        public int Height;
        public float ScaleX = 1f;
        public float ScaleY = 1f;
        public bool TransformInitialized;
        public nint SwapChain;
        public nint RenderTargetView;
        public nint DCompTarget;
        public nint DCompVisual;
        public ComCall.DxgiPresentFn? Present;
        public bool IsContentBound;
    }

    internal bool IsInitialized => _d3dDevice != 0 && !_deviceLost && !_disposed;

    internal int DeviceGeneration => Volatile.Read(ref _deviceGeneration);

    internal bool HasActiveDeviceHandles =>
        !_disposed
        && !_deviceLost
        && _d3dDevice != 0
        && _d3dContext != 0
        && _dxgiFactory2 != 0
        && _dcompDevice != 0;

    /// <summary>
    /// Returns true ONLY when the active profile contains purely soft atmospheric/color effects
    /// (zero film grain, zero CRT scanlines, and zero crisp dust/bokeh motes).
    /// Any crisp pixel or particle effect immediately requires full 1.0x native resolution.
    /// </summary>
    internal static bool CanUseHalfResolution(WallpaperFxProfile? profile)
    {
        if (profile is null || !profile.IsActive)
            return false;

        return profile.GrainStrength <= CrispEffectEpsilon
            && profile.ScanlineStrength <= CrispEffectEpsilon
            && profile.DustDensity <= CrispEffectEpsilon;
    }

    internal static (int SurfaceWidth, int SurfaceHeight, bool IsHalfRes) ResolveRenderSurfaceSize(
        int monitorWidth,
        int monitorHeight,
        WallpaperFxProfile? profile)
    {
        int safeW = Math.Max(1, monitorWidth);
        int safeH = Math.Max(1, monitorHeight);
        if (CanUseHalfResolution(profile) && safeW >= 2 && safeH >= 2)
        {
            return (Math.Max(1, (safeW + 1) / 2), Math.Max(1, (safeH + 1) / 2), true);
        }
        return (safeW, safeH, false);
    }

    /// <summary>
    /// Compiles the embedded vertex &amp; pixel HLSL shaders using inbox d3dcompiler_47.dll.
    /// Used both at runtime (cached once) and by unit tests to guarantee 0 HLSL syntax/type errors.
    /// </summary>
    internal static bool TryCompileShaders(out byte[] vertexBytecode, out byte[] pixelBytecode, out string? error)
    {
        lock (ShaderCacheGate)
        {
            if (_cachedVsBytecode is not null && _cachedPsBytecode is not null)
            {
                vertexBytecode = _cachedVsBytecode;
                pixelBytecode = _cachedPsBytecode;
                error = null;
                return true;
            }
        }

        byte[] sourceBytes = Encoding.UTF8.GetBytes(ShaderSource);
        if (!CompileSingleShader(sourceBytes, VertexEntryPoint, VertexProfile, out var vs, out error))
        {
            vertexBytecode = [];
            pixelBytecode = [];
            return false;
        }

        if (!CompileSingleShader(sourceBytes, PixelEntryPoint, PixelProfile, out var ps, out error))
        {
            vertexBytecode = [];
            pixelBytecode = [];
            return false;
        }

        lock (ShaderCacheGate)
        {
            _cachedVsBytecode = vs;
            _cachedPsBytecode = ps;
        }

        vertexBytecode = vs;
        pixelBytecode = ps;
        error = null;
        return true;
    }

    /// <summary>
    /// Lightweight GPU pipeline self-test (creates D3D11 device, compiles &amp; creates VS/PS/CB, creates DComp device &amp; visual, and disposes cleanly).
    /// Safe to run in unit tests without creating any desktop window.
    /// </summary>
    internal static bool RunOffscreenPipelineSelfTest(out string? diagnostic)
    {
        using var renderer = new DesktopFxRenderer();
        if (!renderer.EnsureDevice(out diagnostic))
            return false;

        nint visual = 0;
        try
        {
            int hr = ComCall.DCompCreateVisual(renderer._dcompDevice, out visual);
            if (hr < 0 || visual == 0)
            {
                diagnostic = $"IDCompositionDevice::CreateVisual failed (0x{hr:X8}).";
                return false;
            }
            hr = ComCall.DCompVisualSetBitmapInterpolationMode(visual, DCOMPOSITION_BITMAP_INTERPOLATION_MODE_LINEAR);
            if (hr < 0)
            {
                diagnostic = $"IDCompositionVisual::SetBitmapInterpolationMode failed (0x{hr:X8}).";
                return false;
            }
            var scale2x = new D2D_MATRIX_3X2_F { M11 = 2f, M22 = 2f };
            hr = ComCall.DCompVisualSetTransform(visual, ref scale2x);
            if (hr < 0)
            {
                diagnostic = $"IDCompositionVisual::SetTransform(2x) failed (0x{hr:X8}).";
                return false;
            }
            var identity = new D2D_MATRIX_3X2_F { M11 = 1f, M22 = 1f };
            hr = ComCall.DCompVisualSetTransform(visual, ref identity);
            if (hr < 0)
            {
                diagnostic = $"IDCompositionVisual::SetTransform(1x) failed (0x{hr:X8}).";
                return false;
            }
            hr = ComCall.DCompVisualSetContent(visual, 0);
            if (hr < 0)
            {
                diagnostic = $"IDCompositionVisual::SetContent(null) failed (0x{hr:X8}).";
                return false;
            }
            hr = ComCall.DCompCommit(renderer._dcompDevice);
            if (hr < 0)
            {
                diagnostic = $"IDCompositionDevice::Commit failed (0x{hr:X8}).";
                return false;
            }
            diagnostic = null;
            return true;
        }
        finally
        {
            ComCall.SafeRelease(ref visual);
        }
    }

    internal bool EnsureDevice(out string? error)
    {
        error = null;
        if (_disposed)
        {
            error = "Renderer is disposed.";
            return false;
        }
        if (_d3dDevice != 0 && !_deviceLost)
            return true;

        ReleaseDeviceResources();

        if (!TryCompileShaders(out byte[] vsBytes, out byte[] psBytes, out error))
            return false;

        int hr = D3D11CreateDevice(
            0,
            D3D_DRIVER_TYPE_HARDWARE,
            0,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            FeatureLevels,
            (uint)FeatureLevels.Length,
            D3D11_SDK_VERSION,
            out _d3dDevice,
            out _,
            out _d3dContext);

        if (hr < 0 || _d3dDevice == 0)
        {
            hr = D3D11CreateDevice(
                0,
                D3D_DRIVER_TYPE_WARP,
                0,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                FeatureLevels,
                (uint)FeatureLevels.Length,
                D3D11_SDK_VERSION,
                out _d3dDevice,
                out _,
                out _d3dContext);
        }

        if (hr < 0 || _d3dDevice == 0 || _d3dContext == 0)
        {
            error = $"D3D11CreateDevice failed (0x{hr:X8}).";
            ReleaseDeviceResources();
            return false;
        }

        Guid iidDxgiDev = IID_IDXGIDevice;
        hr = ComCall.QueryInterface(_d3dDevice, ref iidDxgiDev, out _dxgiDevice);
        if (hr < 0 || _dxgiDevice == 0)
        {
            error = $"QueryInterface(IDXGIDevice) failed (0x{hr:X8}).";
            ReleaseDeviceResources();
            return false;
        }

        nint adapter = 0;
        try
        {
            hr = ComCall.DxgiDeviceGetAdapter(_dxgiDevice, out adapter);
            if (hr < 0 || adapter == 0)
            {
                error = $"IDXGIDevice::GetAdapter failed (0x{hr:X8}).";
                ReleaseDeviceResources();
                return false;
            }

            Guid iidFactory2 = IID_IDXGIFactory2;
            hr = ComCall.DxgiObjectGetParent(adapter, ref iidFactory2, out _dxgiFactory2);
            if (hr < 0 || _dxgiFactory2 == 0)
            {
                error = $"IDXGIAdapter::GetParent(IDXGIFactory2) failed (0x{hr:X8}).";
                ReleaseDeviceResources();
                return false;
            }
        }
        finally
        {
            ComCall.SafeRelease(ref adapter);
        }

        Guid iidDComp = IID_IDCompositionDevice;
        hr = DCompositionCreateDevice(_dxgiDevice, ref iidDComp, out _dcompDevice);
        if (hr < 0 || _dcompDevice == 0)
        {
            error = $"DCompositionCreateDevice failed (0x{hr:X8}).";
            ReleaseDeviceResources();
            return false;
        }

        GCHandle vsPin = GCHandle.Alloc(vsBytes, GCHandleType.Pinned);
        try
        {
            hr = ComCall.D3DCreateVertexShader(_d3dDevice, vsPin.AddrOfPinnedObject(), (nuint)vsBytes.Length, 0, out _vertexShader);
        }
        finally { vsPin.Free(); }

        if (hr < 0 || _vertexShader == 0)
        {
            error = $"CreateVertexShader failed (0x{hr:X8}).";
            ReleaseDeviceResources();
            return false;
        }

        GCHandle psPin = GCHandle.Alloc(psBytes, GCHandleType.Pinned);
        try
        {
            hr = ComCall.D3DCreatePixelShader(_d3dDevice, psPin.AddrOfPinnedObject(), (nuint)psBytes.Length, 0, out _pixelShader);
        }
        finally { psPin.Free(); }

        if (hr < 0 || _pixelShader == 0)
        {
            error = $"CreatePixelShader failed (0x{hr:X8}).";
            ReleaseDeviceResources();
            return false;
        }

        var cbDesc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(_cbScratch.Length * sizeof(float)),
            Usage = D3D11_USAGE_DYNAMIC,
            BindFlags = D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = D3D11_CPU_ACCESS_WRITE,
            MiscFlags = 0,
            StructureByteStride = 0
        };
        hr = ComCall.D3DCreateBuffer(_d3dDevice, ref cbDesc, 0, out _constantBuffer);
        if (hr < 0 || _constantBuffer == 0)
        {
            error = $"CreateBuffer(FxParams) failed (0x{hr:X8}).";
            ReleaseDeviceResources();
            return false;
        }

        _hotPath = new HotPathDelegates
        {
            Map = ComCall.GetSlot<ComCall.D3DMapFn>(_d3dContext, 14),
            Unmap = ComCall.GetSlot<ComCall.D3DUnmapFn>(_d3dContext, 15),
            OMSetRenderTargets = ComCall.GetSlot<ComCall.D3DOMSetRenderTargetsFn>(_d3dContext, 33),
            ClearRtv = ComCall.GetSlot<ComCall.D3DClearRtvFn>(_d3dContext, 50),
            RSSetViewports = ComCall.GetSlot<ComCall.D3DRSSetViewportsFn>(_d3dContext, 44),
            IASetInputLayout = ComCall.GetSlot<ComCall.D3DIASetInputLayoutFn>(_d3dContext, 17),
            IASetPrimitiveTopology = ComCall.GetSlot<ComCall.D3DIASetPrimitiveTopologyFn>(_d3dContext, 24),
            VSSetShader = ComCall.GetSlot<ComCall.D3DSetShaderFn>(_d3dContext, 11),
            PSSetShader = ComCall.GetSlot<ComCall.D3DSetShaderFn>(_d3dContext, 9),
            PSSetConstantBuffers = ComCall.GetSlot<ComCall.D3DPSSetConstantBuffersFn>(_d3dContext, 16),
            Draw = ComCall.GetSlot<ComCall.D3DDrawFn>(_d3dContext, 13),
            DCompCommit = ComCall.GetSlot<ComCall.DCompCommitFn>(_dcompDevice, 3)
        };

        _deviceLost = false;
        return true;
    }

    /// <summary>
    /// Renders one single-pass frame for <paramref name="hwnd"/> at (<paramref name="width"/> x <paramref name="height"/>).
    /// Returns false if device was lost or surface failed (caller can retry safely).
    /// </summary>
    internal bool RenderFrame(nint hwnd, int width, int height, WallpaperFxProfile profile, float timeSeconds)
    {
        if (_disposed || hwnd == 0 || width <= 0 || height <= 0) return false;
        if (!EnsureDevice(out string? initErr))
        {
            Debug.WriteLine($"DesktopFxRenderer.EnsureDevice failed: {initErr}");
            return false;
        }

        var (surfaceWidth, surfaceHeight, _) = ResolveRenderSurfaceSize(width, height, profile);
        if (!EnsureSurface(hwnd, surfaceWidth, surfaceHeight, width, height, out var slot))
            return false;

        if (!slot.IsContentBound)
        {
            int bindHr = ComCall.DCompVisualSetContent(slot.DCompVisual, slot.SwapChain);
            if (bindHr < 0)
            {
                HandlePotentialDeviceLoss(bindHr);
                return false;
            }
            slot.IsContentBound = true;
        }

        FillConstantBuffer(surfaceWidth, surfaceHeight, width, height, profile, timeSeconds);

        var hot = _hotPath!;
        int hr = hot.Map(_d3dContext, _constantBuffer, 0, D3D11_MAP_WRITE_DISCARD, 0, out var mapped);
        if (hr < 0 || mapped.pData == 0)
        {
            HandlePotentialDeviceLoss(hr);
            return false;
        }
        try
        {
            Marshal.Copy(_cbScratch, 0, mapped.pData, _cbScratch.Length);
        }
        finally
        {
            hot.Unmap(_d3dContext, _constantBuffer, 0);
        }

        nint rtv = slot.RenderTargetView;
        hot.OMSetRenderTargets(_d3dContext, 1, ref rtv, 0);
        hot.ClearRtv(_d3dContext, rtv, ClearTransparent);

        var viewport = new D3D11_VIEWPORT
        {
            TopLeftX = 0f,
            TopLeftY = 0f,
            Width = surfaceWidth,
            Height = surfaceHeight,
            MinDepth = 0f,
            MaxDepth = 1f
        };
        hot.RSSetViewports(_d3dContext, 1, ref viewport);
        hot.IASetInputLayout(_d3dContext, 0);
        hot.IASetPrimitiveTopology(_d3dContext, D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        hot.VSSetShader(_d3dContext, _vertexShader, 0, 0);
        hot.PSSetShader(_d3dContext, _pixelShader, 0, 0);
        nint cb = _constantBuffer;
        hot.PSSetConstantBuffers(_d3dContext, 0, 1, ref cb);
        hot.Draw(_d3dContext, 3, 0);

        hr = slot.Present!(slot.SwapChain, 0, 0);
        if (hr < 0)
        {
            HandlePotentialDeviceLoss(hr);
            return false;
        }

        hr = hot.DCompCommit(_dcompDevice);
        if (hr < 0)
        {
            HandlePotentialDeviceLoss(hr);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Detaches swapchain content from the DirectComposition visual so the overlay is 100% transparent
    /// without keeping active GPU work.
    /// </summary>
    internal void ClearSurface(nint hwnd)
    {
        if (_disposed || hwnd == 0 || !_surfaces.TryGetValue(hwnd, out var slot))
            return;

        if (slot.IsContentBound && slot.DCompVisual != 0 && _dcompDevice != 0)
        {
            _ = ComCall.DCompVisualSetContent(slot.DCompVisual, 0);
            _ = ComCall.DCompCommit(_dcompDevice);
            slot.IsContentBound = false;
        }
    }

    internal void DestroySurface(nint hwnd)
    {
        if (hwnd == 0 || !_surfaces.Remove(hwnd, out var slot))
            return;
        ReleaseSurface(slot);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseDeviceResources();
    }

    internal bool TryEnsureSurface(nint hwnd, int surfaceWidth, int surfaceHeight, int monitorWidth, int monitorHeight) =>
        EnsureSurface(hwnd, surfaceWidth, surfaceHeight, monitorWidth, monitorHeight, out _);

    private bool EnsureSurface(nint hwnd, int surfaceWidth, int surfaceHeight, int monitorWidth, int monitorHeight, out SurfaceSlot slot)
    {
        if (!HasActiveDeviceHandles)
        {
            slot = null!;
            return false;
        }

        float targetScaleX = (float)monitorWidth / Math.Max(1, surfaceWidth);
        float targetScaleY = (float)monitorHeight / Math.Max(1, surfaceHeight);

        if (_surfaces.TryGetValue(hwnd, out var existing))
        {
            if (existing.Width == surfaceWidth && existing.Height == surfaceHeight && existing.RenderTargetView != 0)
            {
                if (!ApplyVisualScaleIfNeeded(existing, targetScaleX, targetScaleY))
                {
                    slot = existing;
                    return false;
                }
                slot = existing;
                return true;
            }

            if (ResizeSurface(existing, surfaceWidth, surfaceHeight))
            {
                if (!ApplyVisualScaleIfNeeded(existing, targetScaleX, targetScaleY))
                {
                    slot = existing;
                    return false;
                }
                slot = existing;
                return true;
            }

            // ResizeSurface may have hit DXGI_ERROR_DEVICE_REMOVED/RESET/HUNG and called
            // ReleaseDeviceResources(), zeroing _dxgiFactory2/_d3dDevice. Abort cleanly so the
            // caller triggers EnsureDevice rebuild instead of dereferencing a null COM pointer.
            if (!HasActiveDeviceHandles)
            {
                slot = existing;
                return false;
            }

            _surfaces.Remove(hwnd);
            ReleaseSurface(existing);
        }

        if (!HasActiveDeviceHandles)
        {
            slot = null!;
            return false;
        }

        slot = new SurfaceSlot { Hwnd = hwnd, Width = surfaceWidth, Height = surfaceHeight };
        var scDesc = new DXGI_SWAP_CHAIN_DESC1
        {
            Width = (uint)surfaceWidth,
            Height = (uint)surfaceHeight,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            Stereo = 0,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT,
            BufferCount = 2,
            Scaling = DXGI_SCALING_STRETCH,
            SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
            AlphaMode = DXGI_ALPHA_MODE_PREMULTIPLIED,
            Flags = 0
        };

        int hr = ComCall.DxgiCreateSwapChainForComposition(_dxgiFactory2, _d3dDevice, ref scDesc, 0, out slot.SwapChain);
        if (hr < 0 || slot.SwapChain == 0)
        {
            HandlePotentialDeviceLoss(hr);
            ReleaseSurface(slot);
            return false;
        }

        if (!CreateBackBufferRtv(slot))
        {
            ReleaseSurface(slot);
            return false;
        }

        hr = ComCall.DCompCreateTargetForHwnd(_dcompDevice, hwnd, true, out slot.DCompTarget);
        if (hr < 0 || slot.DCompTarget == 0)
        {
            HandlePotentialDeviceLoss(hr);
            ReleaseSurface(slot);
            return false;
        }

        hr = ComCall.DCompCreateVisual(_dcompDevice, out slot.DCompVisual);
        if (hr < 0 || slot.DCompVisual == 0)
        {
            HandlePotentialDeviceLoss(hr);
            ReleaseSurface(slot);
            return false;
        }

        hr = ComCall.DCompVisualSetBitmapInterpolationMode(slot.DCompVisual, DCOMPOSITION_BITMAP_INTERPOLATION_MODE_LINEAR);
        if (hr < 0)
        {
            HandlePotentialDeviceLoss(hr);
            ReleaseSurface(slot);
            return false;
        }

        if (!ApplyVisualScaleIfNeeded(slot, targetScaleX, targetScaleY))
        {
            ReleaseSurface(slot);
            return false;
        }

        hr = ComCall.DCompVisualSetContent(slot.DCompVisual, slot.SwapChain);
        if (hr < 0)
        {
            HandlePotentialDeviceLoss(hr);
            ReleaseSurface(slot);
            return false;
        }
        slot.IsContentBound = true;

        hr = ComCall.DCompTargetSetRoot(slot.DCompTarget, slot.DCompVisual);
        if (hr < 0)
        {
            HandlePotentialDeviceLoss(hr);
            ReleaseSurface(slot);
            return false;
        }

        slot.Present = ComCall.GetSlot<ComCall.DxgiPresentFn>(slot.SwapChain, 8);
        _surfaces[hwnd] = slot;
        return true;
    }

    private bool ApplyVisualScaleIfNeeded(SurfaceSlot slot, float scaleX, float scaleY)
    {
        if (slot.DCompVisual == 0) return false;
        if (slot.TransformInitialized
            && Math.Abs(slot.ScaleX - scaleX) <= 0.0001f
            && Math.Abs(slot.ScaleY - scaleY) <= 0.0001f)
        {
            return true;
        }

        var matrix = new D2D_MATRIX_3X2_F
        {
            M11 = scaleX,
            M12 = 0f,
            M21 = 0f,
            M22 = scaleY,
            Dx = 0f,
            Dy = 0f
        };
        int hr = ComCall.DCompVisualSetTransform(slot.DCompVisual, ref matrix);
        if (hr < 0)
        {
            HandlePotentialDeviceLoss(hr);
            return false;
        }

        slot.ScaleX = scaleX;
        slot.ScaleY = scaleY;
        slot.TransformInitialized = true;
        return true;
    }

    private bool ResizeSurface(SurfaceSlot slot, int width, int height)
    {
        if (_d3dContext == 0 || slot.SwapChain == 0) return false;

        nint zero = 0;
        ComCall.D3DOMSetRenderTargets(_d3dContext, 0, ref zero, 0);
        ComCall.SafeRelease(ref slot.RenderTargetView);

        int hr = ComCall.DxgiResizeBuffers(slot.SwapChain, 2, (uint)width, (uint)height, DXGI_FORMAT_B8G8R8A8_UNORM, 0);
        if (hr < 0)
        {
            HandlePotentialDeviceLoss(hr);
            return false;
        }

        slot.Width = width;
        slot.Height = height;
        return CreateBackBufferRtv(slot);
    }

    private bool CreateBackBufferRtv(SurfaceSlot slot)
    {
        if (_d3dDevice == 0 || slot.SwapChain == 0) return false;

        nint backBuffer = 0;
        try
        {
            Guid iidTex2D = IID_ID3D11Texture2D;
            int hr = ComCall.DxgiGetBuffer(slot.SwapChain, 0, ref iidTex2D, out backBuffer);
            if (hr < 0 || backBuffer == 0)
            {
                HandlePotentialDeviceLoss(hr);
                return false;
            }

            hr = ComCall.D3DCreateRenderTargetView(_d3dDevice, backBuffer, 0, out slot.RenderTargetView);
            if (hr < 0 || slot.RenderTargetView == 0)
            {
                HandlePotentialDeviceLoss(hr);
                return false;
            }

            return true;
        }
        finally
        {
            ComCall.SafeRelease(ref backBuffer);
        }
    }

    private void FillConstantBuffer(int surfaceWidth, int surfaceHeight, int monitorWidth, int monitorHeight, WallpaperFxProfile p, float timeSeconds)
    {
        float w = Math.Max(1, surfaceWidth);
        float h = Math.Max(1, surfaceHeight);
        float monW = Math.Max(1, monitorWidth);
        float monH = Math.Max(1, monitorHeight);
        if (!string.Equals(_cachedStaticFogHex, p.StaticFogColorHex, StringComparison.Ordinal))
        {
            _cachedStaticFogHex = p.StaticFogColorHex;
            _cachedStaticFogRgb = WallpaperFxProfile.ParseColorFloat3(p.StaticFogColorHex, WallpaperFxProfile.DefaultStaticFogColorHex);
        }
        if (!string.Equals(_cachedDynamicFogHex, p.DynamicFogColorHex, StringComparison.Ordinal))
        {
            _cachedDynamicFogHex = p.DynamicFogColorHex;
            _cachedDynamicFogRgb = WallpaperFxProfile.ParseColorFloat3(p.DynamicFogColorHex, WallpaperFxProfile.DefaultDynamicFogColorHex);
        }
        if (!string.Equals(_cachedDustHex, p.DustColorHex, StringComparison.Ordinal))
        {
            _cachedDustHex = p.DustColorHex;
            _cachedDustRgb = WallpaperFxProfile.ParseColorFloat3(p.DustColorHex, WallpaperFxProfile.DefaultDustColorHex);
        }
        var (sfR, sfG, sfB) = _cachedStaticFogRgb;
        var (dfR, dfG, dfB) = _cachedDynamicFogRgb;
        var (duR, duG, duB) = _cachedDustRgb;

        // uViewport (0..3) — keep exact monitor aspect ratio even when rendering soft FX at 0.5x surface resolution
        _cbScratch[0] = w;
        _cbScratch[1] = h;
        _cbScratch[2] = timeSeconds;
        _cbScratch[3] = monW / monH;

        // uColorTone (4..7)
        _cbScratch[4] = (float)(p.Temperature / 100.0);
        _cbScratch[5] = (float)(p.Tint / 100.0);
        _cbScratch[6] = (float)(p.BlackPoint / 100.0);
        _cbScratch[7] = (float)(p.NightDim / 100.0);

        // uVignette (8..11)
        _cbScratch[8] = (float)(p.VignetteStrength / 100.0);
        _cbScratch[9] = (float)(p.VignetteRadius / 100.0);
        _cbScratch[10] = (float)(p.GrainStrength / 100.0);
        _cbScratch[11] = (float)(p.GrainScale / 100.0);

        // uGrainScan (12..15)
        _cbScratch[12] = p.GrainAnimated ? 1f : 0f;
        _cbScratch[13] = (float)(p.ScanlineStrength / 100.0);
        _cbScratch[14] = (float)p.ScanlineDensity;
        _cbScratch[15] = 0f;

        // uStaticFog (16..19)
        _cbScratch[16] = sfR;
        _cbScratch[17] = sfG;
        _cbScratch[18] = sfB;
        _cbScratch[19] = (float)(p.StaticFogDensity / 100.0);

        // uStaticFogGeom (20..23)
        _cbScratch[20] = (float)(p.StaticFogHeight / 100.0);
        _cbScratch[21] = (float)(int)p.StaticFogPlacement;
        _cbScratch[22] = 0f;
        _cbScratch[23] = 0f;

        // uDynFogColor (24..27)
        _cbScratch[24] = dfR;
        _cbScratch[25] = dfG;
        _cbScratch[26] = dfB;
        _cbScratch[27] = (float)(p.DynamicFogDensity / 100.0);

        // uDynFogGeom (28..31)
        _cbScratch[28] = (float)(p.DynamicFogSpeed / 100.0);
        _cbScratch[29] = (float)(p.DynamicFogScale / 100.0);
        _cbScratch[30] = (float)(p.DynamicFogHeight / 100.0);
        _cbScratch[31] = (float)(p.DynamicFogAngleDeg * Math.PI / 180.0);

        // uDustColor (32..35)
        _cbScratch[32] = duR;
        _cbScratch[33] = duG;
        _cbScratch[34] = duB;
        _cbScratch[35] = (float)(p.DustDensity / 100.0);

        // uDustGeom (36..39)
        _cbScratch[36] = (float)(p.DustSpeed / 100.0);
        _cbScratch[37] = (float)(p.DustSize / 100.0);
        _cbScratch[38] = 0f;
        _cbScratch[39] = 0f;

        // uScanlineColor (40..43)
        var (scR, scG, scB) = WallpaperFxProfile.ParseColorFloat3(p.ScanlineColorHex, WallpaperFxProfile.DefaultScanlineColorHex);
        _cbScratch[40] = scR;
        _cbScratch[41] = scG;
        _cbScratch[42] = scB;
        _cbScratch[43] = (float)(int)p.ScanlineOrientation;

        // uScanlineAnim (44..47)
        _cbScratch[44] = (float)(p.ScanlineFlicker / 100.0);
        _cbScratch[45] = (float)(p.ScanlineFlickerSpeed / 100.0);
        _cbScratch[46] = 0f;
        _cbScratch[47] = 0f;
    }

    internal void HandlePotentialDeviceLoss(int hr)
    {
        if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET || hr == DXGI_ERROR_DEVICE_HUNG)
        {
            Debug.WriteLine($"DesktopFxRenderer detected DXGI device loss (0x{hr:X8}); scheduling clean recovery.");
            _deviceLost = true;
            ReleaseDeviceResources();
        }
    }

    private void ReleaseDeviceResources()
    {
        bool hadResources = _surfaces.Count > 0
            || _d3dDevice != 0
            || _d3dContext != 0
            || _dxgiDevice != 0
            || _dxgiFactory2 != 0
            || _dcompDevice != 0
            || _vertexShader != 0
            || _pixelShader != 0
            || _constantBuffer != 0;

        foreach (var slot in _surfaces.Values)
            ReleaseSurface(slot);
        _surfaces.Clear();
        _hotPath = null;

        ComCall.SafeRelease(ref _constantBuffer);
        ComCall.SafeRelease(ref _pixelShader);
        ComCall.SafeRelease(ref _vertexShader);
        ComCall.SafeRelease(ref _dcompDevice);
        ComCall.SafeRelease(ref _dxgiFactory2);
        ComCall.SafeRelease(ref _dxgiDevice);
        ComCall.SafeRelease(ref _d3dContext);
        ComCall.SafeRelease(ref _d3dDevice);

        if (hadResources)
            Interlocked.Increment(ref _deviceGeneration);
    }

    private void ReleaseSurface(SurfaceSlot slot)
    {
        if (_d3dContext != 0)
        {
            nint zero = 0;
            ComCall.D3DOMSetRenderTargets(_d3dContext, 0, ref zero, 0);
        }
        if (slot.DCompVisual != 0 && slot.IsContentBound)
            _ = ComCall.DCompVisualSetContent(slot.DCompVisual, 0);
        if (slot.DCompTarget != 0)
            _ = ComCall.DCompTargetSetRoot(slot.DCompTarget, 0);
        if (_dcompDevice != 0 && (slot.DCompTarget != 0 || slot.DCompVisual != 0))
            _ = ComCall.DCompCommit(_dcompDevice);

        ComCall.SafeRelease(ref slot.RenderTargetView);
        ComCall.SafeRelease(ref slot.DCompVisual);
        ComCall.SafeRelease(ref slot.DCompTarget);
        ComCall.SafeRelease(ref slot.SwapChain);
        slot.Present = null;
        slot.IsContentBound = false;
    }

    private static bool CompileSingleShader(byte[] sourceBytes, string entryPoint, string target, out byte[] bytecode, out string? error)
    {
        bytecode = [];
        nint codeBlob = 0;
        nint errorBlob = 0;
        try
        {
            int hr = D3DCompile(
                sourceBytes,
                (nuint)sourceBytes.Length,
                "WallArchivistDesktopFx.hlsl",
                0,
                0,
                entryPoint,
                target,
                D3DCOMPILE_ENABLE_STRICTNESS | D3DCOMPILE_OPTIMIZATION_LEVEL3,
                0,
                out codeBlob,
                out errorBlob);

            if (hr < 0 || codeBlob == 0)
            {
                string compilerMsg = ExtractBlobText(errorBlob);
                error = string.IsNullOrWhiteSpace(compilerMsg)
                    ? $"D3DCompile({entryPoint}/{target}) failed with HRESULT 0x{hr:X8}."
                    : $"D3DCompile({entryPoint}/{target}) failed (0x{hr:X8}): {compilerMsg}";
                return false;
            }

            nint ptr = ComCall.BlobGetBufferPointer(codeBlob);
            nuint size = ComCall.BlobGetBufferSize(codeBlob);
            if (ptr == 0 || size == 0 || size > 4 * 1024 * 1024)
            {
                error = $"D3DCompile({entryPoint}/{target}) produced invalid bytecode blob ({size} bytes).";
                return false;
            }

            bytecode = new byte[(int)size];
            Marshal.Copy(ptr, bytecode, 0, bytecode.Length);
            error = null;
            return true;
        }
        finally
        {
            ComCall.SafeRelease(ref errorBlob);
            ComCall.SafeRelease(ref codeBlob);
        }
    }

    private static string ExtractBlobText(nint blob)
    {
        if (blob == 0) return "";
        nint ptr = ComCall.BlobGetBufferPointer(blob);
        nuint size = ComCall.BlobGetBufferSize(blob);
        if (ptr == 0 || size == 0) return "";
        int len = (int)Math.Min(size, 4096);
        return (Marshal.PtrToStringAnsi(ptr, len) ?? "").TrimEnd('\0', '\r', '\n', ' ');
    }

    // ----------------- Native P/Invoke & COM Structs -----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_BUFFER_DESC
    {
        public uint ByteWidth;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
        public uint StructureByteStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public nint pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_VIEWPORT
    {
        public float TopLeftX;
        public float TopLeftY;
        public float Width;
        public float Height;
        public float MinDepth;
        public float MaxDepth;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_SAMPLE_DESC
    {
        public uint Count;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D_MATRIX_3X2_F
    {
        public float M11;
        public float M12;
        public float M21;
        public float M22;
        public float Dx;
        public float Dy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_SWAP_CHAIN_DESC1
    {
        public uint Width;
        public uint Height;
        public uint Format;
        public int Stereo;
        public DXGI_SAMPLE_DESC SampleDesc;
        public uint BufferUsage;
        public uint BufferCount;
        public uint Scaling;
        public uint SwapEffect;
        public uint AlphaMode;
        public uint Flags;
    }

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int D3DCompile(
        byte[] pSrcData,
        nuint srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? pSourceName,
        nint pDefines,
        nint pInclude,
        [MarshalAs(UnmanagedType.LPStr)] string pEntrypoint,
        [MarshalAs(UnmanagedType.LPStr)] string pTarget,
        uint flags1,
        uint flags2,
        out nint ppCode,
        out nint ppErrorMsgs);

    [DllImport("d3d11.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int D3D11CreateDevice(
        nint pAdapter,
        uint driverType,
        nint software,
        uint flags,
        [In] uint[]? pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out nint ppDevice,
        out uint pFeatureLevel,
        out nint ppImmediateContext);

    [DllImport("dcomp.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int DCompositionCreateDevice(
        nint dxgiDevice,
        ref Guid iid,
        out nint dcompositionDevice);

    // ----------------- Safe COM VTable Invokers (Zero unsafe blocks) -----------------

    private static class ComCall
    {
        internal static T GetSlot<T>(nint comPtr, int slotIndex) where T : Delegate
        {
            nint vtable = Marshal.ReadIntPtr(comPtr);
            nint fnPtr = Marshal.ReadIntPtr(vtable, slotIndex * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int QueryInterfaceFn(nint self, ref Guid riid, out nint ppv);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate uint ReleaseFn(nint self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate nint BlobGetBufferPointerFn(nint self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate nuint BlobGetBufferSizeFn(nint self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int D3DCreateBufferFn(nint self, ref D3D11_BUFFER_DESC desc, nint initialData, out nint buffer);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int D3DCreateRtvFn(nint self, nint resource, nint desc, out nint rtv);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int D3DCreateShaderFn(nint self, nint bytecode, nuint bytecodeLen, nint linkage, out nint shader);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate void D3DSetShaderFn(nint self, nint shader, nint classInstances, uint count);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate void D3DDrawFn(nint self, uint vertexCount, uint startVertexLocation);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int D3DMapFn(nint self, nint resource, uint subresource, uint mapType, uint mapFlags, out D3D11_MAPPED_SUBRESOURCE mapped);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate void D3DUnmapFn(nint self, nint resource, uint subresource);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate void D3DPSSetConstantBuffersFn(nint self, uint startSlot, uint numBuffers, ref nint buffers);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate void D3DIASetInputLayoutFn(nint self, nint layout);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate void D3DIASetPrimitiveTopologyFn(nint self, uint topology);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate void D3DOMSetRenderTargetsFn(nint self, uint numViews, ref nint rtvs, nint dsv);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate void D3DRSSetViewportsFn(nint self, uint numViewports, ref D3D11_VIEWPORT viewports);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate void D3DClearRtvFn(nint self, nint rtv, [MarshalAs(UnmanagedType.LPArray, SizeConst = 4)] float[] rgba);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DxgiGetAdapterFn(nint self, out nint adapter);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DxgiGetParentFn(nint self, ref Guid riid, out nint parent);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DxgiCreateSwapChainForCompFn(nint self, nint device, ref DXGI_SWAP_CHAIN_DESC1 desc, nint restrictOutput, out nint swapChain);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int DxgiPresentFn(nint self, uint syncInterval, uint flags);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DxgiGetBufferFn(nint self, uint buffer, ref Guid riid, out nint surface);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DxgiResizeBuffersFn(nint self, uint bufferCount, uint width, uint height, uint format, uint flags);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int DCompCommitFn(nint self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DCompCreateTargetForHwndFn(nint self, nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool topmost, out nint target);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DCompCreateVisualFn(nint self, out nint visual);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DCompTargetSetRootFn(nint self, nint visual);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DCompVisualSetTransformMatrixFn(nint self, ref D2D_MATRIX_3X2_F matrix);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DCompVisualSetBitmapInterpolationModeFn(nint self, uint interpolationMode);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DCompVisualSetContentFn(nint self, nint content);

        public static int QueryInterface(nint ptr, ref Guid riid, out nint ppv) => GetSlot<QueryInterfaceFn>(ptr, 0)(ptr, ref riid, out ppv);

        public static void SafeRelease(ref nint ptr)
        {
            nint p = ptr;
            if (p == 0) return;
            ptr = 0;
            try { _ = GetSlot<ReleaseFn>(p, 2)(p); }
            catch (Exception ex) { Debug.WriteLine($"COM SafeRelease warning: {ex.Message}"); }
        }

        // ID3DBlob
        public static nint BlobGetBufferPointer(nint blob) => GetSlot<BlobGetBufferPointerFn>(blob, 3)(blob);
        public static nuint BlobGetBufferSize(nint blob) => GetSlot<BlobGetBufferSizeFn>(blob, 4)(blob);

        // ID3D11Device
        public static int D3DCreateBuffer(nint dev, ref D3D11_BUFFER_DESC desc, nint initial, out nint buf) => GetSlot<D3DCreateBufferFn>(dev, 3)(dev, ref desc, initial, out buf);
        public static int D3DCreateRenderTargetView(nint dev, nint res, nint desc, out nint rtv) => GetSlot<D3DCreateRtvFn>(dev, 9)(dev, res, desc, out rtv);
        public static int D3DCreateVertexShader(nint dev, nint bc, nuint len, nint link, out nint vs) => GetSlot<D3DCreateShaderFn>(dev, 12)(dev, bc, len, link, out vs);
        public static int D3DCreatePixelShader(nint dev, nint bc, nuint len, nint link, out nint ps) => GetSlot<D3DCreateShaderFn>(dev, 15)(dev, bc, len, link, out ps);

        // ID3D11DeviceContext (cold-path unbind)
        public static void D3DOMSetRenderTargets(nint ctx, uint num, ref nint rtv, nint dsv) => GetSlot<D3DOMSetRenderTargetsFn>(ctx, 33)(ctx, num, ref rtv, dsv);

        // DXGI
        public static int DxgiDeviceGetAdapter(nint dev, out nint adapter) => GetSlot<DxgiGetAdapterFn>(dev, 7)(dev, out adapter);
        public static int DxgiObjectGetParent(nint obj, ref Guid iid, out nint parent) => GetSlot<DxgiGetParentFn>(obj, 6)(obj, ref iid, out parent);
        public static int DxgiCreateSwapChainForComposition(nint factory, nint dev, ref DXGI_SWAP_CHAIN_DESC1 desc, nint output, out nint sc) => GetSlot<DxgiCreateSwapChainForCompFn>(factory, 24)(factory, dev, ref desc, output, out sc);
        public static int DxgiGetBuffer(nint sc, uint idx, ref Guid iid, out nint surf) => GetSlot<DxgiGetBufferFn>(sc, 9)(sc, idx, ref iid, out surf);
        public static int DxgiResizeBuffers(nint sc, uint count, uint w, uint h, uint fmt, uint flags) => GetSlot<DxgiResizeBuffersFn>(sc, 13)(sc, count, w, h, fmt, flags);

        // DirectComposition
        public static int DCompCommit(nint dev) => GetSlot<DCompCommitFn>(dev, 3)(dev);
        public static int DCompCreateTargetForHwnd(nint dev, nint hwnd, bool topmost, out nint target) => GetSlot<DCompCreateTargetForHwndFn>(dev, 6)(dev, hwnd, topmost, out target);
        public static int DCompCreateVisual(nint dev, out nint visual) => GetSlot<DCompCreateVisualFn>(dev, 7)(dev, out visual);
        public static int DCompTargetSetRoot(nint target, nint visual) => GetSlot<DCompTargetSetRootFn>(target, 3)(target, visual);
        public static int DCompVisualSetTransform(nint visual, ref D2D_MATRIX_3X2_F matrix) => GetSlot<DCompVisualSetTransformMatrixFn>(visual, 8)(visual, ref matrix);
        public static int DCompVisualSetBitmapInterpolationMode(nint visual, uint mode) => GetSlot<DCompVisualSetBitmapInterpolationModeFn>(visual, 11)(visual, mode);
        public static int DCompVisualSetContent(nint visual, nint content) => GetSlot<DCompVisualSetContentFn>(visual, 15)(visual, content);
    }
}

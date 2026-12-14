// Built-in late warp: a plain D3D11 compute shader that does the job of NVIDIA's nvngx_latewarp.dll on any graphics
// card (no NVIDIA file, no RTX). Same inputs and outputs as fw::ngxWarp, so both the single warp in the render event
// and the presenter's extra frames can use either.
//
// Method (backward / gather reprojection): for every output pixel find the pixel of the rendered frame that shows the
// same world point from the target camera.
//   1. Start: take the rendered depth at the output pixel, map target clip -> rendered clip (matrix A). For a pure
//      rotation this is already exact, whatever the depth.
//   2. Refine (camera translation): read the depth at the candidate, map rendered clip -> target clip (matrix B), move
//      the candidate by the miss. A few rounds.
//   3. No agreement (something was uncovered): of the last two candidates take the one further away (background).
//   4. Masked pixels (the weapon) are copied unwarped; a lookup that lands on the weapon walks on past it.
//   5. Lookups outside the frame use the nearest edge pixel.
//
// Clean edge fill (FwSetCleanEdgeFill, off by default; the shader is then compiled from exactly the old text):
//   - Built-in warp: a source outside the frame is filled from the mirrored inside, blurred across the edge more the
//     further out it is (blur mostly at right angles to the edge, so lines that meet the edge stay straight); a lookup
//     that lands on the gun continues the scene from the gun's near edge (back towards the output pixel), blurred more
//     the deeper it is, instead of taking the pixel past the far side of the gun; a blended sample next to the
//     gun leaves the gun's pixels out. Every fill prefers the background (farthest depth among the taps), skips gun
//     pixels and drops single very bright taps, so dark scenes get no bright specks.
//   - NVIDIA's warp: a post pass after its evaluate. It touches ONLY pixels that NVIDIA filled with the un-warped
//     picture (output equals the input colour at the same place) although the warp moves that pixel by a pixel or more:
//     its holes (source off screen, behind the gun, uncovered by movement) and the random dither band next to them.
//     Holes get the fill above, dither pixels get the warped pixel (point sampled, as NVIDIA samples).
#include <windows.h>
#include <d3d11.h>
#include <wrl/client.h>
#include <cmath>
#include <cstring>
#include <vector>
#include <atomic>
#include "fwshared.h"

using Microsoft::WRL::ComPtr;

namespace {
const char* kSrc = R"(
cbuffer C : register(b0) {
    float4x4 A;          // target clip -> rendered clip (column vectors)
    float4x4 B;          // rendered clip -> target clip
    float2 outSize; float2 invOut;
    uint flags;          // 1 = mask present, 2 = warp (else copy), 4 = depth inverted (near = 1), 8 = the camera also moved, 16 = nearest pixel
    uint iters; float convergePx; float marchPx;
#ifdef FW_CLEAN
    float4 linZ;         // rendered projection P22, P23, P32, P33: view distance from device depth (flags & 32 = clean fill)
#endif
};
Texture2D<float4> Color : register(t0);
Texture2D<float> Depth : register(t1);
Texture2D<float> Mask : register(t2);
SamplerState Lin : register(s0);
SamplerState Pt : register(s1);
RWTexture2D<float4> Out : register(u0);

float2 toNdc(float2 uv) { return float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0); }
float2 toUv(float2 n) { return float2(n.x * 0.5 + 0.5, 0.5 - n.y * 0.5); }
bool farther(float a, float b) { return (flags & 4u) ? a < b : a > b; }
bool masked(float2 uv) { return Mask.SampleLevel(Pt, uv, 0) > (0.5 / 255.0); }
#ifdef FW_CLEAN
float lumOf(float4 c) { return dot(c.rgb, float3(0.2126, 0.7152, 0.0722)); }
// View distance of a device depth (rendered camera). Unknown or infinite (sky) counts as very far.
float viewDist(float z) {
    float den = z * linZ.z - linZ.x;
    float v = abs((linZ.y - z * linZ.w) / den);
    return (v > 0.0 && v < 1e30) ? v : 1e30;
}
// Fill colour from 15 taps around c (source pixels): 5 across n (spread rN), 3 along the edge (spread rT). Gun pixels and
// broken values are left out, the background is preferred (taps at 60 % of the farthest tap's distance or more), and a
// tap far brighter than the rest is dropped. False when no tap is usable.
bool bgFill(float2 c, float2 n, float rN, float rT, bool hasMask, out float4 res) {
    res = 0;
    float2 t = float2(-n.y, n.x);
    // pass 1: only scalars per tap (weight, distance, brightness), so the shader keeps few registers for the many pixels
    // that never fill; the colours are read again in pass 2
    float dst[15], wv[15], lm[15];
    float dMax = 0.0;
    [unroll] for (int i = 0; i < 5; i++) {
        [unroll] for (int j = 0; j < 3; j++) {
            int k = i * 3 + j;
            float2 uv = clamp(c + n * (rN * (i - 2) * 0.5) + t * (rT * (j - 1)), 0.5, outSize - 0.5) * invOut;
            float4 cc = Color.SampleLevel(Lin, uv, 0);
            bool ok = !(hasMask && masked(uv)) && all(cc == cc) && all(abs(cc) < 60000.0);
            float d = viewDist(Depth.SampleLevel(Pt, uv, 0));
            dst[k] = d; wv[k] = ok ? 1.0 : 0.0; lm[k] = ok ? max(lumOf(cc), 0.0) : 0.0;
            if (ok) dMax = max(dMax, d);
        }
    }
    float sw = 0, sl = 0;
    [unroll] for (int a = 0; a < 15; a++) { wv[a] *= (dst[a] >= 0.6 * dMax) ? 1.0 : 0.03; sw += wv[a]; sl += wv[a] * lm[a]; }
    if (!(sw > 0.0)) return false;
    // Bright specks: cap every tap at 2.5 x the mean of the capped taps, repeated. A few bright taps (under 40 % of the
    // weight) sink to near the level of the rest; a bright area that fills 40 % or more stays as it is.
    float thr = 2.5 * sl / sw + 1e-5;
    [unroll] for (int it = 0; it < 8; it++) {
        float s2 = 0;
        [unroll] for (int b = 0; b < 15; b++) s2 += wv[b] * min(lm[b], thr);
        thr = 2.5 * s2 / sw + 1e-5;
    }
    float4 acc = 0;
    [unroll] for (int i2 = 0; i2 < 5; i2++) {
        [unroll] for (int j2 = 0; j2 < 3; j2++) {
            int k2 = i2 * 3 + j2;
            if (wv[k2] > 0.0) {
                float2 uv = clamp(c + n * (rN * (i2 - 2) * 0.5) + t * (rT * (j2 - 1)), 0.5, outSize - 0.5) * invOut;
                float4 cs = Color.SampleLevel(Lin, uv, 0);
                acc += wv[k2] * float4(cs.rgb * (lm[k2] > thr ? thr / lm[k2] : 1.0), cs.a);   // the cap dims colour only, alpha as it is
            }
        }
    }
    res = acc / sw;
    return all(res == res);
}// The source pS (pixels) lies outside the frame: mirror it inside and blur across the edge, more the further out.
bool edgeFill(float2 pS, bool hasMask, out float4 res) {
    res = 0;
    float2 o = max(max(-pS, pS - outSize), 0.0);
    float out1 = max(o.x, o.y);
    if (!(out1 > 0.5)) return false;
    float2 m = pS;
    m = (pS < 0.0) ? -pS : m;
    m = (pS > outSize) ? 2.0 * outSize - pS : m;
    m = clamp(m, 0.5, outSize - 0.5);
    float2 n = normalize(o + 1e-6);
    float rN = clamp(out1 * 0.35, 3.0, 32.0);                // at least 3 px: one bright pixel never fills a whole tap set
    return bgFill(m, n, rN, max(1.0, rN * 0.25), hasMask, res);
}
// The lookup pS (pixels) lands on the gun; pT is the output pixel, which is not on the gun. The scene that the gun hides
// is continued from the gun's edge on the way back from pS to pT (the edge found to a fraction of a pixel, so no steps),
// blurred along that line more the deeper the lookup is inside the gun.
bool maskFill(float2 pS, float2 pT, out float4 res) {
    res = 0;
    float2 d = pT - pS;
    float len = length(d);
    if (!(len > 0.5)) return false;
    float2 dir = d / len;
    float step = max(1.0, len / 16.0);
    float lo = 0.0, hi = -1.0;                          // lo: on the gun, hi: scene
    for (uint k = 1; k <= 16; k++) {
        float a = min(step * k, len);
        if (!masked((pS + dir * a) * invOut)) { hi = a; break; }
        lo = a;
        if (a >= len) break;
    }
    if (hi < 0.0) return false;
    [unroll] for (uint b = 0; b < 5; b++) { float m = 0.5 * (lo + hi); if (masked((pS + dir * m) * invOut)) lo = m; else hi = m; }
    float rr = clamp(hi * 0.35, 3.0, 16.0);
    return bgFill(pS + dir * (hi + rr + 1.0), dir, rr, max(1.0, rr * 0.25), true, res);
}
// Blended sample that leaves gun pixels out of the 2x2 footprint (only when the footprint touches the gun).
float4 sampleNoGun(float2 uv) {
    float4 g = Mask.GatherRed(Pt, uv);
    bool4 gm = g > (0.5 / 255.0);
    float2 f = frac(uv * outSize - 0.5);
    float4 w = float4((1 - f.x) * f.y, f.x * f.y, f.x * (1 - f.y), (1 - f.x) * (1 - f.y));   // Gather order: (0,1) (1,1) (1,0) (0,0)
    w = gm ? 0.0 : w;
    float sw = w.x + w.y + w.z + w.w;
    float4 res = Color.SampleLevel(Lin, uv, 0);
    if (any(gm) && !all(gm) && sw > 1e-6) {
        float4 r = Color.GatherRed(Pt, uv), gg = Color.GatherGreen(Pt, uv), bb = Color.GatherBlue(Pt, uv), aa = Color.GatherAlpha(Pt, uv);
        res = float4(dot(r, w), dot(gg, w), dot(bb, w), dot(aa, w)) / sw;
    }
    return res;
}
#endif

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID) {
    if (id.x >= (uint)outSize.x || id.y >= (uint)outSize.y) return;
    float2 uvT = (float2(id.xy) + 0.5) * invOut;
    float4 same = Color.SampleLevel(Pt, uvT, 0);
    if (!(flags & 2u)) { Out[id.xy] = same; return; }
    bool hasMask = (flags & 1u) != 0;
    if (hasMask && masked(uvT)) { Out[id.xy] = same; return; }

    float2 nT = toNdc(uvT);
    float z = Depth.SampleLevel(Pt, uvT, 0);
    float4 h = mul(A, float4(nT, z, 1.0));
    if (!(h.w > 1e-6)) { Out[id.xy] = same; return; }
    float2 s = h.xy / h.w, prev = s;
    float zPrev = z, ePrev = 1e9;
    // Camera moved: something nearer may have slid in front of this pixel, and the depth under the pixel knows nothing
    // about it. All possible sources lie on one line (far end -> near end). Walk it from the near end and stop at the
    // first place where the frame's surface is at least as near as the line is there.
    if (flags & 8u) {
        float zFar = (flags & 4u) ? 0.0 : 1.0;
        float4 hf = mul(A, float4(nT, zFar, 1.0)), hn = mul(A, float4(nT, 1.0 - zFar, 1.0));
        if (hf.w > 1e-6 && hn.w > 1e-6) {
            float2 sFar = hf.xy / hf.w, dn = hn.xy / hn.w - sFar;
            float2 half = outSize * 0.5;
            float lenPx = length(dn * half);
            if (lenPx > 1.0) {
                float2 dirPx = dn * half / lenPx;                 // unit, in pixels
                float maxPx = min(lenPx, marchPx);
                for (int k = 24; k >= 1; k--) {
                    float aPx = maxPx * (k / 24.0);
                    float2 sk = sFar + dirPx * aPx / half;
                    float2 uvk = toUv(sk);
                    if (any(uvk < 0.0) || any(uvk > 1.0)) continue;
                    float zk = Depth.SampleLevel(Pt, uvk, 0);
                    float4 hk = mul(A, float4(nT, zk, 1.0));
                    if (!(hk.w > 1e-6)) continue;
                    float along = dot((hk.xy / hk.w - sFar) * half, dirPx);   // where the line is at that depth
                    // a hit is where the line MEETS the surface (within one step). A surface that is merely nearer than
                    // the line here does not count: the line passes behind it without touching it.
                    if (abs(along - aPx) <= maxPx / 24.0 + 0.5) { s = hk.xy / hk.w; prev = s; zPrev = zk; break; }
                }
            }
        }
    }
    for (uint i = 0; i < iters; i++) {
        z = Depth.SampleLevel(Pt, saturate(toUv(s)), 0);
        float4 t = mul(B, float4(s, z, 1.0));
        if (!(t.w > 1e-6)) break;
        float2 e = nT - t.xy / t.w;
        float ePx = length(e * outSize * 0.5);
        if (ePx < convergePx) break;
        if (i + 1 == iters) {
            // No agreement: the lookup is jumping across a depth edge. If one of the last two candidates is close
            // (an edge of something that really is here), take it; otherwise this spot was uncovered by the move and
            // the background candidate is the better fill.
            if (i > 0) {
                if (min(ePx, ePrev) < 3.0) { if (ePrev < ePx) s = prev; }
                else if (farther(zPrev, z)) s = prev;
            }
            break;
        }
        prev = s; zPrev = z; ePrev = ePx; s += e;
    }
#ifdef FW_CLEAN
    if (flags & 32u) {
        float4 fc;
        if (edgeFill(toUv(s) * outSize, hasMask, fc)) { Out[id.xy] = fc; return; }
        float2 uvC = saturate(toUv(s));
        if (hasMask && masked(uvC) && maskFill(uvC * outSize, uvT * outSize, fc)) { Out[id.xy] = fc; return; }
        if (hasMask && !(flags & 16u) && !masked(uvC)) { Out[id.xy] = sampleNoGun(uvC); return; }
    }
#endif
    float2 uvS = saturate(toUv(s));
    if (hasMask && masked(uvS)) {
        // The lookup landed on the weapon, which is drawn unwarped elsewhere: walk on in the same direction until
        // the scene shows again.
        float2 pT = uvT * outSize, pS = uvS * outSize, d = pS - pT;
        float len = length(d);
        bool found = false;
        if (len > 0.5) {
            float2 dir = d / len;
            float step = max(8.0, len / 5.0);
            for (uint k = 1; k <= 10 && !found; k++) {
                float2 uv = (pS + dir * (step * k)) * invOut;
                if (any(uv < 0.0) || any(uv > 1.0)) break;
                if (!masked(uv)) { uvS = uv; found = true; }
            }
        }
        if (!found) { Out[id.xy] = same; return; }
    }
    if (flags & 16u) Out[id.xy] = Color.SampleLevel(Pt, uvS, 0);
    else Out[id.xy] = Color.SampleLevel(Lin, uvS, 0);
}
#ifdef FW_CLEAN
// ---- post pass after NVIDIA's warp. Prev = a copy of NVIDIA's output. Writes nothing unless NVIDIA's pixel is exactly
// the un-warped input pixel at the same place AND the warp moves that place by a pixel or more (a hole or a dither pixel).
// flags: 1 mask, 4 depth inverted, 8 camera moved, 64 = fill holes, 128 = repair dither pixels.
Texture2D<float4> Prev : register(t3);
[numthreads(8, 8, 1)]
void post(uint3 id : SV_DispatchThreadID) {
    if (id.x >= (uint)outSize.x || id.y >= (uint)outSize.y) return;
    float2 uvT = (float2(id.xy) + 0.5) * invOut;
    bool hasMask = (flags & 1u) != 0;
    if (hasMask && masked(uvT)) return;
    float4 o = Prev.Load(int3(id.xy, 0));
    float4 same = Color.SampleLevel(Pt, uvT, 0);
    if (any(o != same)) return;                              // NVIDIA warped this pixel: never touched
    float2 nT = toNdc(uvT);
    float z = Depth.SampleLevel(Pt, uvT, 0);
    float4 h = mul(A, float4(nT, z, 1.0));
    if (!(h.w > 1e-6)) return;
    float2 s = h.xy / h.w, prev = s;
    float zPrev = z, ePrev = 1e9;
    if (flags & 8u) {
        float zFar = (flags & 4u) ? 0.0 : 1.0;
        float4 hf = mul(A, float4(nT, zFar, 1.0)), hn = mul(A, float4(nT, 1.0 - zFar, 1.0));
        if (hf.w > 1e-6 && hn.w > 1e-6) {
            float2 sFar = hf.xy / hf.w, dn = hn.xy / hn.w - sFar;
            float2 half = outSize * 0.5;
            float lenPx = length(dn * half);
            if (lenPx > 1.0) {
                float2 dirPx = dn * half / lenPx;
                float maxPx = min(lenPx, marchPx);
                for (int k = 24; k >= 1; k--) {
                    float aPx = maxPx * (k / 24.0);
                    float2 sk = sFar + dirPx * aPx / half;
                    float2 uvk = toUv(sk);
                    if (any(uvk < 0.0) || any(uvk > 1.0)) continue;
                    float zk = Depth.SampleLevel(Pt, uvk, 0);
                    float4 hk = mul(A, float4(nT, zk, 1.0));
                    if (!(hk.w > 1e-6)) continue;
                    float along = dot((hk.xy / hk.w - sFar) * half, dirPx);
                    if (abs(along - aPx) <= maxPx / 24.0 + 0.5) { s = hk.xy / hk.w; prev = s; zPrev = zk; break; }
                }
            }
        }
    }
    for (uint i = 0; i < iters; i++) {
        z = Depth.SampleLevel(Pt, saturate(toUv(s)), 0);
        float4 t = mul(B, float4(s, z, 1.0));
        if (!(t.w > 1e-6)) break;
        float2 e = nT - t.xy / t.w;
        float ePx = length(e * outSize * 0.5);
        if (ePx < convergePx) break;
        if (i + 1 == iters) {
            if (i > 0) {
                if (min(ePx, ePrev) < 3.0) { if (ePrev < ePx) s = prev; }
                else if (farther(zPrev, z)) s = prev;
            }
            break;
        }
        prev = s; zPrev = z; ePrev = ePx; s += e;
    }
    float2 pS = toUv(s) * outSize;
    if (!(length(pS - (float2(id.xy) + 0.5)) >= 1.0)) return;   // the warp hardly moves this pixel: the un-warped one is right
    float4 fc;
    if (any(pS < 0.0) || any(pS > outSize)) {                  // source off screen: a hole
        if ((flags & 64u) && edgeFill(pS, hasMask, fc)) Out[id.xy] = fc;
        return;
    }
    float2 uvS = pS * invOut;
    if (hasMask && masked(uvS)) {                               // source behind the gun: a hole
        if ((flags & 64u) && maskFill(pS, float2(id.xy) + 0.5, fc)) Out[id.xy] = fc;
        return;
    }
    // Dither pixel: only within NVIDIA's dither reach (width x 32 / 2160 px, + 2) of a hole, i.e. of a pixel whose source is
    // off screen or behind the gun. Anything else that merely equals the un-warped pixel stays NVIDIA's.
    if (!(flags & 128u)) return;
    float R = outSize.x * 32.0 / 2160.0 + 2.0;
    bool nearHole = false;
    [unroll] for (uint j = 0; j < 8; j++) {
        float ang = j * 0.785398163;
        float2 q = float2(id.xy) + 0.5 + float2(cos(ang), sin(ang)) * R;
        if (any(q < 0.0) || any(q > outSize)) continue;
        float2 uq = q * invOut;
        float4 hq = mul(A, float4(toNdc(uq), Depth.SampleLevel(Pt, uq, 0), 1.0));
        if (!(hq.w > 1e-6)) continue;
        float2 sq = toUv(hq.xy / hq.w);
        if (any(sq < 0.0) || any(sq > 1.0) || (hasMask && masked(sq))) nearHole = true;
    }
    if (nearHole) Out[id.xy] = Color.SampleLevel(Pt, uvS, 0);       // the warped pixel, point sampled like NVIDIA's
}
#endif
)";

// ---- "show holes" (tuning 41, diagnostics). A separate text, so kSrc and every shader compiled from it stay as they were.
// Same constant buffer and lookup as the shaders above. Writes (0, 0, 0, -1) to the pixels the warp could not fill and
// nothing else; alpha -1 lets the presenter's composite show them black too (presenter.cpp, FW_HOLES).
//  flags 512 clear (built-in warp): the lookup's source lies outside the picture (the warp took the nearest edge pixel), or
//    it lands on the gun and the walk past the gun finds no scene (the warp kept the un-warped pixel).
//  flags 512 set (NVIDIA's warp): as the clean-edge-fill post pass detects them: NVIDIA's pixel equals the un-warped input
//    at the same place (Prev = a copy of NVIDIA's output), the warp moves that place by a pixel or more, and the source lies
//    outside the picture or on the gun.
const char* kHolesSrc = R"(
cbuffer C : register(b0) {
    float4x4 A; float4x4 B;
    float2 outSize; float2 invOut;
    uint flags; uint iters; float convergePx; float marchPx;
    float4 linZ;
};
Texture2D<float4> Color : register(t0);
Texture2D<float> Depth : register(t1);
Texture2D<float> Mask : register(t2);
Texture2D<float4> Prev : register(t3);
SamplerState Lin : register(s0);
SamplerState Pt : register(s1);
RWTexture2D<float4> Out : register(u0);
float2 toNdc(float2 uv) { return float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0); }
float2 toUv(float2 n) { return float2(n.x * 0.5 + 0.5, 0.5 - n.y * 0.5); }
bool farther(float a, float b) { return (flags & 4u) ? a < b : a > b; }
bool masked(float2 uv) { return Mask.SampleLevel(Pt, uv, 0) > (0.5 / 255.0); }
[numthreads(8, 8, 1)]
void holes(uint3 id : SV_DispatchThreadID) {
    if (id.x >= (uint)outSize.x || id.y >= (uint)outSize.y) return;
    float2 uvT = (float2(id.xy) + 0.5) * invOut;
    bool hasMask = (flags & 1u) != 0;
    bool nv = (flags & 512u) != 0;
    if (hasMask && masked(uvT)) return;
    if (nv && any(Prev.Load(int3(id.xy, 0)) != Color.SampleLevel(Pt, uvT, 0))) return;   // NVIDIA warped this pixel
    float2 nT = toNdc(uvT);
    float z = Depth.SampleLevel(Pt, uvT, 0);
    float4 h = mul(A, float4(nT, z, 1.0));
    if (!(h.w > 1e-6)) return;
    float2 s = h.xy / h.w, prev = s;
    float zPrev = z, ePrev = 1e9;
    if (flags & 8u) {
        float zFar = (flags & 4u) ? 0.0 : 1.0;
        float4 hf = mul(A, float4(nT, zFar, 1.0)), hn = mul(A, float4(nT, 1.0 - zFar, 1.0));
        if (hf.w > 1e-6 && hn.w > 1e-6) {
            float2 sFar = hf.xy / hf.w, dn = hn.xy / hn.w - sFar;
            float2 half = outSize * 0.5;
            float lenPx = length(dn * half);
            if (lenPx > 1.0) {
                float2 dirPx = dn * half / lenPx;
                float maxPx = min(lenPx, marchPx);
                for (int k = 24; k >= 1; k--) {
                    float aPx = maxPx * (k / 24.0);
                    float2 sk = sFar + dirPx * aPx / half;
                    float2 uvk = toUv(sk);
                    if (any(uvk < 0.0) || any(uvk > 1.0)) continue;
                    float zk = Depth.SampleLevel(Pt, uvk, 0);
                    float4 hk = mul(A, float4(nT, zk, 1.0));
                    if (!(hk.w > 1e-6)) continue;
                    float along = dot((hk.xy / hk.w - sFar) * half, dirPx);
                    if (abs(along - aPx) <= maxPx / 24.0 + 0.5) { s = hk.xy / hk.w; prev = s; zPrev = zk; break; }
                }
            }
        }
    }
    for (uint i = 0; i < iters; i++) {
        z = Depth.SampleLevel(Pt, saturate(toUv(s)), 0);
        float4 t = mul(B, float4(s, z, 1.0));
        if (!(t.w > 1e-6)) break;
        float2 e = nT - t.xy / t.w;
        float ePx = length(e * outSize * 0.5);
        if (ePx < convergePx) break;
        if (i + 1 == iters) {
            if (i > 0) {
                if (min(ePx, ePrev) < 3.0) { if (ePrev < ePx) s = prev; }
                else if (farther(zPrev, z)) s = prev;
            }
            break;
        }
        prev = s; zPrev = z; ePrev = ePx; s += e;
    }
    float2 pT = float2(id.xy) + 0.5;
    float2 pS = toUv(s) * outSize;
    if (nv && !(length(pS - pT) >= 1.0)) return;             // NVIDIA: the warp hardly moves this pixel, the un-warped one is right
    bool hole = any(pS < 0.0) || any(pS > outSize);           // source off screen
    if (!hole && hasMask && masked(saturate(toUv(s)))) {
        if (nv) hole = true;                                  // NVIDIA: source behind the gun
        else {                                                // built-in: the same walk past the gun as the warp; nothing found = hole
            float2 pS2 = saturate(toUv(s)) * outSize, d = pS2 - pT;
            float len = length(d);
            bool found = false;
            if (len > 0.5) {
                float2 dir = d / len;
                float step = max(8.0, len / 5.0);
                for (uint k2 = 1; k2 <= 10 && !found; k2++) {
                    float2 uv = (pS2 + dir * (step * k2)) * invOut;
                    if (any(uv < 0.0) || any(uv > 1.0)) break;
                    if (!masked(uv)) found = true;
                }
            }
            hole = !found;
        }
    }
    if (hole) Out[id.xy] = float4(0.0, 0.0, 0.0, -1.0);
}
)";

struct CB {
    float A[16], B[16];
    float outSize[2], invOut[2];
    uint32_t flags, iters; float convergePx, marchPx;
    float linZ[4];       // only read by the clean-fill shaders
};

struct View {
    ComPtr<ID3D11Resource> res;
    ComPtr<ID3D11ShaderResourceView> srv;
    ComPtr<ID3D11UnorderedAccessView> uav;
    uint32_t w = 0, h = 0;
    uint64_t used = 0;
};

ID3D11Device* g_dev = nullptr;
bool g_tried = false, g_ok = false;
ComPtr<ID3D11ComputeShader> g_cs;
ComPtr<ID3D11Buffer> g_cb;
ComPtr<ID3D11SamplerState> g_lin, g_pt;
std::vector<View> g_views;
uint64_t g_call = 0;
int g_failLogs = 0;
// clean edge fill: own variants of the shader (a failure leaves the plain warp untouched). They take about 2.5 s of CPU
// to compile (measured, d3dcompiler_47 with O3), which under fw::mutex() would freeze the game, so they are compiled
// once per process on a thread of their own; until the code is ready every warp uses the plain fill, exactly as when off.
std::atomic<int> g_cleanState{0};         // 0 not started, 1 compiling, 2 code ready, 3 failed
ID3DBlob* g_cleanBlob[3] = {};            // clean main, post, plain main. Written before state 2, then read only; kept for the process
bool g_cleanTried = false, g_cleanOk = false;   // the shader objects for the current device (under fw::mutex())
ComPtr<ID3D11ComputeShader> g_csClean, g_csPost;
ComPtr<ID3D11Texture2D> g_prevTex;        // post pass: copy of NVIDIA's output
ComPtr<ID3D11ShaderResourceView> g_prevSrv;
int g_postFailLogs = 0;
// show holes (tuning 41): compiled once per process on a thread of its own (no lock, no device), like the clean fill
std::atomic<int> g_holesState{0};         // 0 not started, 1 compiling, 2 code ready, 3 failed
ID3DBlob* g_holesBlob = nullptr;          // written before state 2, then read only; kept for the process
ComPtr<ID3D11ComputeShader> g_csHoles;    // for g_dev (under fw::mutex())
ID3D11Device* g_holesDev = nullptr;       // device g_csHoles belongs to (compared only)
bool g_holesShaderFailed = false;
int g_prevIdle = 0;

// element (row r, column c) of a column-vector matrix = m[c * 4 + r]  (the layout of FwFrame's matrices)
void mul(const double* x, const double* y, double* o) {
    double t[16];
    for (int c = 0; c < 4; c++) for (int r = 0; r < 4; r++) {
        double s = 0; for (int k = 0; k < 4; k++) s += x[k * 4 + r] * y[c * 4 + k];
        t[c * 4 + r] = s;
    }
    memcpy(o, t, sizeof(t));
}
bool invert(const double* m, double* o) {
    double inv[16];
    inv[0] = m[5] * m[10] * m[15] - m[5] * m[11] * m[14] - m[9] * m[6] * m[15] + m[9] * m[7] * m[14] + m[13] * m[6] * m[11] - m[13] * m[7] * m[10];
    inv[4] = -m[4] * m[10] * m[15] + m[4] * m[11] * m[14] + m[8] * m[6] * m[15] - m[8] * m[7] * m[14] - m[12] * m[6] * m[11] + m[12] * m[7] * m[10];
    inv[8] = m[4] * m[9] * m[15] - m[4] * m[11] * m[13] - m[8] * m[5] * m[15] + m[8] * m[7] * m[13] + m[12] * m[5] * m[11] - m[12] * m[7] * m[9];
    inv[12] = -m[4] * m[9] * m[14] + m[4] * m[10] * m[13] + m[8] * m[5] * m[14] - m[8] * m[6] * m[13] - m[12] * m[5] * m[10] + m[12] * m[6] * m[9];
    inv[1] = -m[1] * m[10] * m[15] + m[1] * m[11] * m[14] + m[9] * m[2] * m[15] - m[9] * m[3] * m[14] - m[13] * m[2] * m[11] + m[13] * m[3] * m[10];
    inv[5] = m[0] * m[10] * m[15] - m[0] * m[11] * m[14] - m[8] * m[2] * m[15] + m[8] * m[3] * m[14] + m[12] * m[2] * m[11] - m[12] * m[3] * m[10];
    inv[9] = -m[0] * m[9] * m[15] + m[0] * m[11] * m[13] + m[8] * m[1] * m[15] - m[8] * m[3] * m[13] - m[12] * m[1] * m[11] + m[12] * m[3] * m[9];
    inv[13] = m[0] * m[9] * m[14] - m[0] * m[10] * m[13] - m[8] * m[1] * m[14] + m[8] * m[2] * m[13] + m[12] * m[1] * m[10] - m[12] * m[2] * m[9];
    inv[2] = m[1] * m[6] * m[15] - m[1] * m[7] * m[14] - m[5] * m[2] * m[15] + m[5] * m[3] * m[14] + m[13] * m[2] * m[7] - m[13] * m[3] * m[6];
    inv[6] = -m[0] * m[6] * m[15] + m[0] * m[7] * m[14] + m[4] * m[2] * m[15] - m[4] * m[3] * m[14] - m[12] * m[2] * m[7] + m[12] * m[3] * m[6];
    inv[10] = m[0] * m[5] * m[15] - m[0] * m[7] * m[13] - m[4] * m[1] * m[15] + m[4] * m[3] * m[13] + m[12] * m[1] * m[7] - m[12] * m[3] * m[5];
    inv[14] = -m[0] * m[5] * m[14] + m[0] * m[6] * m[13] + m[4] * m[1] * m[14] - m[4] * m[2] * m[13] - m[12] * m[1] * m[6] + m[12] * m[2] * m[5];
    inv[3] = -m[1] * m[6] * m[11] + m[1] * m[7] * m[10] + m[5] * m[2] * m[11] - m[5] * m[3] * m[10] - m[9] * m[2] * m[7] + m[9] * m[3] * m[6];
    inv[7] = m[0] * m[6] * m[11] - m[0] * m[7] * m[10] - m[4] * m[2] * m[11] + m[4] * m[3] * m[10] + m[8] * m[2] * m[7] - m[8] * m[3] * m[6];
    inv[11] = -m[0] * m[5] * m[11] + m[0] * m[7] * m[9] + m[4] * m[1] * m[11] - m[4] * m[3] * m[9] - m[8] * m[1] * m[7] + m[8] * m[3] * m[5];
    inv[15] = m[0] * m[5] * m[10] - m[0] * m[6] * m[9] - m[4] * m[1] * m[10] + m[4] * m[2] * m[9] + m[8] * m[1] * m[6] - m[8] * m[2] * m[5];
    double det = m[0] * inv[0] + m[1] * inv[4] + m[2] * inv[8] + m[3] * inv[12];
    if (!std::isfinite(det) || std::fabs(det) < 1e-300) return false;
    det = 1.0 / det;
    for (int i = 0; i < 16; i++) { o[i] = inv[i] * det; if (!std::isfinite(o[i])) return false; }
    return true;
}

DXGI_FORMAT typed(DXGI_FORMAT f) {
    switch (f) {
        case DXGI_FORMAT_R16G16B16A16_TYPELESS: return DXGI_FORMAT_R16G16B16A16_FLOAT;
        case DXGI_FORMAT_R32G32B32A32_TYPELESS: return DXGI_FORMAT_R32G32B32A32_FLOAT;
        case DXGI_FORMAT_R8G8B8A8_TYPELESS: return DXGI_FORMAT_R8G8B8A8_UNORM;
        case DXGI_FORMAT_B8G8R8A8_TYPELESS: return DXGI_FORMAT_B8G8R8A8_UNORM;
        case DXGI_FORMAT_R10G10B10A2_TYPELESS: return DXGI_FORMAT_R10G10B10A2_UNORM;
        case DXGI_FORMAT_R32_TYPELESS: return DXGI_FORMAT_R32_FLOAT;
        case DXGI_FORMAT_R16_TYPELESS: return DXGI_FORMAT_R16_UNORM;
        case DXGI_FORMAT_R8_TYPELESS: return DXGI_FORMAT_R8_UNORM;
        case DXGI_FORMAT_R24G8_TYPELESS: return DXGI_FORMAT_R24_UNORM_X8_TYPELESS;
        case DXGI_FORMAT_R32G8X24_TYPELESS: return DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS;
        default: return f;
    }
}

// Views are cached per texture (the cache holds a reference, so a pointer cannot be reused for another texture while
// its entry lives). Entries not used for a while are dropped so that old-resolution textures are freed.
View* viewFor(ID3D11Resource* res, bool wantUav) {
    if (!res) return nullptr;
    for (auto& v : g_views) if (v.res.Get() == res) {
        if (wantUav ? !v.uav : !v.srv) break;
        v.used = g_call; return &v;
    }
    View* e = nullptr;
    for (auto& v : g_views) if (v.res.Get() == res) e = &v;
    ComPtr<ID3D11Texture2D> tex;
    if (FAILED(res->QueryInterface(IID_PPV_ARGS(&tex)))) return nullptr;
    D3D11_TEXTURE2D_DESC d{}; tex->GetDesc(&d);
    if (d.SampleDesc.Count != 1) return nullptr;
    if (!e) { g_views.emplace_back(); e = &g_views.back(); e->res = res; e->w = d.Width; e->h = d.Height; }
    e->used = g_call;
    DXGI_FORMAT fmt = typed(d.Format);
    if (wantUav) {
        D3D11_UNORDERED_ACCESS_VIEW_DESC ud{}; ud.Format = fmt; ud.ViewDimension = D3D11_UAV_DIMENSION_TEXTURE2D;
        HRESULT hr = g_dev->CreateUnorderedAccessView(res, &ud, &e->uav);
        if (FAILED(hr)) { if (g_failLogs++ < 6) fw::logf("built-in warp: output view failed 0x%08lX (format %u, bind 0x%X)", hr, d.Format, d.BindFlags); return nullptr; }
    } else {
        D3D11_SHADER_RESOURCE_VIEW_DESC sd{}; sd.Format = fmt; sd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; sd.Texture2D.MipLevels = 1;
        HRESULT hr = g_dev->CreateShaderResourceView(res, &sd, &e->srv);
        if (FAILED(hr)) { if (g_failLogs++ < 6) fw::logf("built-in warp: input view failed 0x%08lX (format %u, bind 0x%X)", hr, d.Format, d.BindFlags); return nullptr; }
    }
    return e;
}

void sweep() {
    for (size_t i = 0; i < g_views.size();) {
        if (g_call - g_views[i].used > 600) { g_views[i] = std::move(g_views.back()); g_views.pop_back(); }
        else i++;
    }
}

typedef HRESULT(WINAPI* D3DCompileFn)(LPCVOID, SIZE_T, LPCSTR, const void*, void*, LPCSTR, LPCSTR, UINT, UINT, ID3DBlob**, ID3DBlob**);

void resetClean() {
    g_cleanTried = false; g_cleanOk = false;
    g_csClean.Reset(); g_csPost.Reset(); g_prevTex.Reset(); g_prevSrv.Reset();
    g_csHoles.Reset(); g_holesDev = nullptr; g_holesShaderFailed = false;
}

// Compile thread: no D3D device, no lock of ours; only D3DCompile (a pure function) and the log. It holds a reference on
// this DLL so it can never run after an unload.
DWORD WINAPI cleanCompileThread(LPVOID self) {
    LARGE_INTEGER t0, t1, q; QueryPerformanceFrequency(&q); QueryPerformanceCounter(&t0);
    bool ok = false;
    HMODULE comp = LoadLibraryW(L"d3dcompiler_47.dll");
    D3DCompileFn compile = comp ? (D3DCompileFn)GetProcAddress(comp, "D3DCompile") : nullptr;
    if (!compile) fw::logf("clean edge fill: d3dcompiler_47.dll not available; the plain fill stays");
    else {
        struct D { const char* n; const char* v; } defs[] = {{"FW_CLEAN", "1"}, {nullptr, nullptr}};
        const char* entries[3] = {"main", "post", "main"};
        const char* names[3] = {"fw_ownwarp_clean", "fw_ownwarp_clean", "fw_ownwarp"};   // [2] = exactly init()'s plain compile
        ok = true;
        for (int i = 0; i < 3 && ok; i++) {
            ID3DBlob* code = nullptr; ID3DBlob* err = nullptr;
            HRESULT hr = compile(kSrc, strlen(kSrc), names[i], i < 2 ? defs : nullptr, nullptr, entries[i], "cs_5_0", 1 << 15 /* O3 */, 0, &code, &err);
            if (FAILED(hr) || !code) { fw::logf("clean edge fill: shader %s did not compile 0x%08lX: %s; the plain fill stays", entries[i], hr, err ? (const char*)err->GetBufferPointer() : "?"); ok = false; if (code) code->Release(); }
            else g_cleanBlob[i] = code;
            if (err) err->Release();
        }
    }
    QueryPerformanceCounter(&t1);
    g_cleanState.store(ok ? 2 : 3);
    if (ok) fw::logf("clean edge fill: shaders compiled in %.0f ms (own thread); used from the next warp", (t1.QuadPart - t0.QuadPart) * 1000.0 / q.QuadPart);
    FreeLibraryAndExitThread((HMODULE)self, 0);
}

// Starts the compile once per process (any thread). Never blocks.
void startCleanCompile() {
    int expect = 0;
    if (!g_cleanState.compare_exchange_strong(expect, 1)) return;
    HMODULE self = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, (LPCWSTR)(void*)&startCleanCompile, &self)) {
        g_cleanState.store(3); fw::logf("clean edge fill: no module handle (%lu); the plain fill stays", GetLastError()); return; }
    HANDLE h = CreateThread(nullptr, 0, cleanCompileThread, self, 0, nullptr);
    if (!h) { FreeLibrary(self); g_cleanState.store(3); fw::logf("clean edge fill: compile thread not started (%lu); the plain fill stays", GetLastError()); return; }
    SetThreadPriority(h, THREAD_PRIORITY_BELOW_NORMAL);   // one core for a few seconds, behind the game's threads
    CloseHandle(h);
}

// Show holes: compile thread (D3DCompile and the log only) and its start (any thread, never blocks, once per process).
DWORD WINAPI holesCompileThread(LPVOID self) {
    LARGE_INTEGER t0, t1, q; QueryPerformanceFrequency(&q); QueryPerformanceCounter(&t0);
    bool ok = false;
    HMODULE comp = LoadLibraryW(L"d3dcompiler_47.dll");
    D3DCompileFn compile = comp ? (D3DCompileFn)GetProcAddress(comp, "D3DCompile") : nullptr;
    if (!compile) fw::logf("show holes: d3dcompiler_47.dll not available");
    else {
        ID3DBlob* code = nullptr; ID3DBlob* err = nullptr;
        HRESULT hr = compile(kHolesSrc, strlen(kHolesSrc), "fw_holes", nullptr, nullptr, "holes", "cs_5_0", 0, 0, &code, &err);
        if (FAILED(hr) || !code) { fw::logf("show holes: shader did not compile 0x%08lX: %s", hr, err ? (const char*)err->GetBufferPointer() : "?"); if (code) code->Release(); }
        else { g_holesBlob = code; ok = true; }
        if (err) err->Release();
    }
    QueryPerformanceCounter(&t1);
    g_holesState.store(ok ? 2 : 3);
    if (ok) fw::logf("show holes: shader compiled in %.0f ms (own thread)", (t1.QuadPart - t0.QuadPart) * 1000.0 / q.QuadPart);
    FreeLibraryAndExitThread((HMODULE)self, 0);
}
void startHolesCompile() {
    int expect = 0;
    if (!g_holesState.compare_exchange_strong(expect, 1)) return;
    HMODULE self = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, (LPCWSTR)(void*)&startHolesCompile, &self)) { g_holesState.store(3); return; }
    HANDLE h = CreateThread(nullptr, 0, holesCompileThread, self, 0, nullptr);
    if (!h) { FreeLibrary(self); g_holesState.store(3); fw::logf("show holes: compile thread not started (%lu)", GetLastError()); return; }
    SetThreadPriority(h, THREAD_PRIORITY_BELOW_NORMAL);
    CloseHandle(h);
}

// Clean-fill shader objects (lock held). False while the code is still compiling (the caller keeps the plain fill).
// "main" for the built-in warp, "post" for the pass after NVIDIA's warp.
bool initClean() {
    if (g_cleanTried) return g_cleanOk;
    int st = g_cleanState.load();
    if (st == 0) { startCleanCompile(); return false; }
    if (st == 1) return false;
    g_cleanTried = true; g_cleanOk = false;
    if (st != 2 || !g_ok || !g_dev) return false;
    ComPtr<ID3D11ComputeShader>* dst[2] = {&g_csClean, &g_csPost};
    for (int i = 0; i < 2; i++) {
        if (!g_cleanBlob[i] || FAILED(g_dev->CreateComputeShader(g_cleanBlob[i]->GetBufferPointer(), g_cleanBlob[i]->GetBufferSize(), nullptr, &*dst[i]))) {
            fw::logf("clean edge fill: CreateComputeShader(%d) failed; the plain fill stays", i); resetClean(); g_cleanTried = true; return false; }
    }
    g_cleanOk = true;
    fw::logf("clean edge fill ready");
    return true;
}

bool init(ID3D11Device* dev) {
    g_tried = true; g_ok = false; g_dev = dev;
    g_cs.Reset(); g_cb.Reset(); g_lin.Reset(); g_pt.Reset(); g_views.clear();
    resetClean();
    if (dev->GetFeatureLevel() < D3D_FEATURE_LEVEL_11_0) { fw::logf("built-in warp: needs Direct3D feature level 11_0, this device has 0x%X", (unsigned)dev->GetFeatureLevel()); return false; }
    HMODULE comp = LoadLibraryW(L"d3dcompiler_47.dll");
    D3DCompileFn compile = comp ? (D3DCompileFn)GetProcAddress(comp, "D3DCompile") : nullptr;
    if (!compile) { fw::logf("built-in warp: d3dcompiler_47.dll not available"); return false; }
    ComPtr<ID3DBlob> code, err;
    HRESULT hr = S_OK;
    if (g_cleanState.load() == 2 && g_cleanBlob[2]) code = g_cleanBlob[2];   // the same compile, already done by the clean-fill thread
    else hr = compile(kSrc, strlen(kSrc), "fw_ownwarp", nullptr, nullptr, "main", "cs_5_0", 1 << 15 /* O3 */, 0, &code, &err);
    if (FAILED(hr)) { fw::logf("built-in warp: shader did not compile 0x%08lX: %s", hr, err ? (const char*)err->GetBufferPointer() : "?"); return false; }
    if (FAILED(dev->CreateComputeShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &g_cs))) { fw::logf("built-in warp: CreateComputeShader failed"); return false; }
    D3D11_BUFFER_DESC bd{}; bd.ByteWidth = sizeof(CB); bd.Usage = D3D11_USAGE_DEFAULT; bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    if (FAILED(dev->CreateBuffer(&bd, nullptr, &g_cb))) return false;
    D3D11_SAMPLER_DESC sd{}; sd.AddressU = sd.AddressV = sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP; sd.MaxLOD = D3D11_FLOAT32_MAX;
    sd.Filter = D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;
    if (FAILED(dev->CreateSamplerState(&sd, &g_lin))) return false;
    sd.Filter = D3D11_FILTER_MIN_MAG_MIP_POINT;
    if (FAILED(dev->CreateSamplerState(&sd, &g_pt))) return false;
    g_ok = true;
    fw::logf("built-in warp ready (compute shader, any graphics card; device %p)", (void*)dev);
    return true;
}

// Matrices and flags for one warp (shared by the warp and the post pass). Leaves flag 2 off when there is nothing to warp.
void fillCB(CB& cb, float (*mats)[16], int depthInverted, int warp, const View* vo, bool haveMask) {
    bool doWarp = warp != 0;
    if (doWarp) {
        double vt[16], pt[16], vr[16], pr[16], vpt[16], vpr[16], ivpt[16], ivpr[16], a[16], b[16];
        for (int i = 0; i < 16; i++) { vt[i] = mats[0][i]; pt[i] = mats[1][i]; vr[i] = mats[2][i]; pr[i] = mats[3][i]; }
        mul(pt, vt, vpt); mul(pr, vr, vpr);
        if (invert(vpt, ivpt) && invert(vpr, ivpr)) {
            mul(vpr, ivpt, a); mul(vpt, ivpr, b);
            for (int i = 0; i < 16; i++) { cb.A[i] = (float)a[i]; cb.B[i] = (float)b[i]; if (!std::isfinite(cb.A[i]) || !std::isfinite(cb.B[i])) doWarp = false; }
        } else doWarp = false;                               // unusable matrices: show the frame as rendered
    }
    cb.outSize[0] = (float)vo->w; cb.outSize[1] = (float)vo->h;
    cb.invOut[0] = 1.0f / vo->w; cb.invOut[1] = 1.0f / vo->h;
    cb.flags = (haveMask ? 1u : 0u) | (doWarp ? 2u : 0u) | (depthInverted ? 4u : 0u);
    // Did the camera position change (not only its direction)? Compare the two camera positions: -R^T t of each view.
    bool moved = false;
    if (doWarp) {
        double pos[2][3];
        for (int v = 0; v < 2; v++) { const float* m = mats[v == 0 ? 0 : 2];
            for (int i = 0; i < 3; i++) pos[v][i] = -((double)m[i * 4 + 0] * m[12] + (double)m[i * 4 + 1] * m[13] + (double)m[i * 4 + 2] * m[14]); }
        double dx = pos[0][0] - pos[1][0], dy = pos[0][1] - pos[1][1], dz = pos[0][2] - pos[1][2];
        moved = dx * dx + dy * dy + dz * dz > 1e-8;          // more than 0.1 mm
    }
    if (moved) cb.flags |= 8u;
    if (fw::tuning(25) != 0) cb.flags |= 16u;
    cb.iters = 5; cb.convergePx = 0.25f; cb.marchPx = 0.14f * (float)vo->w;
    // rendered projection, element (row r, column c) = m[c * 4 + r]: P22, P23, P32, P33 (clean fill: view distance)
    if (doWarp) { const float* pr = mats[3]; cb.linZ[0] = pr[10]; cb.linZ[1] = pr[14]; cb.linZ[2] = pr[11]; cb.linZ[3] = pr[15]; }
}
}  // namespace

namespace fw {
int cleanFillBits();   // fwnative.cpp: 0 off; 1 built-in warp fill, 2 NVIDIA post pass: holes, 4 NVIDIA post pass: dither pixels
}

namespace fw {
// Game render event, lock held. Cached views also hold textures alive. Age them even
// when NVIDIA is running without either post pass and viewFor is never called.
void ageWarpTextures() {
    ++g_call;
    if ((g_call & 63) == 0) sweep();
    if (g_prevTex && ++g_prevIdle > 600) { g_prevSrv.Reset(); g_prevTex.Reset(); }
}

void dropWarpTextures() {
    g_views.clear(); g_prevSrv.Reset(); g_prevTex.Reset();
}

// Clean edge fill: start compiling its shaders now (any thread, never blocks; once per process). FwSetCleanEdgeFill(1).
void ownCleanPrepare() { startCleanCompile(); }
// 0 not started, 1 compiling, 2 ready, 3 failed (tests)
int ownCleanState() { return g_cleanState.load(); }

bool ownReady(ID3D11Device* dev) {
    if (!dev) return false;
    if (!g_tried || dev != g_dev) init(dev);
    return g_ok;
}

// The game's render targets are taken off the output merger for the time of a compute pass and put back after it. In the
// game the colour picture (or the output) can still be bound as a render target when the render event runs; D3D11 then
// refuses it as a compute input (the slot is filled with NULL) and the warp writes a black picture. Found in the game on
// 12 Dec (0.6.7, built-in warp, every game frame black; the test program never has a target bound at that moment).
struct OmHold {
    ID3D11DeviceContext* c; ID3D11RenderTargetView* rtv[D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT] = {}; ID3D11DepthStencilView* dsv = nullptr;
    explicit OmHold(ID3D11DeviceContext* ctx) : c(ctx) {
        c->OMGetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, rtv, &dsv);
        c->OMSetRenderTargets(0, nullptr, nullptr);
    }
    ~OmHold() {
        c->OMSetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, rtv, dsv);
        for (auto* r : rtv) if (r) r->Release();
        if (dsv) dsv->Release();
    }
    OmHold(const OmHold&) = delete; OmHold& operator=(const OmHold&) = delete;
};

void ownRelease() {
    g_cs.Reset(); g_cb.Reset(); g_lin.Reset(); g_pt.Reset(); g_views.clear();
    resetClean();
    g_tried = false; g_ok = false; g_dev = nullptr;
}

// Same contract as ngxWarp. Returns 1 on success (NGX's success value), 0xBAD0F0xx on failure.
uint32_t ownWarp(ID3D11DeviceContext* ctx, ID3D11Resource* color, ID3D11Resource* depth, ID3D11Resource* mask, ID3D11Resource* output,
                 float (*mats)[16], int depthInverted, int warp, float* cpuMs) {
    LARGE_INTEGER t0, t1, q; QueryPerformanceFrequency(&q); QueryPerformanceCounter(&t0);
    if (cpuMs) *cpuMs = 0;
    ComPtr<ID3D11Device> dev; ctx->GetDevice(&dev);
    if (!ownReady(dev.Get())) return 0xBAD0F001u;
    ++g_call;
    if ((g_call & 63) == 0) sweep();
    View* vc = viewFor(color, false);
    View* vd = viewFor(depth, false);
    View* vo = viewFor(output, true);
    View* vm = mask ? viewFor(mask, false) : nullptr;       // a mask we cannot read is treated as no mask
    if (!vc || !vd || !vo) return 0xBAD0F002u;
    // viewFor may have grown the vector: take the pointers again
    vc = viewFor(color, false); vd = viewFor(depth, false); vo = viewFor(output, true); vm = mask && vm ? viewFor(mask, false) : nullptr;
    if (!vc || !vd || !vo) return 0xBAD0F002u;

    CB cb{};
    fillCB(cb, mats, depthInverted, warp, vo, vm != nullptr);
    bool clean = (fw::cleanFillBits() & 1) && (cb.flags & 2u) && initClean();
    if (clean) cb.flags |= 32u;
    ID3D11ComputeShader* cs = clean ? g_csClean.Get() : g_cs.Get();

    // Keep what the game had on the compute stage and put it back afterwards.
    ComPtr<ID3D11ComputeShader> oCs; ID3D11ClassInstance* oCi[8] = {}; UINT nCi = 8;
    ComPtr<ID3D11Buffer> oCb; ComPtr<ID3D11SamplerState> oS0, oS1;
    OmHold om(ctx);   // see OmHold: nothing of the game's stays bound as a render target during the pass
    ctx->CSGetShader(&oCs, oCi, &nCi);
    ctx->CSGetConstantBuffers(0, 1, &oCb);
    ctx->CSGetSamplers(0, 1, &oS0); ctx->CSGetSamplers(1, 1, &oS1);

    ctx->UpdateSubresource(g_cb.Get(), 0, nullptr, &cb, 0, 0);
    ID3D11ShaderResourceView* srvs[3] = {vc->srv.Get(), vd->srv.Get(), vm ? vm->srv.Get() : nullptr};
    ID3D11UnorderedAccessView* uav[1] = {vo->uav.Get()};
    ID3D11SamplerState* smp[2] = {g_lin.Get(), g_pt.Get()};
    ID3D11Buffer* cbs[1] = {g_cb.Get()};
    ctx->CSSetShader(cs, nullptr, 0);
    ctx->CSSetConstantBuffers(0, 1, cbs);
    ctx->CSSetSamplers(0, 2, smp);
    ctx->CSSetShaderResources(0, 3, srvs);
    ctx->CSSetUnorderedAccessViews(0, 1, uav, nullptr);
    ctx->Dispatch((vo->w + 7) / 8, (vo->h + 7) / 8, 1);

    ID3D11ShaderResourceView* nSrv[3] = {}; ID3D11UnorderedAccessView* nUav[1] = {};
    ctx->CSSetUnorderedAccessViews(0, 1, nUav, nullptr);
    ctx->CSSetShaderResources(0, 3, nSrv);
    ID3D11Buffer* rcb[1] = {oCb.Get()}; ID3D11SamplerState* rs[2] = {oS0.Get(), oS1.Get()};
    ctx->CSSetConstantBuffers(0, 1, rcb);
    ctx->CSSetSamplers(0, 2, rs);
    ctx->CSSetShader(oCs.Get(), oCi, nCi);
    for (UINT i = 0; i < nCi && i < 8; i++) if (oCi[i]) oCi[i]->Release();

    QueryPerformanceCounter(&t1);
    if (cpuMs) *cpuMs = float((t1.QuadPart - t0.QuadPart) * 1000.0 / q.QuadPart);
    return 1u;
}

// The two NVIDIA passes run serially under the lock and unbind before returning.
// Copy afresh for each: the holes pass can have changed the pixels the fill sees.
static bool copyOutput(ID3D11Device* dev, ID3D11DeviceContext* ctx, ID3D11Resource* output) {
    g_prevIdle = 0;
    ComPtr<ID3D11Texture2D> outTex;
    if (FAILED(output->QueryInterface(IID_PPV_ARGS(&outTex)))) return false;
    D3D11_TEXTURE2D_DESC od{}; outTex->GetDesc(&od);
    D3D11_TEXTURE2D_DESC pd{}; if (g_prevTex) g_prevTex->GetDesc(&pd);
    if (!g_prevTex || pd.Width != od.Width || pd.Height != od.Height || pd.Format != od.Format || pd.MipLevels != od.MipLevels || pd.ArraySize != od.ArraySize) {
        g_prevTex.Reset(); g_prevSrv.Reset();
        D3D11_TEXTURE2D_DESC nd = od; nd.BindFlags = D3D11_BIND_SHADER_RESOURCE; nd.CPUAccessFlags = 0; nd.MiscFlags = 0; nd.Usage = D3D11_USAGE_DEFAULT;
        HRESULT hr = dev->CreateTexture2D(&nd, nullptr, &g_prevTex);
        if (SUCCEEDED(hr)) {
            D3D11_SHADER_RESOURCE_VIEW_DESC sd{}; sd.Format = typed(od.Format); sd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; sd.Texture2D.MipLevels = 1;
            hr = dev->CreateShaderResourceView(g_prevTex.Get(), &sd, &g_prevSrv);
        }
        if (FAILED(hr)) { g_prevTex.Reset(); g_prevSrv.Reset(); if (g_postFailLogs++ < 3) fw::logf("warp post pass: copy of NVIDIA's output not possible 0x%08lX (format %u); pass skipped", hr, od.Format); return false; }
        fw::logf("post pass after NVIDIA's warp: %ux%u format %u", od.Width, od.Height, od.Format);
    }
    ctx->CopyResource(g_prevTex.Get(), outTex.Get());
    return true;
}

// Clean edge fill after NVIDIA's warp (lock held, after a successful evaluate with warp = 1). Writes only pixels that NVIDIA
// filled with the un-warped picture although the warp moves them (see the shader). bits: 2 holes, 4 dither pixels.
// Returns 1 when it ran, 0 while its shaders are still compiling (nothing changed, nothing to log), -1 (and changes
// nothing) on any problem; the caller keeps NVIDIA's output as it is.
int ownPostFill(ID3D11DeviceContext* ctx, ID3D11Resource* color, ID3D11Resource* depth, ID3D11Resource* mask, ID3D11Resource* output,
                 float (*mats)[16], int depthInverted, int bits) {
    if (!ctx || !color || !depth || !output || !(bits & 6)) return -1;
    if (color == output) return -1;                          // read and written at once: never (NVIDIA writes a separate output)
    int st = g_cleanState.load();
    if (st == 0 || st == 1) { startCleanCompile(); return 0; }   // compiling on its own thread: NVIDIA's own fill until then
    ComPtr<ID3D11Device> dev; ctx->GetDevice(&dev);
    if (!dev || !ownReady(dev.Get()) || !initClean()) return -1;
    ++g_call;
    if ((g_call & 63) == 0) sweep();
    View* vc = viewFor(color, false);
    View* vd = viewFor(depth, false);
    View* vo = viewFor(output, true);
    View* vm = mask ? viewFor(mask, false) : nullptr;
    if (!vc || !vd || !vo) return -1;
    vc = viewFor(color, false); vd = viewFor(depth, false); vo = viewFor(output, true); vm = mask && vm ? viewFor(mask, false) : nullptr;
    if (!vc || !vd || !vo) return -1;
    if (vc->w != vo->w || vc->h != vo->h) return -1;      // NVIDIA's un-warped fill is the input at the same pixel: sizes must match
    CB cb{};
    fillCB(cb, mats, depthInverted, 1, vo, vm != nullptr);
    if (!(cb.flags & 2u)) return -1;
    cb.flags = (cb.flags & ~(2u | 16u)) | ((bits & 2) ? 64u : 0u) | ((bits & 4) ? 128u : 0u);
    if (!(cb.flags & 8u)) {
        // Turn only (no camera move): the warp is the same for every depth. If no point of a 5x5 grid moves by half a pixel,
        // no pixel moves by the 1 px the shader needs before it writes anything: skip the copy and the dispatch.
        double maxPx = 0; bool sure = true;
        for (int gy = 0; gy <= 4 && sure; gy++) for (int gx = 0; gx <= 4 && sure; gx++) {
            double nx = gx * 0.5 - 1.0, ny = gy * 0.5 - 1.0, v[4] = {nx, ny, 0.5, 1.0}, h[4];
            for (int r = 0; r < 4; r++) { h[r] = 0; for (int c = 0; c < 4; c++) h[r] += (double)cb.A[c * 4 + r] * v[c]; }
            if (!(h[3] > 1e-6)) { sure = false; break; }
            double dx = (h[0] / h[3] - nx) * 0.5 * vo->w, dy = (h[1] / h[3] - ny) * 0.5 * vo->h, d = sqrt(dx * dx + dy * dy);
            if (!(d < 1e6)) { sure = false; break; }
            if (d > maxPx) maxPx = d;
        }
        if (sure && maxPx < 0.5) return 1;
    }

    if (!copyOutput(dev.Get(), ctx, output)) return -1;
    ComPtr<ID3D11ComputeShader> oCs; ID3D11ClassInstance* oCi[8] = {}; UINT nCi = 8;
    ComPtr<ID3D11Buffer> oCb; ComPtr<ID3D11SamplerState> oS0, oS1;
    OmHold om(ctx);   // see OmHold: nothing of the game's stays bound as a render target during the pass
    ctx->CSGetShader(&oCs, oCi, &nCi);
    ctx->CSGetConstantBuffers(0, 1, &oCb);
    ctx->CSGetSamplers(0, 1, &oS0); ctx->CSGetSamplers(1, 1, &oS1);

    ctx->UpdateSubresource(g_cb.Get(), 0, nullptr, &cb, 0, 0);
    ID3D11ShaderResourceView* srvs[4] = {vc->srv.Get(), vd->srv.Get(), vm ? vm->srv.Get() : nullptr, g_prevSrv.Get()};
    ID3D11UnorderedAccessView* uav[1] = {vo->uav.Get()};
    ID3D11SamplerState* smp[2] = {g_lin.Get(), g_pt.Get()};
    ID3D11Buffer* cbs[1] = {g_cb.Get()};
    ctx->CSSetShader(g_csPost.Get(), nullptr, 0);
    ctx->CSSetConstantBuffers(0, 1, cbs);
    ctx->CSSetSamplers(0, 2, smp);
    ctx->CSSetShaderResources(0, 4, srvs);
    ctx->CSSetUnorderedAccessViews(0, 1, uav, nullptr);
    ctx->Dispatch((vo->w + 7) / 8, (vo->h + 7) / 8, 1);

    ID3D11ShaderResourceView* nSrv[4] = {}; ID3D11UnorderedAccessView* nUav[1] = {};
    ctx->CSSetUnorderedAccessViews(0, 1, nUav, nullptr);
    ctx->CSSetShaderResources(0, 4, nSrv);
    ID3D11Buffer* rcb[1] = {oCb.Get()}; ID3D11SamplerState* rs[2] = {oS0.Get(), oS1.Get()};
    ctx->CSSetConstantBuffers(0, 1, rcb);
    ctx->CSSetSamplers(0, 2, rs);
    ctx->CSSetShader(oCs.Get(), oCi, nCi);
    for (UINT i = 0; i < nCi && i < 8; i++) if (oCi[i]) oCi[i]->Release();
    return 1;
}

void ownHolesPrepare() { startHolesCompile(); }

// Show holes (tuning 41), lock held, after a successful warp with warp = 1 (either backend). See kHolesSrc. Leaves the
// compute stage as it found it, like ownWarp.
int ownHoles(ID3D11DeviceContext* ctx, ID3D11Resource* color, ID3D11Resource* depth, ID3D11Resource* mask, ID3D11Resource* output,
             float (*mats)[16], int depthInverted, int nvidia) {
    if (!ctx || !color || !depth || !output || color == output) return -1;
    int st = g_holesState.load();
    if (st == 0 || st == 1) { startHolesCompile(); return 0; }
    if (st != 2 || !g_holesBlob) return -1;
    ComPtr<ID3D11Device> dev; ctx->GetDevice(&dev);
    if (!dev || !ownReady(dev.Get())) return -1;        // views, samplers and the constant buffer of the built-in warp
    if (g_holesDev != g_dev) { g_csHoles.Reset(); g_holesShaderFailed = false; g_holesDev = g_dev; }
    if (!g_csHoles) {
        if (g_holesShaderFailed) return -1;
        if (FAILED(g_dev->CreateComputeShader(g_holesBlob->GetBufferPointer(), g_holesBlob->GetBufferSize(), nullptr, &g_csHoles))) {
            g_holesShaderFailed = true; fw::logf("show holes: CreateComputeShader failed"); return -1; }
        fw::logf("show holes: on (%s)", nvidia ? "NVIDIA's warp" : "built-in warp");
    }
    ++g_call;
    if ((g_call & 63) == 0) sweep();
    View* vc = viewFor(color, false);
    View* vd = viewFor(depth, false);
    View* vo = viewFor(output, true);
    View* vm = mask ? viewFor(mask, false) : nullptr;
    if (!vc || !vd || !vo) return -1;
    vc = viewFor(color, false); vd = viewFor(depth, false); vo = viewFor(output, true); vm = mask && vm ? viewFor(mask, false) : nullptr;
    if (!vc || !vd || !vo) return -1;
    if (vc->w != vo->w || vc->h != vo->h) return -1;      // the un-warped pixel at the same place: sizes must match
    ID3D11ShaderResourceView* prevSrv = nullptr;
    if (nvidia) {   // a copy of NVIDIA's output (it cannot be read through its own UAV on Direct3D 11)
        if (!copyOutput(dev.Get(), ctx, output)) return -1;
        prevSrv = g_prevSrv.Get();
    }
    CB cb{};
    fillCB(cb, mats, depthInverted, 1, vo, vm != nullptr);
    if (!(cb.flags & 2u)) return -1;                         // unusable matrices: the warp showed the frame as rendered
    cb.flags = (cb.flags & ~(2u | 16u)) | (nvidia ? 512u : 0u);

    ComPtr<ID3D11ComputeShader> oCs; ID3D11ClassInstance* oCi[8] = {}; UINT nCi = 8;
    ComPtr<ID3D11Buffer> oCb; ComPtr<ID3D11SamplerState> oS0, oS1;
    OmHold om(ctx);   // see OmHold: nothing of the game's stays bound as a render target during the pass
    ctx->CSGetShader(&oCs, oCi, &nCi);
    ctx->CSGetConstantBuffers(0, 1, &oCb);
    ctx->CSGetSamplers(0, 1, &oS0); ctx->CSGetSamplers(1, 1, &oS1);

    ctx->UpdateSubresource(g_cb.Get(), 0, nullptr, &cb, 0, 0);
    ID3D11ShaderResourceView* srvs[4] = {vc->srv.Get(), vd->srv.Get(), vm ? vm->srv.Get() : nullptr, prevSrv};
    ID3D11UnorderedAccessView* uav[1] = {vo->uav.Get()};
    ID3D11SamplerState* smp[2] = {g_lin.Get(), g_pt.Get()};
    ID3D11Buffer* cbs[1] = {g_cb.Get()};
    ctx->CSSetShader(g_csHoles.Get(), nullptr, 0);
    ctx->CSSetConstantBuffers(0, 1, cbs);
    ctx->CSSetSamplers(0, 2, smp);
    ctx->CSSetShaderResources(0, 4, srvs);
    ctx->CSSetUnorderedAccessViews(0, 1, uav, nullptr);
    ctx->Dispatch((vo->w + 7) / 8, (vo->h + 7) / 8, 1);

    ID3D11ShaderResourceView* nSrv[4] = {}; ID3D11UnorderedAccessView* nUav[1] = {};
    ctx->CSSetUnorderedAccessViews(0, 1, nUav, nullptr);
    ctx->CSSetShaderResources(0, 4, nSrv);
    ID3D11Buffer* rcb[1] = {oCb.Get()}; ID3D11SamplerState* rs[2] = {oS0.Get(), oS1.Get()};
    ctx->CSSetConstantBuffers(0, 1, rcb);
    ctx->CSSetSamplers(0, 2, rs);
    ctx->CSSetShader(oCs.Get(), oCi, nCi);
    for (UINT i = 0; i < nCi && i < 8; i++) if (oCi[i]) oCi[i]->Release();
    return 1;
}
}  // namespace fw

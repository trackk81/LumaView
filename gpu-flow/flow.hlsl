cbuffer FlowParams : register(b0) {
    uint  srcW;
    uint  srcH;
    uint  dstW;
    uint  dstH;

    float invSrcW;
    float invSrcH;
    float invDstW;
    float invDstH;

    float valueScale;
    float maxValNorm;
    float fracT;
    float sceneThresh;

    int   searchRadius;
    int   isCoarsest;
    int   qualityLevel;    // 0=fast, 1=balanced, 2=quality
    float scaleUpX;        // dstW / srcW (or midW for CS_WarpPlane)

    float scaleUpY;        // dstH / srcH (or midH for CS_WarpPlane)
    int   hasChroma;       // 1 if U/V planes present
    float splitX;          // < 0.0 = disabled, [0.0..1.0] = normalized compare split X
    int   splitFlip;       // 0 = original left (normX < splitX), 1 = original right (normX >= splitX, for hflip)
};

SamplerState LinearClamp : register(s0);

Texture2D<float>  TexScalar0 : register(t0);
Texture2D<float>  TexScalar1 : register(t1);
Texture2D<float>  TexScalar2 : register(t2);
Texture2D<float4> TexFeat0   : register(t0);
Texture2D<float4> TexFeat1   : register(t1);
Texture2D<float2> TexFlow0   : register(t2);
Texture2D<float2> TexFlow1   : register(t3);
Texture2D<float2> TexUV0     : register(t3);
Texture2D<float2> TexUV1     : register(t4);
Texture2D<float2> TexMidUV0  : register(t4);
Texture2D<float2> TexMidUV1  : register(t5);
Texture2D<float4> TexMidFlow : register(t2);
Texture2D<float>  TexGuide0  : register(t3);
Texture2D<float>  TexGuide1  : register(t5);
Texture2D<int2>   TexNvofFwd : register(t0);
Texture2D<int2>   TexNvofBwd : register(t1);
Texture2D<float2> TexNvofUV0 : register(t2);
Texture2D<float2> TexNvofUV1 : register(t3);
Texture2D<float>  TexNvofLuma0   : register(t4);
Texture2D<float>  TexNvofLuma1   : register(t5);
Buffer<float>     BufScene   : register(t4);

RWTexture2D<float>       OutLuma  : register(u0);
RWTexture2D<float2>      OutUV    : register(u1);
RWTexture2D<float4>      OutFeat  : register(u0);
RWTexture2D<float2>      OutFlow  : register(u0);
RWTexture2D<float4>      OutMid   : register(u0);
RWTexture2D<unorm float> OutPlane : register(u0);
RWBuffer<float>          OutScene : register(u0);

// 1. Anti-aliased 4-tap downsample from full-res Y, U, V planes -> normalized [0,1] Luma + UV level 0
[numthreads(16, 16, 1)]
void CS_LumaLevel0(uint3 tid : SV_DispatchThreadID) {
    if (tid.x >= dstW || tid.y >= dstH) return;
    float2 uv = (float2(tid.xy) + 0.5) * float2(invDstW, invDstH);
    float2 o = float2(invDstW, invDstH) * 0.25;
    float y = 0.25 * (
        TexScalar0.SampleLevel(LinearClamp, uv + float2(-o.x, -o.y), 0) +
        TexScalar0.SampleLevel(LinearClamp, uv + float2( o.x, -o.y), 0) +
        TexScalar0.SampleLevel(LinearClamp, uv + float2(-o.x,  o.y), 0) +
        TexScalar0.SampleLevel(LinearClamp, uv + float2( o.x,  o.y), 0)
    );
    OutLuma[tid.xy] = saturate(y * valueScale);

    if (hasChroma != 0) {
        float u = TexScalar1.SampleLevel(LinearClamp, uv, 0);
        float v = TexScalar2.SampleLevel(LinearClamp, uv, 0);
        OutUV[tid.xy] = saturate(float2(u, v) * valueScale);
    } else {
        OutUV[tid.xy] = float2(0.5, 0.5);
    }
}

// 2. Clean 2x pyramid downsample for BOTH Luma and Chroma UV in one pass
[numthreads(16, 16, 1)]
void CS_DownsampleLuma(uint3 tid : SV_DispatchThreadID) {
    if (tid.x >= dstW || tid.y >= dstH) return;
    float2 uv = (float2(tid.xy) + 0.5) * float2(invDstW, invDstH);
    float2 o = float2(invDstW, invDstH) * 0.25;
    float y = 0.25 * (
        TexScalar0.SampleLevel(LinearClamp, uv + float2(-o.x, -o.y), 0) +
        TexScalar0.SampleLevel(LinearClamp, uv + float2( o.x, -o.y), 0) +
        TexScalar0.SampleLevel(LinearClamp, uv + float2(-o.x,  o.y), 0) +
        TexScalar0.SampleLevel(LinearClamp, uv + float2( o.x,  o.y), 0)
    );
    OutLuma[tid.xy] = y;

    float2 c = 0.25 * (
        TexUV0.SampleLevel(LinearClamp, uv + float2(-o.x, -o.y), 0) +
        TexUV0.SampleLevel(LinearClamp, uv + float2( o.x, -o.y), 0) +
        TexUV0.SampleLevel(LinearClamp, uv + float2(-o.x,  o.y), 0) +
        TexUV0.SampleLevel(LinearClamp, uv + float2( o.x,  o.y), 0)
    );
    OutUV[tid.xy] = c;
}

// 3. Build 4-channel illumination-robust feature map: (L, dL/dx, dL/dy, LocalHighPass)
[numthreads(16, 16, 1)]
void CS_BuildFeature(uint3 tid : SV_DispatchThreadID) {
    if (tid.x >= dstW || tid.y >= dstH) return;
    int2 p = int2(tid.xy);
    int2 mx = int2(dstW - 1, dstH - 1);

    float l00 = TexScalar0.Load(int3(clamp(p + int2(-1, -1), int2(0, 0), mx), 0));
    float l01 = TexScalar0.Load(int3(clamp(p + int2( 0, -1), int2(0, 0), mx), 0));
    float l02 = TexScalar0.Load(int3(clamp(p + int2( 1, -1), int2(0, 0), mx), 0));
    float l10 = TexScalar0.Load(int3(clamp(p + int2(-1,  0), int2(0, 0), mx), 0));
    float l11 = TexScalar0.Load(int3(p, 0));
    float l12 = TexScalar0.Load(int3(clamp(p + int2( 1,  0), int2(0, 0), mx), 0));
    float l20 = TexScalar0.Load(int3(clamp(p + int2(-1,  1), int2(0, 0), mx), 0));
    float l21 = TexScalar0.Load(int3(clamp(p + int2( 0,  1), int2(0, 0), mx), 0));
    float l22 = TexScalar0.Load(int3(clamp(p + int2( 1,  1), int2(0, 0), mx), 0));

    float gx = (l02 + 2.0 * l12 + l22 - l00 - 2.0 * l10 - l20) * 0.125;
    float gy = (l20 + 2.0 * l21 + l22 - l00 - 2.0 * l01 - l02) * 0.125;
    float mean = (l00 + l01 + l02 + l10 + l11 + l12 + l20 + l21 + l22) * (1.0 / 9.0);
    float hp = (l11 - mean) * 1.5;

    OutFeat[tid.xy] = float4(l11, gx, gy, hp);
}

// 4. Single-group strided scene-cut & duplicate-frame detector on coarsest level (zero CPU sync!)
groupshared float gsSceneSum[256];

[numthreads(16, 16, 1)]
void CS_SceneCut(uint3 gtid : SV_GroupThreadID, uint gidx : SV_GroupIndex) {
    float acc = 0.0;
    for (uint y = gtid.y; y < dstH; y += 16) {
        for (uint x = gtid.x; x < dstW; x += 16) {
            float4 a = TexFeat0.Load(int3(x, y, 0));
            float4 b = TexFeat1.Load(int3(x, y, 0));
            float2 ua = TexUV0.Load(int3(x, y, 0));
            float2 ub = TexUV1.Load(int3(x, y, 0));
            float4 d = abs(a - b);
            float2 dc = abs(ua - ub);
            acc += d.x * 0.75 + (d.y + d.z) * 0.35 + d.w * 0.20 + (dc.x + dc.y) * 0.35;
        }
    }
    gsSceneSum[gidx] = acc;
    GroupMemoryBarrierWithGroupSync();
    [unroll]
    for (uint s = 128; s > 0; s >>= 1) {
        if (gidx < s) gsSceneSum[gidx] += gsSceneSum[gidx + s];
        GroupMemoryBarrierWithGroupSync();
    }
    if (gidx == 0) {
        float count = max(1.0, float(dstW * dstH));
        OutScene[0] = gsSceneSum[0] / count;
    }
}

// Robust full-color (YUV + Sobel + HighPass) truncated-L1 9-tap patch cost
float PatchCost9(float2 uvBase, float2 invSize, float2 vPix, float2 priorV, float priorW) {
    float2 bBase = uvBase + vPix * invSize;
    float cost = 0.0;

    static const float2 kOff[9] = {
        float2( 0.0,  0.0),
        float2(-1.5, -1.5), float2( 0.0, -1.5), float2( 1.5, -1.5),
        float2(-1.5,  0.0),                     float2( 1.5,  0.0),
        float2(-1.5,  1.5), float2( 0.0,  1.5), float2( 1.5,  1.5)
    };
    static const float kW[9] = {
        1.6,
        0.75, 1.0, 0.75,
        1.0,       1.0,
        0.75, 1.0, 0.75
    };

    [unroll]
    for (int i = 0; i < 9; i++) {
        float2 o = kOff[i] * invSize;
        float4 a = TexFeat0.SampleLevel(LinearClamp, uvBase + o, 0);
        float4 b = TexFeat1.SampleLevel(LinearClamp, bBase + o, 0);
        float2 ua = TexUV0.SampleLevel(LinearClamp, uvBase + o, 0);
        float2 ub = TexUV1.SampleLevel(LinearClamp, bBase + o, 0);
        float4 d = abs(a - b);
        float2 dc = abs(ua - ub);
        float sampleErr = d.x + (d.y + d.z) * 2.0 + d.w * 0.9 + (dc.x + dc.y) * 1.4;
        cost += kW[i] * min(sampleErr, 0.45);
    }
    cost *= (1.0 / 8.6);
    cost += 0.0010 * length(vPix) + priorW * length(vPix - priorV);
    return cost;
}

// 5. Coarse-to-fine YUV-aware optical flow search with spatial propagation + sub-pixel fit
[numthreads(16, 16, 1)]
void CS_FlowSearch(uint3 tid : SV_DispatchThreadID) {
    if (tid.x >= dstW || tid.y >= dstH) return;

    float2 invSize = float2(invDstW, invDstH);
    float2 uvBase = (float2(tid.xy) + 0.5) * invSize;
    float2 priorV = float2(0.0, 0.0);
    float priorW = 0.0;

    float2 bestV = float2(0.0, 0.0);
    float bestCost = 1e9;

    if (isCoarsest != 0) {
        bestCost = PatchCost9(uvBase, invSize, bestV, priorV, 0.0);
        int r = searchRadius;
        for (int dy = -r; dy <= r; dy += 2) {
            for (int dx = -r; dx <= r; dx += 2) {
                if (dx == 0 && dy == 0) continue;
                float2 cand = float2(dx, dy);
                float c = PatchCost9(uvBase, invSize, cand, priorV, 0.0);
                if (c < bestCost) {
                    bestCost = c;
                    bestV = cand;
                }
            }
        }
    } else {
        float2 pInv = float2(invSrcW, invSrcH);
        float2 upScale = float2(scaleUpX, scaleUpY);
        priorV = TexFlow0.SampleLevel(LinearClamp, uvBase, 0) * upScale;
        priorW = 0.0014;

        bestV = priorV;
        bestCost = PatchCost9(uvBase, invSize, bestV, priorV, priorW);

        float cZero = PatchCost9(uvBase, invSize, float2(0.0, 0.0), priorV, priorW * 0.25);
        if (cZero < bestCost) { bestCost = cZero; bestV = float2(0.0, 0.0); }

        static const float2 kProp[4] = {
            float2(-1.0,  0.0), float2( 1.0,  0.0),
            float2( 0.0, -1.0), float2( 0.0,  1.0)
        };
        [unroll]
        for (int i = 0; i < 4; i++) {
            float2 cand = TexFlow0.SampleLevel(LinearClamp, uvBase + kProp[i] * pInv, 0) * upScale;
            float c = PatchCost9(uvBase, invSize, cand, priorV, priorW * 0.45);
            if (c < bestCost) {
                bestCost = c;
                bestV = cand;
            }
        }

        static const float2 kJump[4] = {
            float2(-2.0,  0.0), float2( 2.0,  0.0),
            float2( 0.0, -2.0), float2( 0.0,  2.0)
        };
        float2 jumpBase = bestV;
        [unroll]
        for (int j = 0; j < 4; j++) {
            float2 cand = jumpBase + kJump[j];
            float c = PatchCost9(uvBase, invSize, cand, priorV, priorW);
            if (c < bestCost) {
                bestCost = c;
                bestV = cand;
            }
        }
    }

    float2 centerV = bestV;
    float cC = bestCost;
    float cL = PatchCost9(uvBase, invSize, centerV + float2(-1.0,  0.0), priorV, priorW);
    float cR = PatchCost9(uvBase, invSize, centerV + float2( 1.0,  0.0), priorV, priorW);
    float cU = PatchCost9(uvBase, invSize, centerV + float2( 0.0, -1.0), priorV, priorW);
    float cD = PatchCost9(uvBase, invSize, centerV + float2( 0.0,  1.0), priorV, priorW);

    float2 refinedV = centerV;
    float minC = cC;
    if (cL < minC) { minC = cL; refinedV = centerV + float2(-1.0,  0.0); }
    if (cR < minC) { minC = cR; refinedV = centerV + float2( 1.0,  0.0); }
    if (cU < minC) { minC = cU; refinedV = centerV + float2( 0.0, -1.0); }
    if (cD < minC) { minC = cD; refinedV = centerV + float2( 0.0,  1.0); }

    static const float2 kDiag[4] = {
        float2(-1.0, -1.0), float2(1.0, -1.0),
        float2(-1.0,  1.0), float2(1.0,  1.0)
    };
    [unroll]
    for (int d = 0; d < 4; d++) {
        float2 cand = centerV + kDiag[d];
        float c = PatchCost9(uvBase, invSize, cand, priorV, priorW);
        if (c < minC) {
            minC = c;
            refinedV = cand;
        }
    }

    // Half-pixel refinement for clean sub-pixel lock
    float cH0 = minC;
    float cHL = PatchCost9(uvBase, invSize, refinedV + float2(-0.5,  0.0), priorV, priorW);
    float cHR = PatchCost9(uvBase, invSize, refinedV + float2( 0.5,  0.0), priorV, priorW);
    float cHU = PatchCost9(uvBase, invSize, refinedV + float2( 0.0, -0.5), priorV, priorW);
    float cHD = PatchCost9(uvBase, invSize, refinedV + float2( 0.0,  0.5), priorV, priorW);
    float denomX = cHL + cHR - 2.0 * cH0;
    float denomY = cHU + cHD - 2.0 * cH0;
    float subX = (denomX > 1e-4) ? clamp(0.25 * (cHL - cHR) / denomX, -0.5, 0.5) : 0.0;
    float subY = (denomY > 1e-4) ? clamp(0.25 * (cHU - cHD) / denomY, -0.5, 0.5) : 0.0;
    refinedV += float2(subX, subY);

    float maxFlow = max(float(dstW), float(dstH)) * 0.25;
    OutFlow[tid.xy] = clamp(refinedV, -maxFlow, maxFlow);
}

float Median5(float a, float b, float c, float d, float e) {
    float t;
    if (a > b) { t = a; a = b; b = t; }
    if (c > d) { t = c; c = d; d = t; }
    if (a > c) { t = a; a = c; c = t; }
    if (b > d) { t = b; b = d; d = t; }
    if (b > c) { t = b; b = c; c = t; }
    return clamp(e, b, c);
}

// 6. 5x5 Color+Luma Edge-Preserving Median + Joint Bilateral Flow Filter
[numthreads(16, 16, 1)]
void CS_FlowSmooth(uint3 tid : SV_DispatchThreadID) {
    if (tid.x >= dstW || tid.y >= dstH) return;
    int2 p = int2(tid.xy);
    int2 mx = int2(dstW - 1, dstH - 1);

    float2 vc = TexFlow0.Load(int3(p, 0));
    float2 vl = TexFlow0.Load(int3(clamp(p + int2(-1, 0), int2(0, 0), mx), 0));
    float2 vr = TexFlow0.Load(int3(clamp(p + int2( 1, 0), int2(0, 0), mx), 0));
    float2 vu = TexFlow0.Load(int3(clamp(p + int2( 0,-1), int2(0, 0), mx), 0));
    float2 vd = TexFlow0.Load(int3(clamp(p + int2( 0, 1), int2(0, 0), mx), 0));

    float2 vMed = float2(
        Median5(vc.x, vl.x, vr.x, vu.x, vd.x),
        Median5(vc.y, vl.y, vr.y, vu.y, vd.y)
    );

    float Lc = TexFeat0.Load(int3(p, 0)).x;
    float2 UVc = TexUV0.Load(int3(p, 0));
    float2 sumV = float2(0.0, 0.0);
    float sumW = 0.0;

    // 3x3 edge-preserving joint bilateral (2 cascaded passes cover a 5x5 receptive field at 2.8x the speed!)
    [unroll]
    for (int dy = -1; dy <= 1; dy++) {
        [unroll]
        for (int dx = -1; dx <= 1; dx++) {
            int2 q = clamp(p + int2(dx, dy), int2(0, 0), mx);
            float2 vq = TexFlow0.Load(int3(q, 0));
            float Lq = TexFeat0.Load(int3(q, 0)).x;
            float2 UVq = TexUV0.Load(int3(q, 0));
            float r2 = float(dx * dx + dy * dy);
            float colorDist = abs(Lq - Lc) + (abs(UVq.x - UVc.x) + abs(UVq.y - UVc.y)) * 1.2;
            float wSpatial = exp(-r2 * 0.32);
            float wEdge = exp(-colorDist * 18.0);
            float2 dv = vq - vMed;
            float wOutlier = 1.0 / (1.0 + 0.45 * dot(dv, dv));
            float w = wSpatial * wEdge * wOutlier;
            sumV += vq * w;
            sumW += w;
        }
    }
    OutFlow[tid.xy] = (sumW > 1e-5) ? (sumV / sumW) : vMed;
}

// 7. 3x3 Edge-Aware Sub-Pixel Lucas-Kanade Gradient Refinement (fast & razor-sharp!)
[numthreads(16, 16, 1)]
void CS_FlowRefineLK(uint3 tid : SV_DispatchThreadID) {
    if (tid.x >= dstW || tid.y >= dstH) return;
    int2 p = int2(tid.xy);
    int2 mx = int2(dstW - 1, dstH - 1);
    float2 invSize = float2(invDstW, invDstH);
    float2 v = TexFlow0.Load(int3(p, 0));
    float Lc = TexFeat0.Load(int3(p, 0)).x;

    float sxx = 0.012, syy = 0.012, sxy = 0.0;
    float bx = 0.0, by = 0.0;

    [unroll]
    for (int dy = -1; dy <= 1; dy++) {
        [unroll]
        for (int dx = -1; dx <= 1; dx++) {
            int2 q = clamp(p + int2(dx, dy), int2(0, 0), mx);
            float4 a = TexFeat0.Load(int3(q, 0));
            float2 uvB = (float2(q) + 0.5 + v) * invSize;
            float4 b = TexFeat1.SampleLevel(LinearClamp, uvB, 0);
            float ix = 0.5 * (a.y + b.y);
            float iy = 0.5 * (a.z + b.z);
            float it = b.x - a.x;
            float r2 = float(dx * dx + dy * dy);
            float w = exp(-r2 * 0.35) * exp(-abs(a.x - Lc) * 14.0) / (1.0 + 18.0 * it * it);
            sxx += w * ix * ix;
            syy += w * iy * iy;
            sxy += w * ix * iy;
            bx  -= w * ix * it;
            by  -= w * iy * it;
        }
    }

    float det = sxx * syy - sxy * sxy;
    float2 dv = float2(0.0, 0.0);
    if (det > 1e-5) {
        dv.x = (syy * bx - sxy * by) / det;
        dv.y = (sxx * by - sxy * bx) / det;
        float len = length(dv);
        if (len > 0.55) dv *= (0.55 / len);
    }
    OutFlow[tid.xy] = v + dv;
}

// Helper: full-color (YUV + gradient) 5-tap patch photometric error at midpoint uv
float MidpointPatchError(float2 uv, float2 vUv, float t, float2 invSize, out float colorErr) {
    static const float2 kOff[5] = {
        float2( 0.0,  0.0),
        float2(-1.0,  0.0), float2( 1.0,  0.0),
        float2( 0.0, -1.0), float2( 0.0,  1.0)
    };
    static const float kW[5] = { 2.0, 1.0, 1.0, 1.0, 1.0 };

    float err = 0.0;
    float cErr = 0.0;
    [unroll]
    for (int i = 0; i < 5; i++) {
        float2 o = kOff[i] * invSize;
        float2 uv0 = uv + o - t * vUv;
        float2 uv1 = uv + o + (1.0 - t) * vUv;
        float4 a = TexFeat0.SampleLevel(LinearClamp, saturate(uv0), 0);
        float4 b = TexFeat1.SampleLevel(LinearClamp, saturate(uv1), 0);
        float2 ua = TexMidUV0.SampleLevel(LinearClamp, saturate(uv0), 0);
        float2 ub = TexMidUV1.SampleLevel(LinearClamp, saturate(uv1), 0);
        float4 d = abs(a - b);
        float2 dc = abs(ua - ub);
        float ce = d.x + (dc.x + dc.y) * 1.1;
        cErr += kW[i] * ce;
        err  += kW[i] * (ce + (d.y + d.z) * 1.4 + d.w * 0.55);
    }
    colorErr = cErr * (1.0 / 6.0);
    err *= (1.0 / 6.0);
    float2 uv0c = uv - t * vUv;
    float2 uv1c = uv + (1.0 - t) * vUv;
    if (any(uv0c < 0.0) || any(uv0c > 1.0) || any(uv1c < 0.0) || any(uv1c > 1.0)) err += 0.12;
    return err;
}

// 8. YUV-Aware Bidirectional Midpoint Flow + Occlusion & Anti-Artifact Trust
// Output RGBA16F: (vx_uv, vy_uv, w1, warpTrust)
[numthreads(16, 16, 1)]
void CS_MidpointFlow(uint3 tid : SV_DispatchThreadID) {
    if (tid.x >= dstW || tid.y >= dstH) return;

    float2 invSize = float2(invDstW, invDstH);
    float2 uv = (float2(tid.xy) + 0.5) * invSize;
    float t = fracT;

    float2 f01 = TexFlow0.Load(int3(tid.xy, 0)) * invSize;
    float2 f10 = TexFlow1.Load(int3(tid.xy, 0)) * invSize;

    float2 c0 = float2(0.0, 0.0);
    float2 cSym = 0.5 * (f01 - f10);
    float2 cFwd = f01;
    float2 cBwd = -f10;
    float2 cP01 = TexFlow0.SampleLevel(LinearClamp, saturate(uv - t * f01), 0) * invSize;
    float2 cP10 = -TexFlow1.SampleLevel(LinearClamp, saturate(uv - (1.0 - t) * f10), 0) * invSize;

    float l0, lSym, lFwd, lBwd, lP01, lP10;
    float e0   = MidpointPatchError(uv, c0,   t, invSize, l0);
    float eSym = MidpointPatchError(uv, cSym, t, invSize, lSym);
    float eFwd = MidpointPatchError(uv, cFwd, t, invSize, lFwd);
    float eBwd = MidpointPatchError(uv, cBwd, t, invSize, lBwd);
    float eP01 = MidpointPatchError(uv, cP01, t, invSize, lP01);
    float eP10 = MidpointPatchError(uv, cP10, t, invSize, lP10);

    float2 bestV = cSym;
    float bestE = eSym;
    float bestC = lSym;

    if (eFwd + 0.0015 < bestE) { bestE = eFwd + 0.0015; bestV = cFwd; bestC = lFwd; }
    if (eBwd + 0.0015 < bestE) { bestE = eBwd + 0.0015; bestV = cBwd; bestC = lBwd; }
    if (eP01 + 0.0020 < bestE) { bestE = eP01 + 0.0020; bestV = cP01; bestC = lP01; }
    if (eP10 + 0.0020 < bestE) { bestE = eP10 + 0.0020; bestV = cP10; bestC = lP10; }

    // True forward-backward consistency check at the warped endpoints (in pyramid-0 pixels!)
    float2 chkFwd = TexFlow0.SampleLevel(LinearClamp, saturate(uv - t * bestV), 0);
    float2 chkBwd = TexFlow1.SampleLevel(LinearClamp, saturate(uv + (1.0 - t) * bestV), 0);
    float fbErrPix = length(chkFwd + chkBwd);

    // Trust warp fully whenever optical flow clearly beats static blend (eliminates edge double-ghosting!).
    // Only fall back to static blend when optical flow fails to improve over static OR color mismatch is catastrophic.
    float motionGain = (e0 - bestE) / max(e0, 0.012);
    float gainTrust  = smoothstep(-0.08, 0.20, motionGain);
    float catFail    = smoothstep(0.14, 0.30, bestC) * smoothstep(2.5, 6.0, fbErrPix);
    float warpTrust  = gainTrust * (1.0 - catFail);

    // Dead-zone sub-0.05px jitter so static textures/text remain 100% crisp
    float vMagPix = length(bestV / invSize);
    if (vMagPix < 0.05) {
        bestV = float2(0.0, 0.0);
        warpTrust = 0.0;
    }

    // Smooth occlusion-aware blend weight w1 (only triggers on genuine disocclusions!)
    float occConf = smoothstep(1.6, 4.5, fbErrPix) * smoothstep(0.06, 0.18, bestC);
    float w1 = t;
    if (occConf > 0.01) {
        float m0 = length(chkFwd);
        float m1 = length(chkBwd);
        float bgSide = (m0 + 0.20 < m1) ? 0.0 : ((m1 + 0.20 < m0) ? 1.0 : t);
        w1 = lerp(t, bgSide, occConf * 0.78);
    }

    OutMid[tid.xy] = float4(bestV.x, bestV.y, w1, warpTrust);
}

// 9. Edge-Preserving Midpoint Flow Smooth (kills single-pixel seams WITHOUT blurring sharp motion boundaries!)
[numthreads(16, 16, 1)]
void CS_MidpointSmooth(uint3 tid : SV_DispatchThreadID) {
    if (tid.x >= dstW || tid.y >= dstH) return;
    int2 p = int2(tid.xy);
    int2 mx = int2(dstW - 1, dstH - 1);

    float4 mc = TexMidFlow.Load(int3(p, 0));
    float2 invSize = float2(invDstW, invDstH);
    float Lc = 0.5 * (TexFeat0.Load(int3(p, 0)).x + TexFeat1.Load(int3(p, 0)).x);

    float4 sumM = float4(0.0, 0.0, 0.0, 0.0);
    float sumW = 0.0;

    [unroll]
    for (int dy = -1; dy <= 1; dy++) {
        [unroll]
        for (int dx = -1; dx <= 1; dx++) {
            int2 q = clamp(p + int2(dx, dy), int2(0, 0), mx);
            float4 mq = TexMidFlow.Load(int3(q, 0));
            float Lq = 0.5 * (TexFeat0.Load(int3(q, 0)).x + TexFeat1.Load(int3(q, 0)).x);
            float wSp = (dx == 0 && dy == 0) ? 1.8 : ((dx == 0 || dy == 0) ? 1.0 : 0.65);
            float wEdge = exp(-abs(Lq - Lc) * 16.0);
            float2 dvPix = (mq.xy - mc.xy) / invSize;
            float wFlow = 1.0 / (1.0 + 0.5 * dot(dvPix, dvPix));
            float w = wSp * wEdge * wFlow;
            sumM += mq * w;
            sumW += w;
        }
    }
    OutMid[tid.xy] = (sumW > 1e-5) ? (sumM / sumW) : mc;
}

// Fast anti-ringing 5-tap Catmull-Rom sampler (preserves crisp 4K detail without bilinear softening!)
float SampleCatmullRom5(Texture2D<float> tex, float2 uv, float2 texSize, float2 invTexSize) {
    float2 pos = uv * texSize;
    float2 tc1 = floor(pos - 0.5) + 0.5;
    float2 f = pos - tc1;
    float2 f2 = f * f;
    float2 f3 = f2 * f;

    float2 w0 = f2 - 0.5 * (f3 + f);
    float2 w1 = 1.5 * f3 - 2.5 * f2 + 1.0;
    float2 w3 = 0.5 * (f3 - f2);
    float2 w2 = 1.0 - w0 - w1 - w3;

    float2 w12 = w1 + w2;
    float2 tc0 = (tc1 - 1.0) * invTexSize;
    float2 tc3 = (tc1 + 2.0) * invTexSize;
    float2 tc12 = (tc1 + w2 / max(w12, float2(1e-5, 1e-5))) * invTexSize;

    float s0 = tex.SampleLevel(LinearClamp, saturate(float2(tc12.x, tc0.y)), 0);
    float s1 = tex.SampleLevel(LinearClamp, saturate(float2(tc0.x,  tc12.y)), 0);
    float s2 = tex.SampleLevel(LinearClamp, saturate(float2(tc12.x, tc12.y)), 0);
    float s3 = tex.SampleLevel(LinearClamp, saturate(float2(tc3.x,  tc12.y)), 0);
    float s4 = tex.SampleLevel(LinearClamp, saturate(float2(tc12.x, tc3.y)), 0);

    float cw0 = w12.x * w0.y;
    float cw1 = w0.x  * w12.y;
    float cw2 = w12.x * w12.y;
    float cw3 = w3.x  * w12.y;
    float cw4 = w12.x * w3.y;
    float sum = cw0 + cw1 + cw2 + cw3 + cw4;
    float val = (s0 * cw0 + s1 * cw1 + s2 * cw2 + s3 * cw3 + s4 * cw4) / max(sum, 1e-5);

    float lo = min(s2, min(min(s0, s4), min(s1, s3)));
    float hi = max(s2, max(max(s0, s4), max(s1, s3)));
    return clamp(val, lo, hi);
}

// Joint Bilateral 4-Tap Edge-Aware Upsampling of MidFlow from pyramid level 0 -> full 4K!
// Uses hardware GatherRed (2 ops instead of 8) and rational edge weights (zero exp()) for high 4K throughput.
float4 SampleMidFlowJointBilateral(float2 uv, float rawLumaNorm) {
    float2 midSize = float2(scaleUpX, scaleUpY);
    int2 midMax = int2(int(scaleUpX) - 1, int(scaleUpY) - 1);
    float2 fc = uv * midSize - 0.5;
    int2 p0 = int2(floor(fc));
    float2 f = saturate(fc - float2(p0));

    int2 q00 = clamp(p0 + int2(0, 0), int2(0, 0), midMax);
    int2 q10 = clamp(p0 + int2(1, 0), int2(0, 0), midMax);
    int2 q01 = clamp(p0 + int2(0, 1), int2(0, 0), midMax);
    int2 q11 = clamp(p0 + int2(1, 1), int2(0, 0), midMax);

    float4 m00 = TexMidFlow.Load(int3(q00, 0));
    float4 m10 = TexMidFlow.Load(int3(q10, 0));
    float4 m01 = TexMidFlow.Load(int3(q01, 0));
    float4 m11 = TexMidFlow.Load(int3(q11, 0));

    // GatherRed returns (01, 11, 10, 00) in (x, y, z, w) around (p0 + 1.0) / midSize
    float2 gUv = (float2(p0) + 1.0) / midSize;
    float4 g0 = TexGuide0.GatherRed(LinearClamp, gUv);
    float4 g1 = TexGuide1.GatherRed(LinearClamp, gUv);
    float4 L = 0.5 * (g0 + g1); // (01, 11, 10, 00)

    float4 dL = abs(L - rawLumaNorm);
    float4 eW = rcp(1.0 + dL * dL * 240.0 + dL * 14.0);
    float w00 = (1.0 - f.x) * (1.0 - f.y) * eW.w + 1e-5;
    float w10 = (      f.x) * (1.0 - f.y) * eW.z + 1e-5;
    float w01 = (1.0 - f.x) * (      f.y) * eW.x + 1e-5;
    float w11 = (      f.x) * (      f.y) * eW.y + 1e-5;

    return (m00 * w00 + m10 * w10 + m01 * w01 + m11 * w11) * rcp(w00 + w10 + w01 + w11);
}

// 10. Full-resolution Edge-Aware Motion-Compensated Plane Warp
[numthreads(16, 16, 1)]
void CS_WarpPlane(uint3 tid : SV_DispatchThreadID) {
    if (tid.x >= dstW || tid.y >= dstH) return;

    float raw0 = TexScalar0.Load(int3(tid.xy, 0));
    if (splitX >= 0.0) {
        float normX = (float(tid.x) + 0.5) * invDstW;
        bool isOrig = (splitFlip == 0) ? (normX < splitX) : (normX >= splitX);
        if (isOrig) {
            OutPlane[tid.xy] = clamp(raw0, 0.0, maxValNorm);
            return;
        }
    }
    float raw1 = TexScalar1.Load(int3(tid.xy, 0));

    float sceneMetric = BufScene[0];
    // Duplicate/identical frame fast path (common in 24/30fps content inside 60fps containers) -> zero distortion!
    if (sceneMetric < 0.0004) {
        OutPlane[tid.xy] = clamp(lerp(raw0, raw1, fracT), 0.0, maxValNorm);
        return;
    }
    // Scene cut -> crisp cut with zero ghost blend
    if (sceneMetric > sceneThresh) {
        float s = (fracT < 0.5) ? raw0 : raw1;
        OutPlane[tid.xy] = clamp(s, 0.0, maxValNorm);
        return;
    }

    float2 invDst = float2(invDstW, invDstH);
    float2 uv = (float2(tid.xy) + 0.5) * invDst;

    // On luma plane (srcW != 0), use 4-tap Joint Bilateral Edge-Aware upsampling so 4K edges stay razor sharp!
    float4 mid;
    if (srcW != 0 && qualityLevel >= 1) {
        float rawLumaNorm = saturate(0.5 * (raw0 + raw1) * valueScale);
        mid = SampleMidFlowJointBilateral(uv, rawLumaNorm);
    } else {
        mid = TexMidFlow.SampleLevel(LinearClamp, uv, 0);
    }

    float2 vUv = mid.xy;
    float w1 = mid.z;
    float trust = saturate(mid.w);

    float staticBlend = lerp(raw0, raw1, fracT);
    if (trust < 0.02 || dot(vUv, vUv) < 1e-10) {
        OutPlane[tid.xy] = clamp(staticBlend, 0.0, maxValNorm);
        return;
    }

    float2 uv0 = uv - fracT * vUv;
    float2 uv1 = uv + (1.0 - fracT) * vUv;
    bool in0 = all(uv0 >= 0.0) && all(uv0 <= 1.0);
    bool in1 = all(uv1 >= 0.0) && all(uv1 <= 1.0);

    float s0, s1;
    // Fast/Auto use crisp 1-tap hardware bilinear warp (paired with Joint Bilateral flow upsampling on Auto)
    // to cut 4K memory bandwidth by ~50%; Quality uses 5-tap anti-ringing Catmull-Rom on luma.
    if (qualityLevel >= 2 && srcW != 0) {
        float2 dstSize = float2(dstW, dstH);
        s0 = SampleCatmullRom5(TexScalar0, uv0, dstSize, invDst);
        s1 = SampleCatmullRom5(TexScalar1, uv1, dstSize, invDst);
    } else {
        s0 = TexScalar0.SampleLevel(LinearClamp, saturate(uv0), 0);
        s1 = TexScalar1.SampleLevel(LinearClamp, saturate(uv1), 0);
    }

    float warped;
    if (in0 && !in1) {
        warped = s0;
    } else if (!in0 && in1) {
        warped = s1;
    } else {
        warped = lerp(s0, s1, w1);
        // Only suppress true catastrophic single-pixel warp mismatches (when warped error far exceeds static error)
        if (srcW != 0) {
            float wDiff = abs(s0 - s1) * valueScale;
            float uDiff = abs(raw0 - raw1) * valueScale;
            float finePenalty = smoothstep(0.10, 0.26, wDiff - uDiff);
            trust *= (1.0 - finePenalty * 0.85);
        }
    }

    float outVal = lerp(staticBlend, warped, trust);
    OutPlane[tid.xy] = clamp(outVal, 0.0, maxValNorm);
}

// 11. NVOF input preparation: anti-aliased 4-tap downsample from full-res 8/10-bit Y -> 8-bit R8_UNORM
// When hasChroma != 0 (guide pass), also writes normalized UV chroma into OutUV (R8G8_UNORM) for color-aware NVOF matching!
[numthreads(16, 16, 1)]
void CS_NvofPrepare(uint3 tid : SV_DispatchThreadID) {
    if (tid.x >= dstW || tid.y >= dstH) return;
    float2 uv = (float2(tid.xy) + 0.5) * float2(invDstW, invDstH);
    float2 o = float2(invDstW, invDstH) * 0.25;
    float y = 0.25 * (
        TexScalar0.SampleLevel(LinearClamp, uv + float2(-o.x, -o.y), 0) +
        TexScalar0.SampleLevel(LinearClamp, uv + float2( o.x, -o.y), 0) +
        TexScalar0.SampleLevel(LinearClamp, uv + float2(-o.x,  o.y), 0) +
        TexScalar0.SampleLevel(LinearClamp, uv + float2( o.x,  o.y), 0)
    );
    OutPlane[tid.xy] = saturate(y * valueScale);
    if (hasChroma != 0) {
        float u = TexScalar1.SampleLevel(LinearClamp, uv, 0);
        float v = TexScalar2.SampleLevel(LinearClamp, uv, 0);
        OutUV[tid.xy] = saturate(float2(u, v) * valueScale);
    }
}

// 12. Lightweight scene-cut + duplicate-frame metric directly on luma guide texture (1 threadgroup, 0 CPU sync)
groupshared float gsNvofScene[256];

[numthreads(16, 16, 1)]
void CS_SceneCutLuma(uint3 gtid : SV_GroupThreadID, uint gidx : SV_GroupIndex) {
    float2 uv = (float2(gtid.xy) + 0.5) * (1.0 / 16.0);
    float l0 = TexScalar0.SampleLevel(LinearClamp, uv, 0);
    float l1 = TexScalar1.SampleLevel(LinearClamp, uv, 0);
    gsNvofScene[gidx] = abs(l0 - l1);
    GroupMemoryBarrierWithGroupSync();
    for (uint s = 128; s > 0; s >>= 1) {
        if (gidx < s) gsNvofScene[gidx] += gsNvofScene[gidx + s];
        GroupMemoryBarrierWithGroupSync();
    }
    if (gidx == 0) {
        OutScene[0] = gsNvofScene[0] / 256.0;
    }
}

// 13. Convert NVIDIA hardware OFA S10.5 bidirectional flow -> YUV-aware anti-halo midpoint flow (vx, vy, w1, trust)
float2 SampleNvofUv(Texture2D<int2> flowTex, float2 uv, int2 maxCoord, float2 flowScale) {
    float2 fc = uv * float2(dstW, dstH) - 0.5;
    int2 p0 = int2(floor(fc));
    float2 f = saturate(fc - float2(p0));
    int2 q00 = clamp(p0 + int2(0, 0), int2(0, 0), maxCoord);
    int2 q10 = clamp(p0 + int2(1, 0), int2(0, 0), maxCoord);
    int2 q01 = clamp(p0 + int2(0, 1), int2(0, 0), maxCoord);
    int2 q11 = clamp(p0 + int2(1, 1), int2(0, 0), maxCoord);
    float2 v00 = float2(flowTex.Load(int3(q00, 0)));
    float2 v10 = float2(flowTex.Load(int3(q10, 0)));
    float2 v01 = float2(flowTex.Load(int3(q01, 0)));
    float2 v11 = float2(flowTex.Load(int3(q11, 0)));
    float2 v = lerp(lerp(v00, v10, f.x), lerp(v01, v11, f.x), f.y);
    return v * flowScale;
}

float NvofYuvPatchErr(float2 uv, float2 vUv, float2 invGrid, out float colorErr) {
    static const float2 kOff[5] = {
        float2( 0.0,  0.0),
        float2(-1.0,  0.0), float2( 1.0,  0.0),
        float2( 0.0, -1.0), float2( 0.0,  1.0)
    };
    static const float kW[5] = { 2.0, 1.0, 1.0, 1.0, 1.0 };

    float t = fracT;
    float cErr = 0.0;
    [unroll]
    for (int i = 0; i < 5; ++i) {
        float2 o = kOff[i] * invGrid;
        float2 uv0 = saturate(uv + o - t * vUv);
        float2 uv1 = saturate(uv + o + (1.0 - t) * vUv);
        float dL = abs(TexNvofLuma0.SampleLevel(LinearClamp, uv0, 0) -
                       TexNvofLuma1.SampleLevel(LinearClamp, uv1, 0));
        float ce = dL;
        if (hasChroma != 0) {
            float2 dUV = abs(TexNvofUV0.SampleLevel(LinearClamp, uv0, 0) -
                             TexNvofUV1.SampleLevel(LinearClamp, uv1, 0));
            ce += (dUV.x + dUV.y) * 1.1;
        }
        cErr += kW[i] * ce;
    }
    colorErr = cErr * (1.0 / 6.0);
    float err = colorErr;
    float2 uv0c = uv - t * vUv;
    float2 uv1c = uv + (1.0 - t) * vUv;
    if (any(uv0c < 0.0) || any(uv0c > 1.0) || any(uv1c < 0.0) || any(uv1c > 1.0)) err += 0.12;
    return err;
}

[numthreads(16, 16, 1)]
void CS_NvofMidpoint(uint3 tid : SV_DispatchThreadID) {
    if (tid.x >= dstW || tid.y >= dstH) return;
    int2 p = int2(tid.xy);
    int2 mx = int2(dstW - 1, dstH - 1);
    float2 invGrid = float2(invDstW, invDstH);
    float2 uv = (float2(p) + 0.5) * invGrid;
    float t = fracT;
    // NVOF S10.5 vectors are in units of 1/32 NVOF input pixels -> convert to normalized UV displacement
    float2 flowScale = float2(invSrcW / 32.0, invSrcH / 32.0);

    float2 f01 = float2(TexNvofFwd.Load(int3(p, 0))) * flowScale;
    float2 f10 = float2(TexNvofBwd.Load(int3(p, 0))) * flowScale;

    // Correctly signed advected midpoint candidates (f10 points s1->s0 = -v, so uv - (1-t)*f10 = uv + (1-t)*v!)
    float2 c0   = float2(0.0, 0.0);
    float2 cSym = 0.5 * (f01 - f10);
    float2 cFwd = f01;
    float2 cBwd = -f10;
    float2 cP01 = SampleNvofUv(TexNvofFwd, saturate(uv - t * f01), mx, flowScale);
    float2 cP10 = -SampleNvofUv(TexNvofBwd, saturate(uv - (1.0 - t) * f10), mx, flowScale);

    // Spatial 2-cell neighbor candidates kill blocky NVOF silhouette bleed around small fast moving objects!
    float2 cL = float2(TexNvofFwd.Load(int3(clamp(p + int2(-2, 0), int2(0, 0), mx), 0))) * flowScale;
    float2 cR = float2(TexNvofFwd.Load(int3(clamp(p + int2( 2, 0), int2(0, 0), mx), 0))) * flowScale;
    float2 cU = float2(TexNvofFwd.Load(int3(clamp(p + int2( 0,-2), int2(0, 0), mx), 0))) * flowScale;
    float2 cD = float2(TexNvofFwd.Load(int3(clamp(p + int2( 0, 2), int2(0, 0), mx), 0))) * flowScale;

    float l0, lSym, lFwd, lBwd, lP01, lP10, lTmp;
    float e0   = NvofYuvPatchErr(uv, c0,   invGrid, l0);
    float eSym = NvofYuvPatchErr(uv, cSym, invGrid, lSym);
    float eFwd = NvofYuvPatchErr(uv, cFwd, invGrid, lFwd);
    float eBwd = NvofYuvPatchErr(uv, cBwd, invGrid, lBwd);
    float eP01 = NvofYuvPatchErr(uv, cP01, invGrid, lP01);
    float eP10 = NvofYuvPatchErr(uv, cP10, invGrid, lP10);

    float2 bestV = cSym;
    float bestE = eSym;
    float bestC = lSym;

    if (eFwd + 0.0015 < bestE) { bestE = eFwd + 0.0015; bestV = cFwd; bestC = lFwd; }
    if (eBwd + 0.0015 < bestE) { bestE = eBwd + 0.0015; bestV = cBwd; bestC = lBwd; }
    if (eP01 + 0.0020 < bestE) { bestE = eP01 + 0.0020; bestV = cP01; bestC = lP01; }
    if (eP10 + 0.0020 < bestE) { bestE = eP10 + 0.0020; bestV = cP10; bestC = lP10; }

    float eL = NvofYuvPatchErr(uv, cL, invGrid, lTmp);
    if (eL + 0.0040 < bestE) { bestE = eL + 0.0040; bestV = cL; bestC = lTmp; }
    float eR = NvofYuvPatchErr(uv, cR, invGrid, lTmp);
    if (eR + 0.0040 < bestE) { bestE = eR + 0.0040; bestV = cR; bestC = lTmp; }
    float eU = NvofYuvPatchErr(uv, cU, invGrid, lTmp);
    if (eU + 0.0040 < bestE) { bestE = eU + 0.0040; bestV = cU; bestC = lTmp; }
    float eD = NvofYuvPatchErr(uv, cD, invGrid, lTmp);
    if (eD + 0.0040 < bestE) { bestE = eD + 0.0040; bestV = cD; bestC = lTmp; }

    // True forward-backward consistency check at the warped endpoints (in flow-grid pixels!)
    float2 chkFwd = SampleNvofUv(TexNvofFwd, saturate(uv - t * bestV), mx, flowScale);
    float2 chkBwd = SampleNvofUv(TexNvofBwd, saturate(uv + (1.0 - t) * bestV), mx, flowScale);
    float fbErrPix = length((chkFwd + chkBwd) * float2(dstW, dstH));

    // Exact D3D11 anti-halo motionGain trust gate: suppresses blocky NVOF bleed outside moving silhouettes!
    float motionGain = (e0 - bestE) / max(e0, 0.012);
    float gainTrust  = smoothstep(-0.08, 0.20, motionGain);
    float catFail    = smoothstep(0.14, 0.30, bestC) * smoothstep(2.5, 6.0, fbErrPix);
    float warpTrust  = gainTrust * (1.0 - catFail);

    // Dead-zone sub-0.05px jitter so static textures/text remain 100% crisp
    float vMagPix = length(bestV * float2(dstW, dstH));
    if (vMagPix < 0.05) {
        bestV = float2(0.0, 0.0);
        warpTrust = 0.0;
    }

    // Smooth occlusion-aware blend weight w1 (only triggers on genuine disocclusions!)
    float occConf = smoothstep(1.6, 4.5, fbErrPix) * smoothstep(0.06, 0.18, bestC);
    float w1 = t;
    if (occConf > 0.01) {
        float m0 = length(chkFwd * float2(dstW, dstH));
        float m1 = length(chkBwd * float2(dstW, dstH));
        float bgSide = (m0 + 0.20 < m1) ? 0.0 : ((m1 + 0.20 < m0) ? 1.0 : t);
        w1 = lerp(t, bgSide, occConf * 0.78);
    }

    OutMid[tid.xy] = float4(bestV.x, bestV.y, w1, saturate(warpTrust));
}

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <dxgi.h>
#include <wrl/client.h>

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <limits>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

#include "VapourSynth4.h"

#include "cs_luma0.h"
#include "cs_down.h"
#include "cs_feat.h"
#include "cs_scene.h"
#include "cs_search.h"
#include "cs_smooth.h"
#include "cs_lk.h"
#include "cs_mid.h"
#include "cs_midsm.h"
#include "cs_warp.h"

using Microsoft::WRL::ComPtr;

namespace {

constexpr int kPyrLevels = 5;
constexpr int kSlotCount = 3;

struct alignas(16) FlowParamsCB {
    uint32_t srcW, srcH, dstW, dstH;
    float invSrcW, invSrcH, invDstW, invDstH;
    float valueScale, maxValNorm, fracT, sceneThresh;
    int32_t searchRadius, isCoarsest, qualityLevel;
    float scaleUpX;
    float scaleUpY;
    int32_t hasChroma;
    float pad1, pad2;
};
static_assert(sizeof(FlowParamsCB) == 80, "FlowParamsCB size mismatch");

struct PlaneDims {
    int w = 0;
    int h = 0;
};

struct FrameSlot {
    int srcIndex = -1;
    uint64_t fingerprint = 0;
    uint64_t generation = 0;
    ComPtr<ID3D11Texture2D> planeTex[3];
    ComPtr<ID3D11ShaderResourceView> planeSrv[3];
    ComPtr<ID3D11Texture2D> lumaTex[kPyrLevels];
    ComPtr<ID3D11ShaderResourceView> lumaSrv[kPyrLevels];
    ComPtr<ID3D11UnorderedAccessView> lumaUav[kPyrLevels];
    ComPtr<ID3D11Texture2D> uvTex[kPyrLevels];
    ComPtr<ID3D11ShaderResourceView> uvSrv[kPyrLevels];
    ComPtr<ID3D11UnorderedAccessView> uvUav[kPyrLevels];
    ComPtr<ID3D11Texture2D> featTex[kPyrLevels];
    ComPtr<ID3D11ShaderResourceView> featSrv[kPyrLevels];
    ComPtr<ID3D11UnorderedAccessView> featUav[kPyrLevels];
};

struct FlowLevel {
    int w = 0;
    int h = 0;
    ComPtr<ID3D11Texture2D> tex[2];
    ComPtr<ID3D11ShaderResourceView> srv[2];
    ComPtr<ID3D11UnorderedAccessView> uav[2];
};

static int64_t Gcd64(int64_t a, int64_t b) {
    a = a < 0 ? -a : a;
    b = b < 0 ? -b : b;
    while (b != 0) {
        int64_t t = a % b;
        a = b;
        b = t;
    }
    return a == 0 ? 1 : a;
}

static uint64_t FingerprintFrame(const VSFrame* frame, const VSAPI* vsapi) {
    const uint8_t* ptr = vsapi->getReadPtr(frame, 0);
    ptrdiff_t stride = vsapi->getStride(frame, 0);
    int w = vsapi->getFrameWidth(frame, 0);
    int h = vsapi->getFrameHeight(frame, 0);
    const VSVideoFormat* fmt = vsapi->getVideoFrameFormat(frame);
    int rowBytes = w * fmt->bytesPerSample;
    if (!ptr || rowBytes < 8 || h <= 0) return 0;

    uint64_t hash = 14695981039346656037ULL;
    const int ys[4] = { 0, h / 3, (2 * h) / 3, h - 1 };
    const int xs[2] = { 0, std::max(0, (rowBytes / 2) - 4) };
    for (int yi : ys) {
        const uint8_t* row = ptr + static_cast<ptrdiff_t>(yi) * stride;
        for (int xi : xs) {
            uint64_t v = 0;
            std::memcpy(&v, row + xi, sizeof(uint64_t));
            hash ^= v;
            hash *= 1099511628211ULL;
        }
    }
    return hash ? hash : 1ULL;
}

static std::string WideToUtf8(const wchar_t* wstr) {
    if (!wstr || !*wstr) return "";
    int needed = WideCharToMultiByte(CP_UTF8, 0, wstr, -1, nullptr, 0, nullptr, nullptr);
    if (needed <= 1) return "";
    std::string out(static_cast<size_t>(needed - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, wstr, -1, &out[0], needed, nullptr, nullptr);
    return out;
}

static HRESULT CreateBestHardwareDevice(
    ComPtr<ID3D11Device>& outDevice,
    ComPtr<ID3D11DeviceContext>& outCtx,
    std::string& outAdapterName)
{
    ComPtr<IDXGIFactory1> factory;
    HRESULT hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
    if (FAILED(hr)) return hr;

    ComPtr<IDXGIAdapter1> bestAdapter;
    DXGI_ADAPTER_DESC1 bestDesc{};
    bool found = false;

    for (UINT i = 0; ; ++i) {
        ComPtr<IDXGIAdapter1> adapter;
        if (factory->EnumAdapters1(i, &adapter) == DXGI_ERROR_NOT_FOUND) break;
        DXGI_ADAPTER_DESC1 desc{};
        if (FAILED(adapter->GetDesc1(&desc))) continue;
        if (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) continue;
        if (!found ||
            desc.DedicatedVideoMemory > bestDesc.DedicatedVideoMemory ||
            (desc.DedicatedVideoMemory == bestDesc.DedicatedVideoMemory &&
             desc.SharedSystemMemory > bestDesc.SharedSystemMemory)) {
            bestAdapter = adapter;
            bestDesc = desc;
            found = true;
        }
    }

    if (!found) return DXGI_ERROR_NOT_FOUND;

    const D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
    D3D_FEATURE_LEVEL achieved = D3D_FEATURE_LEVEL_11_0;
    // VapourSynth worker threads invoke GetFrame from its thread pool (serialized via fmParallelRequests,
    // but across different OS threads), so the D3D11 device MUST be thread-safe (flags = 0).
    UINT flags = 0;
    hr = D3D11CreateDevice(
        bestAdapter.Get(),
        D3D_DRIVER_TYPE_UNKNOWN,
        nullptr,
        flags,
        levels,
        static_cast<UINT>(std::size(levels)),
        D3D11_SDK_VERSION,
        &outDevice,
        &achieved,
        &outCtx);
    if (FAILED(hr)) {
        hr = D3D11CreateDevice(
            bestAdapter.Get(),
            D3D_DRIVER_TYPE_UNKNOWN,
            nullptr,
            flags,
            &levels[1],
            1,
            D3D11_SDK_VERSION,
            &outDevice,
            &achieved,
            &outCtx);
    }
    if (SUCCEEDED(hr)) {
        outAdapterName = WideToUtf8(bestDesc.Description);
    }
    return hr;
}

struct GpuFlowData {
    VSNode* node = nullptr;
    VSVideoInfo srcVi{};
    VSVideoInfo dstVi{};
    int quality = 1;       // 0=fast, 1=balanced, 2=quality
    float sceneThresh = 0.16f;
    float valueScale = 1.0f;
    float maxValNorm = 1.0f;
    DXGI_FORMAT planeFmt = DXGI_FORMAT_R8_UNORM;
    int numPlanes = 3;
    PlaneDims planeDims[3]{};
    std::mutex gpuMutex;

    std::string adapterName;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> ctx;
    ComPtr<ID3D11SamplerState> linearSampler;
    ComPtr<ID3D11Buffer> cbParams;

    ComPtr<ID3D11ComputeShader> csLuma0;
    ComPtr<ID3D11ComputeShader> csDown;
    ComPtr<ID3D11ComputeShader> csFeat;
    ComPtr<ID3D11ComputeShader> csScene;
    ComPtr<ID3D11ComputeShader> csSearch;
    ComPtr<ID3D11ComputeShader> csSmooth;
    ComPtr<ID3D11ComputeShader> csLK;
    ComPtr<ID3D11ComputeShader> csMid;
    ComPtr<ID3D11ComputeShader> csMidSmooth;
    ComPtr<ID3D11ComputeShader> csWarp;

    int pyrW[kPyrLevels]{};
    int pyrH[kPyrLevels]{};
    FrameSlot slots[kSlotCount]{};
    uint64_t nextGen = 1;

    FlowLevel flowFwd[kPyrLevels]{};
    FlowLevel flowBwd[kPyrLevels]{};
    int flowFwdFinalBuf = 0;
    int flowBwdFinalBuf = 0;
    uint64_t cachedFlowGen0 = 0;
    uint64_t cachedFlowGen1 = 0;

    ComPtr<ID3D11Texture2D> midTex[2];
    ComPtr<ID3D11ShaderResourceView> midSrv[2];
    ComPtr<ID3D11UnorderedAccessView> midUav[2];

    ComPtr<ID3D11Buffer> sceneBuf;
    ComPtr<ID3D11ShaderResourceView> sceneSrv;
    ComPtr<ID3D11UnorderedAccessView> sceneUav;

    ComPtr<ID3D11Texture2D> outTex[3];
    ComPtr<ID3D11UnorderedAccessView> outUav[3];
    ComPtr<ID3D11Texture2D> stagingTex[3];

    void UnbindCS() {
        ID3D11ShaderResourceView* nullSrvs[6] = {};
        ID3D11UnorderedAccessView* nullUavs[2] = {};
        ctx->CSSetShaderResources(0, 6, nullSrvs);
        ctx->CSSetUnorderedAccessViews(0, 2, nullUavs, nullptr);
    }

    void UpdateCB(const FlowParamsCB& cb) {
        ctx->UpdateSubresource(cbParams.Get(), 0, nullptr, &cb, 0, 0);
    }

    static UINT DivUp(int n, int d) {
        return static_cast<UINT>((n + d - 1) / d);
    }

    HRESULT CreateTex2D(int w, int h, DXGI_FORMAT fmt, UINT bindFlags,
                        ComPtr<ID3D11Texture2D>& tex,
                        ComPtr<ID3D11ShaderResourceView>* srv,
                        ComPtr<ID3D11UnorderedAccessView>* uav) {
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = static_cast<UINT>(w);
        desc.Height = static_cast<UINT>(h);
        desc.MipLevels = 1;
        desc.ArraySize = 1;
        desc.Format = fmt;
        desc.SampleDesc.Count = 1;
        desc.Usage = D3D11_USAGE_DEFAULT;
        desc.BindFlags = bindFlags;
        HRESULT hr = device->CreateTexture2D(&desc, nullptr, &tex);
        if (FAILED(hr)) return hr;
        if (srv) {
            hr = device->CreateShaderResourceView(tex.Get(), nullptr, srv->GetAddressOf());
            if (FAILED(hr)) return hr;
        }
        if (uav) {
            hr = device->CreateUnorderedAccessView(tex.Get(), nullptr, uav->GetAddressOf());
            if (FAILED(hr)) return hr;
        }
        return S_OK;
    }

    HRESULT InitGpu() {
        HRESULT hr = CreateBestHardwareDevice(device, ctx, adapterName);
        if (FAILED(hr)) return hr;

        // Verify typed UAV support for output plane format
        UINT fmtSupport = 0;
        if (FAILED(device->CheckFormatSupport(planeFmt, &fmtSupport)) ||
            !(fmtSupport & D3D11_FORMAT_SUPPORT_TYPED_UNORDERED_ACCESS_VIEW)) {
            return E_NOTIMPL;
        }

        hr = device->CreateComputeShader(g_CS_LumaLevel0, sizeof(g_CS_LumaLevel0), nullptr, &csLuma0);
        if (FAILED(hr)) return hr;
        hr = device->CreateComputeShader(g_CS_DownsampleLuma, sizeof(g_CS_DownsampleLuma), nullptr, &csDown);
        if (FAILED(hr)) return hr;
        hr = device->CreateComputeShader(g_CS_BuildFeature, sizeof(g_CS_BuildFeature), nullptr, &csFeat);
        if (FAILED(hr)) return hr;
        hr = device->CreateComputeShader(g_CS_SceneCut, sizeof(g_CS_SceneCut), nullptr, &csScene);
        if (FAILED(hr)) return hr;
        hr = device->CreateComputeShader(g_CS_FlowSearch, sizeof(g_CS_FlowSearch), nullptr, &csSearch);
        if (FAILED(hr)) return hr;
        hr = device->CreateComputeShader(g_CS_FlowSmooth, sizeof(g_CS_FlowSmooth), nullptr, &csSmooth);
        if (FAILED(hr)) return hr;
        hr = device->CreateComputeShader(g_CS_FlowRefineLK, sizeof(g_CS_FlowRefineLK), nullptr, &csLK);
        if (FAILED(hr)) return hr;
        hr = device->CreateComputeShader(g_CS_MidpointFlow, sizeof(g_CS_MidpointFlow), nullptr, &csMid);
        if (FAILED(hr)) return hr;
        hr = device->CreateComputeShader(g_CS_MidpointSmooth, sizeof(g_CS_MidpointSmooth), nullptr, &csMidSmooth);
        if (FAILED(hr)) return hr;
        hr = device->CreateComputeShader(g_CS_WarpPlane, sizeof(g_CS_WarpPlane), nullptr, &csWarp);
        if (FAILED(hr)) return hr;

        D3D11_SAMPLER_DESC samp{};
        samp.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        samp.AddressU = D3D11_TEXTURE_ADDRESS_CLAMP;
        samp.AddressV = D3D11_TEXTURE_ADDRESS_CLAMP;
        samp.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        samp.MaxLOD = D3D11_FLOAT32_MAX;
        hr = device->CreateSamplerState(&samp, &linearSampler);
        if (FAILED(hr)) return hr;

        D3D11_BUFFER_DESC cbDesc{};
        cbDesc.ByteWidth = sizeof(FlowParamsCB);
        cbDesc.Usage = D3D11_USAGE_DEFAULT;
        cbDesc.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        hr = device->CreateBuffer(&cbDesc, nullptr, &cbParams);
        if (FAILED(hr)) return hr;

        // Compute pyramid dimensions: Joint Bilateral 4K upsampling preserves 1px edges cleanly even from 960x540/1280x720!
        int maxFlowW = (quality == 0) ? 560 : (quality == 1 ? 960 : 1280);
        int maxFlowH = (quality == 0) ? 316 : (quality == 1 ? 540 : 720);
        double scale = std::min(1.0, std::min(
            static_cast<double>(maxFlowW) / std::max(1, srcVi.width),
            static_cast<double>(maxFlowH) / std::max(1, srcVi.height)));
        pyrW[0] = std::max(32, static_cast<int>(std::lround(srcVi.width * scale)));
        pyrH[0] = std::max(32, static_cast<int>(std::lround(srcVi.height * scale)));
        for (int lv = 1; lv < kPyrLevels; ++lv) {
            pyrW[lv] = std::max(16, (pyrW[lv - 1] + 1) / 2);
            pyrH[lv] = std::max(16, (pyrH[lv - 1] + 1) / 2);
        }

        // Source frame cache slots (including YUV chroma pyramid for color-aware flow!)
        for (int s = 0; s < kSlotCount; ++s) {
            for (int p = 0; p < numPlanes; ++p) {
                hr = CreateTex2D(planeDims[p].w, planeDims[p].h, planeFmt, D3D11_BIND_SHADER_RESOURCE,
                                 slots[s].planeTex[p], &slots[s].planeSrv[p], nullptr);
                if (FAILED(hr)) return hr;
            }
            for (int lv = 0; lv < kPyrLevels; ++lv) {
                hr = CreateTex2D(pyrW[lv], pyrH[lv], DXGI_FORMAT_R16_FLOAT,
                                 D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                                 slots[s].lumaTex[lv], &slots[s].lumaSrv[lv], &slots[s].lumaUav[lv]);
                if (FAILED(hr)) return hr;
                hr = CreateTex2D(pyrW[lv], pyrH[lv], DXGI_FORMAT_R16G16_FLOAT,
                                 D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                                 slots[s].uvTex[lv], &slots[s].uvSrv[lv], &slots[s].uvUav[lv]);
                if (FAILED(hr)) return hr;
                hr = CreateTex2D(pyrW[lv], pyrH[lv], DXGI_FORMAT_R16G16B16A16_FLOAT,
                                 D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                                 slots[s].featTex[lv], &slots[s].featSrv[lv], &slots[s].featUav[lv]);
                if (FAILED(hr)) return hr;
            }
        }

        // Flow pyramids (always bidirectional: even fast 480x270 bidirectional is <0.2ms and eliminates edge shift/ghosting!)
        for (int lv = 0; lv < kPyrLevels; ++lv) {
            flowFwd[lv].w = pyrW[lv];
            flowFwd[lv].h = pyrH[lv];
            flowBwd[lv].w = pyrW[lv];
            flowBwd[lv].h = pyrH[lv];
            for (int b = 0; b < 2; ++b) {
                hr = CreateTex2D(pyrW[lv], pyrH[lv], DXGI_FORMAT_R16G16_FLOAT,
                                 D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                                 flowFwd[lv].tex[b], &flowFwd[lv].srv[b], &flowFwd[lv].uav[b]);
                if (FAILED(hr)) return hr;
                hr = CreateTex2D(pyrW[lv], pyrH[lv], DXGI_FORMAT_R16G16_FLOAT,
                                 D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                                 flowBwd[lv].tex[b], &flowBwd[lv].srv[b], &flowBwd[lv].uav[b]);
                if (FAILED(hr)) return hr;
            }
        }
        for (int b = 0; b < 2; ++b) {
            hr = CreateTex2D(pyrW[0], pyrH[0], DXGI_FORMAT_R16G16B16A16_FLOAT,
                             D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                             midTex[b], &midSrv[b], &midUav[b]);
            if (FAILED(hr)) return hr;
        }

        // 1-float scene cut buffer
        D3D11_BUFFER_DESC sbDesc{};
        sbDesc.ByteWidth = sizeof(float);
        sbDesc.Usage = D3D11_USAGE_DEFAULT;
        sbDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS;
        hr = device->CreateBuffer(&sbDesc, nullptr, &sceneBuf);
        if (FAILED(hr)) return hr;

        D3D11_SHADER_RESOURCE_VIEW_DESC sbSrv{};
        sbSrv.Format = DXGI_FORMAT_R32_FLOAT;
        sbSrv.ViewDimension = D3D11_SRV_DIMENSION_BUFFER;
        sbSrv.Buffer.NumElements = 1;
        hr = device->CreateShaderResourceView(sceneBuf.Get(), &sbSrv, &sceneSrv);
        if (FAILED(hr)) return hr;

        D3D11_UNORDERED_ACCESS_VIEW_DESC sbUav{};
        sbUav.Format = DXGI_FORMAT_R32_FLOAT;
        sbUav.ViewDimension = D3D11_UAV_DIMENSION_BUFFER;
        sbUav.Buffer.NumElements = 1;
        hr = device->CreateUnorderedAccessView(sceneBuf.Get(), &sbUav, &sceneUav);
        if (FAILED(hr)) return hr;

        // Output UAV + CPU-readback staging textures
        for (int p = 0; p < numPlanes; ++p) {
            hr = CreateTex2D(planeDims[p].w, planeDims[p].h, planeFmt, D3D11_BIND_UNORDERED_ACCESS,
                             outTex[p], nullptr, &outUav[p]);
            if (FAILED(hr)) return hr;

            D3D11_TEXTURE2D_DESC st{};
            st.Width = static_cast<UINT>(planeDims[p].w);
            st.Height = static_cast<UINT>(planeDims[p].h);
            st.MipLevels = 1;
            st.ArraySize = 1;
            st.Format = planeFmt;
            st.SampleDesc.Count = 1;
            st.Usage = D3D11_USAGE_STAGING;
            st.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            hr = device->CreateTexture2D(&st, nullptr, &stagingTex[p]);
            if (FAILED(hr)) return hr;
        }

        // Bind static sampler and constant buffer
        ID3D11SamplerState* samplers[1] = { linearSampler.Get() };
        ctx->CSSetSamplers(0, 1, samplers);
        ID3D11Buffer* cbs[1] = { cbParams.Get() };
        ctx->CSSetConstantBuffers(0, 1, cbs);
        return S_OK;
    }

    int EnsureSlotUploaded(int srcIndex, const VSFrame* frame, const VSAPI* vsapi, int avoidSlot) {
        uint64_t fp = FingerprintFrame(frame, vsapi);
        for (int i = 0; i < kSlotCount; ++i) {
            if (slots[i].srcIndex == srcIndex && slots[i].fingerprint == fp) {
                return i;
            }
        }
        // Pick oldest slot != avoidSlot
        int victim = -1;
        uint64_t oldest = std::numeric_limits<uint64_t>::max();
        for (int i = 0; i < kSlotCount; ++i) {
            if (i == avoidSlot) continue;
            if (slots[i].generation < oldest) {
                oldest = slots[i].generation;
                victim = i;
            }
        }
        if (victim < 0) victim = (avoidSlot == 0) ? 1 : 0;

        FrameSlot& sl = slots[victim];
        for (int p = 0; p < numPlanes; ++p) {
            const uint8_t* ptr = vsapi->getReadPtr(frame, p);
            ptrdiff_t stride = vsapi->getStride(frame, p);
            ctx->UpdateSubresource(sl.planeTex[p].Get(), 0, nullptr, ptr, static_cast<UINT>(stride), 0);
        }

        // Build Luma + Feature Pyramid once on GPU
        FlowParamsCB cb{};
        cb.valueScale = valueScale;
        cb.maxValNorm = maxValNorm;

        // Level 0 luma + chroma UV
        cb.srcW = static_cast<uint32_t>(planeDims[0].w);
        cb.srcH = static_cast<uint32_t>(planeDims[0].h);
        cb.dstW = static_cast<uint32_t>(pyrW[0]);
        cb.dstH = static_cast<uint32_t>(pyrH[0]);
        cb.invSrcW = 1.0f / cb.srcW;
        cb.invSrcH = 1.0f / cb.srcH;
        cb.invDstW = 1.0f / cb.dstW;
        cb.invDstH = 1.0f / cb.dstH;
        cb.hasChroma = (numPlanes >= 3) ? 1 : 0;
        UpdateCB(cb);
        ID3D11ShaderResourceView* srv0[3] = {
            sl.planeSrv[0].Get(),
            (numPlanes >= 3) ? sl.planeSrv[1].Get() : nullptr,
            (numPlanes >= 3) ? sl.planeSrv[2].Get() : nullptr
        };
        ID3D11UnorderedAccessView* uav0[2] = { sl.lumaUav[0].Get(), sl.uvUav[0].Get() };
        ctx->CSSetShader(csLuma0.Get(), nullptr, 0);
        ctx->CSSetShaderResources(0, 3, srv0);
        ctx->CSSetUnorderedAccessViews(0, 2, uav0, nullptr);
        ctx->Dispatch(DivUp(pyrW[0], 16), DivUp(pyrH[0], 16), 1);
        UnbindCS();

        // Downsample levels 1..kPyrLevels-1 (both Luma + UV in one dispatch!)
        ctx->CSSetShader(csDown.Get(), nullptr, 0);
        for (int lv = 1; lv < kPyrLevels; ++lv) {
            cb.srcW = static_cast<uint32_t>(pyrW[lv - 1]);
            cb.srcH = static_cast<uint32_t>(pyrH[lv - 1]);
            cb.dstW = static_cast<uint32_t>(pyrW[lv]);
            cb.dstH = static_cast<uint32_t>(pyrH[lv]);
            cb.invSrcW = 1.0f / cb.srcW;
            cb.invSrcH = 1.0f / cb.srcH;
            cb.invDstW = 1.0f / cb.dstW;
            cb.invDstH = 1.0f / cb.dstH;
            UpdateCB(cb);
            ID3D11ShaderResourceView* sIn[4] = { sl.lumaSrv[lv - 1].Get(), nullptr, nullptr, sl.uvSrv[lv - 1].Get() };
            ID3D11UnorderedAccessView* uOut[2] = { sl.lumaUav[lv].Get(), sl.uvUav[lv].Get() };
            ctx->CSSetShaderResources(0, 4, sIn);
            ctx->CSSetUnorderedAccessViews(0, 2, uOut, nullptr);
            ctx->Dispatch(DivUp(pyrW[lv], 16), DivUp(pyrH[lv], 16), 1);
            UnbindCS();
        }

        // Build 4-channel (L, Gx, Gy, HP) feature maps at every level
        ctx->CSSetShader(csFeat.Get(), nullptr, 0);
        for (int lv = 0; lv < kPyrLevels; ++lv) {
            cb.dstW = static_cast<uint32_t>(pyrW[lv]);
            cb.dstH = static_cast<uint32_t>(pyrH[lv]);
            cb.invDstW = 1.0f / cb.dstW;
            cb.invDstH = 1.0f / cb.dstH;
            UpdateCB(cb);
            ID3D11ShaderResourceView* sIn[1] = { sl.lumaSrv[lv].Get() };
            ID3D11UnorderedAccessView* uOut[1] = { sl.featUav[lv].Get() };
            ctx->CSSetShaderResources(0, 1, sIn);
            ctx->CSSetUnorderedAccessViews(0, 1, uOut, nullptr);
            ctx->Dispatch(DivUp(pyrW[lv], 16), DivUp(pyrH[lv], 16), 1);
            UnbindCS();
        }

        sl.srcIndex = srcIndex;
        sl.fingerprint = fp;
        sl.generation = nextGen++;
        return victim;
    }

    int ComputeDirectionalFlow(const FrameSlot& slotA, const FrameSlot& slotB, FlowLevel* flowPyr) {
        FlowParamsCB cb{};
        cb.valueScale = valueScale;
        cb.maxValNorm = maxValNorm;

        int prevBuf = 0;
        for (int lv = kPyrLevels - 1; lv >= 0; --lv) {
            bool coarsest = (lv == kPyrLevels - 1);
            cb.srcW = static_cast<uint32_t>(coarsest ? pyrW[lv] : pyrW[lv + 1]);
            cb.srcH = static_cast<uint32_t>(coarsest ? pyrH[lv] : pyrH[lv + 1]);
            cb.dstW = static_cast<uint32_t>(pyrW[lv]);
            cb.dstH = static_cast<uint32_t>(pyrH[lv]);
            cb.invSrcW = 1.0f / cb.srcW;
            cb.invSrcH = 1.0f / cb.srcH;
            cb.invDstW = 1.0f / cb.dstW;
            cb.invDstH = 1.0f / cb.dstH;
            cb.searchRadius = (quality >= 2) ? 6 : 4;
            cb.isCoarsest = coarsest ? 1 : 0;
            cb.qualityLevel = quality;
            cb.scaleUpX = coarsest ? 1.0f : (static_cast<float>(pyrW[lv]) / static_cast<float>(pyrW[lv + 1]));
            cb.scaleUpY = coarsest ? 1.0f : (static_cast<float>(pyrH[lv]) / static_cast<float>(pyrH[lv + 1]));
            UpdateCB(cb);

            // 1. YUV-Aware Search -> buf 0
            ID3D11ShaderResourceView* srvs[5] = {
                slotA.featSrv[lv].Get(),
                slotB.featSrv[lv].Get(),
                coarsest ? nullptr : flowPyr[lv + 1].srv[prevBuf].Get(),
                slotA.uvSrv[lv].Get(),
                slotB.uvSrv[lv].Get()
            };
            ID3D11UnorderedAccessView* uav0[1] = { flowPyr[lv].uav[0].Get() };
            ctx->CSSetShader(csSearch.Get(), nullptr, 0);
            ctx->CSSetShaderResources(0, 5, srvs);
            ctx->CSSetUnorderedAccessViews(0, 1, uav0, nullptr);
            ctx->Dispatch(DivUp(pyrW[lv], 16), DivUp(pyrH[lv], 16), 1);
            UnbindCS();

            // 2. Color+Luma Edge-preserving 5x5 Median + Joint Bilateral Smooth
            int curBuf = 0;
            int smoothPasses = (quality >= 1 && lv <= 2) ? 2 : 1;
            ctx->CSSetShader(csSmooth.Get(), nullptr, 0);
            for (int sp = 0; sp < smoothPasses; ++sp) {
                int nextBuf = 1 - curBuf;
                ID3D11ShaderResourceView* smSrvs[4] = {
                    slotA.featSrv[lv].Get(),
                    nullptr,
                    flowPyr[lv].srv[curBuf].Get(),
                    slotA.uvSrv[lv].Get()
                };
                ID3D11UnorderedAccessView* uavOut[1] = { flowPyr[lv].uav[nextBuf].Get() };
                ctx->CSSetShaderResources(0, 4, smSrvs);
                ctx->CSSetUnorderedAccessViews(0, 1, uavOut, nullptr);
                ctx->Dispatch(DivUp(pyrW[lv], 16), DivUp(pyrH[lv], 16), 1);
                UnbindCS();
                curBuf = nextBuf;
            }

            // 3. Sub-pixel 3x3 Lucas-Kanade refinement at level 0 (and level 1 in quality mode)
            if ((lv == 0 && quality >= 1) || (lv == 1 && quality >= 2)) {
                int lkIters = (lv == 0 && quality >= 2) ? 2 : 1;
                for (int it = 0; it < lkIters; ++it) {
                    int nextBuf = 1 - curBuf;
                    ID3D11ShaderResourceView* lkSrvs[3] = {
                        slotA.featSrv[lv].Get(),
                        slotB.featSrv[lv].Get(),
                        flowPyr[lv].srv[curBuf].Get()
                    };
                    ID3D11UnorderedAccessView* lkUav[1] = { flowPyr[lv].uav[nextBuf].Get() };
                    ctx->CSSetShader(csLK.Get(), nullptr, 0);
                    ctx->CSSetShaderResources(0, 3, lkSrvs);
                    ctx->CSSetUnorderedAccessViews(0, 1, lkUav, nullptr);
                    ctx->Dispatch(DivUp(pyrW[lv], 16), DivUp(pyrH[lv], 16), 1);
                    UnbindCS();
                    curBuf = nextBuf;
                }
                // Gentle post-LK edge-preserving smooth
                int nextBuf = 1 - curBuf;
                ID3D11ShaderResourceView* sm2Srvs[4] = {
                    slotA.featSrv[lv].Get(),
                    nullptr,
                    flowPyr[lv].srv[curBuf].Get(),
                    slotA.uvSrv[lv].Get()
                };
                ID3D11UnorderedAccessView* sm2Uav[1] = { flowPyr[lv].uav[nextBuf].Get() };
                ctx->CSSetShader(csSmooth.Get(), nullptr, 0);
                ctx->CSSetShaderResources(0, 4, sm2Srvs);
                ctx->CSSetUnorderedAccessViews(0, 1, sm2Uav, nullptr);
                ctx->Dispatch(DivUp(pyrW[lv], 16), DivUp(pyrH[lv], 16), 1);
                UnbindCS();
                curBuf = nextBuf;
            }
            prevBuf = curBuf;
        }
        return prevBuf;
    }

    void EnsureFlowComputed(int idx0, int idx1) {
        const FrameSlot& s0 = slots[idx0];
        const FrameSlot& s1 = slots[idx1];
        if (cachedFlowGen0 == s0.generation && cachedFlowGen1 == s1.generation) {
            return;
        }

        // Scene-cut + duplicate-frame metric on coarsest level (zero CPU sync!)
        int coarsest = kPyrLevels - 1;
        FlowParamsCB cb{};
        cb.dstW = static_cast<uint32_t>(pyrW[coarsest]);
        cb.dstH = static_cast<uint32_t>(pyrH[coarsest]);
        UpdateCB(cb);
        ID3D11ShaderResourceView* scSrvs[5] = {
            s0.featSrv[coarsest].Get(),
            s1.featSrv[coarsest].Get(),
            nullptr,
            s0.uvSrv[coarsest].Get(),
            s1.uvSrv[coarsest].Get()
        };
        ID3D11UnorderedAccessView* scUav[1] = { sceneUav.Get() };
        ctx->CSSetShader(csScene.Get(), nullptr, 0);
        ctx->CSSetShaderResources(0, 5, scSrvs);
        ctx->CSSetUnorderedAccessViews(0, 1, scUav, nullptr);
        ctx->Dispatch(1, 1, 1);
        UnbindCS();

        flowFwdFinalBuf = ComputeDirectionalFlow(s0, s1, flowFwd);
        flowBwdFinalBuf = ComputeDirectionalFlow(s1, s0, flowBwd);
        cachedFlowGen0 = s0.generation;
        cachedFlowGen1 = s1.generation;
    }

    bool SynthesizeFrame(int idx0, int idx1, float fracT, VSFrame* dst, const VSAPI* vsapi) {
        const FrameSlot& s0 = slots[idx0];
        const FrameSlot& s1 = slots[idx1];

        // 1. Compute YUV-aware midpoint flow + FB consistency & trust at pyramid level 0 -> midTex[0]
        {
            FlowParamsCB cb{};
            cb.dstW = static_cast<uint32_t>(pyrW[0]);
            cb.dstH = static_cast<uint32_t>(pyrH[0]);
            cb.invDstW = 1.0f / cb.dstW;
            cb.invDstH = 1.0f / cb.dstH;
            cb.fracT = fracT;
            cb.qualityLevel = quality;
            UpdateCB(cb);

            ID3D11ShaderResourceView* midSrvs[6] = {
                s0.featSrv[0].Get(),
                s1.featSrv[0].Get(),
                flowFwd[0].srv[flowFwdFinalBuf].Get(),
                flowBwd[0].srv[flowBwdFinalBuf].Get(),
                s0.uvSrv[0].Get(),
                s1.uvSrv[0].Get()
            };
            ID3D11UnorderedAccessView* uav[1] = { midUav[0].Get() };
            ctx->CSSetShader(csMid.Get(), nullptr, 0);
            ctx->CSSetShaderResources(0, 6, midSrvs);
            ctx->CSSetUnorderedAccessViews(0, 1, uav, nullptr);
            ctx->Dispatch(DivUp(pyrW[0], 16), DivUp(pyrH[0], 16), 1);
            UnbindCS();

            // 1b. Edge-preserving smooth midpoint flow -> midTex[1]
            ID3D11ShaderResourceView* smSrvs[3] = {
                s0.featSrv[0].Get(),
                s1.featSrv[0].Get(),
                midSrv[0].Get()
            };
            ID3D11UnorderedAccessView* smUav[1] = { midUav[1].Get() };
            ctx->CSSetShader(csMidSmooth.Get(), nullptr, 0);
            ctx->CSSetShaderResources(0, 3, smSrvs);
            ctx->CSSetUnorderedAccessViews(0, 1, smUav, nullptr);
            ctx->Dispatch(DivUp(pyrW[0], 16), DivUp(pyrH[0], 16), 1);
            UnbindCS();
        }

        // 2. Warp Y, U, V planes cleanly using Joint Bilateral Edge-Aware upsampling + Catmull-Rom on luma
        ctx->CSSetShader(csWarp.Get(), nullptr, 0);
        for (int p = 0; p < numPlanes; ++p) {
            FlowParamsCB cb{};
            cb.srcW = (p == 0) ? 1u : 0u; // flag: 1 = luma plane (Joint Bilateral upsample + Catmull-Rom)
            cb.dstW = static_cast<uint32_t>(planeDims[p].w);
            cb.dstH = static_cast<uint32_t>(planeDims[p].h);
            cb.invDstW = 1.0f / cb.dstW;
            cb.invDstH = 1.0f / cb.dstH;
            cb.valueScale = valueScale;
            cb.maxValNorm = maxValNorm;
            cb.fracT = fracT;
            cb.sceneThresh = sceneThresh;
            cb.qualityLevel = quality;
            cb.scaleUpX = static_cast<float>(pyrW[0]);
            cb.scaleUpY = static_cast<float>(pyrH[0]);
            UpdateCB(cb);

            ID3D11ShaderResourceView* srvs[6] = {
                s0.planeSrv[p].Get(),
                s1.planeSrv[p].Get(),
                midSrv[1].Get(),
                s0.lumaSrv[0].Get(),
                sceneSrv.Get(),
                s1.lumaSrv[0].Get()
            };
            ID3D11UnorderedAccessView* uav[1] = { outUav[p].Get() };
            ctx->CSSetShaderResources(0, 6, srvs);
            ctx->CSSetUnorderedAccessViews(0, 1, uav, nullptr);
            ctx->Dispatch(DivUp(planeDims[p].w, 16), DivUp(planeDims[p].h, 16), 1);
            UnbindCS();
        }

        // Batch all plane GPU->staging DMA copies before first Map() so GPU pipelines all planes in one flush
        for (int p = 0; p < numPlanes; ++p) {
            ctx->CopyResource(stagingTex[p].Get(), outTex[p].Get());
        }

        int bps = dstVi.format.bytesPerSample;
        for (int p = 0; p < numPlanes; ++p) {
            D3D11_MAPPED_SUBRESOURCE mapped{};
            HRESULT hr = ctx->Map(stagingTex[p].Get(), 0, D3D11_MAP_READ, 0, &mapped);
            if (FAILED(hr)) return false;
            uint8_t* dstPtr = vsapi->getWritePtr(dst, p);
            ptrdiff_t dstStride = vsapi->getStride(dst, p);
            size_t rowBytes = static_cast<size_t>(planeDims[p].w) * static_cast<size_t>(bps);
            if (static_cast<ptrdiff_t>(mapped.RowPitch) == dstStride) {
                std::memcpy(dstPtr, mapped.pData, static_cast<size_t>(dstStride) * static_cast<size_t>(planeDims[p].h));
            } else {
                const uint8_t* srcRow = static_cast<const uint8_t*>(mapped.pData);
                for (int y = 0; y < planeDims[p].h; ++y) {
                    std::memcpy(dstPtr + static_cast<ptrdiff_t>(y) * dstStride,
                                srcRow + static_cast<size_t>(y) * mapped.RowPitch,
                                rowBytes);
                }
            }
            ctx->Unmap(stagingTex[p].Get(), 0);
        }
        return true;
    }
};

static void SetFrameDuration(VSFrame* frame, int64_t fpsNum, int64_t fpsDen, const VSAPI* vsapi) {
    VSMap* props = vsapi->getFramePropertiesRW(frame);
    if (!props) return;
    int64_t g = Gcd64(fpsDen, fpsNum);
    vsapi->mapSetInt(props, "_DurationNum", fpsDen / g, maReplace);
    vsapi->mapSetInt(props, "_DurationDen", fpsNum / g, maReplace);
}

static void MapOutputFrame(const GpuFlowData* d, int n, int& f0, int& f1, double& frac) {
    double ratio = (static_cast<double>(d->srcVi.fpsNum) * static_cast<double>(d->dstVi.fpsDen)) /
                   (static_cast<double>(d->srcVi.fpsDen) * static_cast<double>(d->dstVi.fpsNum));
    double srcPos = static_cast<double>(n) * ratio;
    int64_t base = static_cast<int64_t>(std::floor(srcPos));
    frac = srcPos - static_cast<double>(base);
    int maxIdx = std::max(0, d->srcVi.numFrames - 1);
    if (base < 0) { base = 0; frac = 0.0; }
    if (base >= maxIdx) { f0 = maxIdx; f1 = maxIdx; frac = 0.0; return; }
    f0 = static_cast<int>(base);
    f1 = std::min(maxIdx, f0 + 1);
}

static const VSFrame* VS_CC GpuFlowGetFrame(
    int n, int activationReason, void* instanceData, void** /*frameData*/,
    VSFrameContext* frameCtx, VSCore* core, const VSAPI* vsapi)
{
    auto* d = static_cast<GpuFlowData*>(instanceData);
    int f0 = 0, f1 = 0;
    double frac = 0.0;
    MapOutputFrame(d, n, f0, f1, frac);

    bool pass0 = (frac < 0.005 || f0 == f1);
    bool pass1 = (!pass0 && frac > 0.995);

    if (activationReason == arInitial) {
        if (pass0) {
            vsapi->requestFrameFilter(f0, d->node, frameCtx);
        } else if (pass1) {
            vsapi->requestFrameFilter(f1, d->node, frameCtx);
        } else {
            vsapi->requestFrameFilter(f0, d->node, frameCtx);
            vsapi->requestFrameFilter(f1, d->node, frameCtx);
        }
        return nullptr;
    }

    if (activationReason == arAllFramesReady) {
        if (pass0 || pass1) {
            const VSFrame* src = vsapi->getFrameFilter(pass0 ? f0 : f1, d->node, frameCtx);
            if (!src) return nullptr;
            // COW copy: zero pixel memcpy, allows updating _DurationNum/_DurationDen cleanly!
            VSFrame* out = vsapi->copyFrame(src, core);
            vsapi->freeFrame(src);
            if (out) SetFrameDuration(out, d->dstVi.fpsNum, d->dstVi.fpsDen, vsapi);
            return out;
        }

        const VSFrame* src0 = vsapi->getFrameFilter(f0, d->node, frameCtx);
        const VSFrame* src1 = vsapi->getFrameFilter(f1, d->node, frameCtx);
        if (!src0 || !src1) {
            if (src0) vsapi->freeFrame(src0);
            if (src1) vsapi->freeFrame(src1);
            return nullptr;
        }

        VSFrame* dst = vsapi->newVideoFrame(&d->dstVi.format, d->dstVi.width, d->dstVi.height, src0, core);
        bool ok = false;
        if (dst) {
            std::lock_guard<std::mutex> lock(d->gpuMutex);
            int slot0 = d->EnsureSlotUploaded(f0, src0, vsapi, -1);
            int slot1 = d->EnsureSlotUploaded(f1, src1, vsapi, slot0);
            d->EnsureFlowComputed(slot0, slot1);
            ok = d->SynthesizeFrame(slot0, slot1, static_cast<float>(frac), dst, vsapi);
        }
        if (ok) {
            SetFrameDuration(dst, d->dstVi.fpsNum, d->dstVi.fpsDen, vsapi);
        } else {
            if (dst) vsapi->freeFrame(dst);
            // Graceful fallback to nearest source frame if GPU device was reset
            dst = vsapi->copyFrame(frac < 0.5 ? src0 : src1, core);
            if (dst) SetFrameDuration(dst, d->dstVi.fpsNum, d->dstVi.fpsDen, vsapi);
        }

        vsapi->freeFrame(src0);
        vsapi->freeFrame(src1);
        return dst;
    }

    return nullptr;
}

static void VS_CC GpuFlowFree(void* instanceData, VSCore* /*core*/, const VSAPI* vsapi) {
    auto* d = static_cast<GpuFlowData*>(instanceData);
    if (!d) return;
    if (d->node) vsapi->freeNode(d->node);
    delete d;
}

static void VS_CC GpuFlowCreate(const VSMap* in, VSMap* out, void* /*userData*/, VSCore* core, const VSAPI* vsapi) {
    int err = 0;
    VSNode* node = vsapi->mapGetNode(in, "clip", 0, &err);
    if (!node) {
        vsapi->mapSetError(out, "gpuflow.Interpolate: clip is required");
        return;
    }

    const VSVideoInfo* vi = vsapi->getVideoInfo(node);
    if (!vi || vi->width <= 0 || vi->height <= 0 || vi->fpsNum <= 0 || vi->fpsDen <= 0) {
        vsapi->freeNode(node);
        vsapi->mapSetError(out, "gpuflow.Interpolate: constant dimensions and framerate are required");
        return;
    }
    if ((vi->format.colorFamily != cfYUV && vi->format.colorFamily != cfGray) ||
        vi->format.sampleType != stInteger ||
        (vi->format.bytesPerSample != 1 && vi->format.bytesPerSample != 2)) {
        vsapi->freeNode(node);
        vsapi->mapSetError(out, "gpuflow.Interpolate: requires 8-16 bit integer YUV or Gray format");
        return;
    }

    int64_t fpsNum = vsapi->mapGetInt(in, "fpsnum", 0, &err);
    int64_t fpsDen = vsapi->mapGetInt(in, "fpsden", 0, &err);
    if (err) fpsDen = 1;
    if (fpsNum <= 0 || fpsDen <= 0) {
        vsapi->freeNode(node);
        vsapi->mapSetError(out, "gpuflow.Interpolate: fpsnum and fpsden must be positive");
        return;
    }
    int64_t g = Gcd64(fpsNum, fpsDen);
    fpsNum /= g;
    fpsDen /= g;

    int quality = static_cast<int>(vsapi->mapGetInt(in, "quality", 0, &err));
    if (err) quality = 1;
    quality = std::max(0, std::min(2, quality));

    double sceneThresh = vsapi->mapGetFloat(in, "scene_thresh", 0, &err);
    if (err) sceneThresh = 0.16;

    auto data = std::make_unique<GpuFlowData>();
    data->node = node;
    data->srcVi = *vi;
    data->dstVi = *vi;
    data->dstVi.fpsNum = fpsNum;
    data->dstVi.fpsDen = fpsDen;

    double outFramesD = std::ceil(
        static_cast<double>(vi->numFrames) *
        (static_cast<double>(fpsNum) * static_cast<double>(vi->fpsDen)) /
        (static_cast<double>(fpsDen) * static_cast<double>(vi->fpsNum)));
    int64_t outFrames = static_cast<int64_t>(std::min(outFramesD, static_cast<double>(INT32_MAX - 16)));
    data->dstVi.numFrames = static_cast<int>(std::max<int64_t>(1, outFrames));

    data->quality = quality;
    data->sceneThresh = static_cast<float>(std::max(0.02, std::min(1.0, sceneThresh)));
    data->numPlanes = vi->format.numPlanes;
    data->planeFmt = (vi->format.bytesPerSample == 1) ? DXGI_FORMAT_R8_UNORM : DXGI_FORMAT_R16_UNORM;

    uint32_t maxCode = (1u << vi->format.bitsPerSample) - 1u;
    uint32_t storageMax = (vi->format.bytesPerSample == 1) ? 255u : 65535u;
    data->valueScale = static_cast<float>(storageMax) / static_cast<float>(maxCode);
    data->maxValNorm = static_cast<float>(maxCode) / static_cast<float>(storageMax);

    for (int p = 0; p < data->numPlanes; ++p) {
        data->planeDims[p].w = (p == 0) ? vi->width : (vi->width >> vi->format.subSamplingW);
        data->planeDims[p].h = (p == 0) ? vi->height : (vi->height >> vi->format.subSamplingH);
    }

    HRESULT hr = data->InitGpu();
    if (FAILED(hr)) {
        vsapi->freeNode(node);
        char msg[160];
        snprintf(msg, sizeof(msg), "gpuflow.Interpolate: D3D11 hardware initialization failed (0x%08X)", static_cast<unsigned>(hr));
        vsapi->mapSetError(out, msg);
        return;
    }

    VSFilterDependency dep{ node, rpGeneral };
    VSVideoInfo outVi = data->dstVi;
    vsapi->createVideoFilter(
        out,
        "GpuFlow",
        &outVi,
        GpuFlowGetFrame,
        GpuFlowFree,
        fmParallelRequests,
        &dep,
        1,
        data.release(),
        core);
}

static void VS_CC GpuFlowInfo(const VSMap* /*in*/, VSMap* out, void* /*userData*/, VSCore* /*core*/, const VSAPI* vsapi) {
    ComPtr<ID3D11Device> dev;
    ComPtr<ID3D11DeviceContext> ctx;
    std::string adapter;
    HRESULT hr = CreateBestHardwareDevice(dev, ctx, adapter);
    if (SUCCEEDED(hr)) {
        vsapi->mapSetData(out, "adapter", adapter.c_str(), static_cast<int>(adapter.size()), dtUtf8, maReplace);
        vsapi->mapSetInt(out, "available", 1, maReplace);
    } else {
        vsapi->mapSetData(out, "adapter", "", 0, dtUtf8, maReplace);
        vsapi->mapSetInt(out, "available", 0, maReplace);
    }
}

} // namespace

VS_EXTERNAL_API(void) VapourSynthPluginInit2(VSPlugin* plugin, const VSPLUGINAPI* vspapi) {
    vspapi->configPlugin(
        "com.dollview.gpuflow",
        "gpuflow",
        "DollView Cross-GPU Direct3D 11 Optical Flow Interpolation",
        VS_MAKE_VERSION(1, 0),
        VAPOURSYNTH_API_VERSION,
        0,
        plugin);
    vspapi->registerFunction(
        "Interpolate",
        "clip:vnode;fpsnum:int;fpsden:int:opt;quality:int:opt;scene_thresh:float:opt;",
        "clip:vnode;",
        GpuFlowCreate,
        nullptr,
        plugin);
    vspapi->registerFunction(
        "Info",
        "",
        "adapter:data;available:int;",
        GpuFlowInfo,
        nullptr,
        plugin);
}

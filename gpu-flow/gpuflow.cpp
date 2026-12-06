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
#include "nvOpticalFlowD3D11.h"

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
#include "cs_nvprep.h"
#include "cs_nvscene.h"
#include "cs_nvmid.h"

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
    float splitX;
    int32_t splitFlip;
};
static_assert(sizeof(FlowParamsCB) == 80, "FlowParamsCB size mismatch");

struct SplitSharedState {
    volatile LONG enabled;       // 0 = off, 1 = on (DollView -> GpuFlow)
    volatile LONG splitMilli;    // 0..10000 -> [0.0f..1.0f] (DollView -> GpuFlow)
    volatile LONG flipSide;      // 0 = original on left, 1 = original on right (hflip)
    volatile LONG activeBackend; // 0 = inactive, 1 = D3D11, 2 = NVIDIA NVOF (GpuFlow -> DollView)
};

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

static std::wstring Utf8ToWide(const char* str, int len) {
    if (!str || len <= 0) return L"";
    int needed = MultiByteToWideChar(CP_UTF8, 0, str, len, nullptr, 0);
    if (needed <= 0) return L"";
    std::wstring out(static_cast<size_t>(needed), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, str, len, &out[0], needed);
    return out;
}

static HRESULT CreateBestHardwareDevice(
    ComPtr<ID3D11Device>& outDevice,
    ComPtr<ID3D11DeviceContext>& outCtx,
    std::string& outAdapterName,
    UINT* outVendorId = nullptr)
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
        if (outVendorId) *outVendorId = bestDesc.VendorId;
    }
    return hr;
}

typedef NV_OF_STATUS(NVOFAPI* PfnNvOFCreateInstanceD3D11)(uint32_t apiVer, NV_OF_D3D11_API_FUNCTION_LIST* functionList);

static bool ProbeNvOFHardware(ID3D11Device* dev, ID3D11DeviceContext* ctx, UINT vendorId) {
    if (vendorId != 0x10DE || !dev || !ctx) return false;
    HMODULE dll = LoadLibraryExW(L"nvofapi64.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!dll) return false;
    bool ok = false;
    auto createInst = reinterpret_cast<PfnNvOFCreateInstanceD3D11>(GetProcAddress(dll, "NvOFAPICreateInstanceD3D11"));
    if (createInst) {
        NV_OF_D3D11_API_FUNCTION_LIST api{};
        if (createInst(NV_OF_API_VERSION, &api) == NV_OF_SUCCESS && api.nvCreateOpticalFlowD3D11 && api.nvOFDestroy) {
            NvOFHandle h = nullptr;
            if (api.nvCreateOpticalFlowD3D11(dev, ctx, &h) == NV_OF_SUCCESS && h) {
                ok = true;
                api.nvOFDestroy(h);
            }
        }
    }
    FreeLibrary(dll);
    return ok;
}

struct GpuFlowData {
    VSNode* node = nullptr;
    VSVideoInfo srcVi{};
    VSVideoInfo dstVi{};
    int quality = 1;       // 0=fast, 1=balanced, 2=quality
    int requestedBackend = 0; // 0=auto, 1=nvof, 2=d3d11
    float sceneThresh = 0.16f;
    float valueScale = 1.0f;
    float maxValNorm = 1.0f;
    DXGI_FORMAT planeFmt = DXGI_FORMAT_R8_UNORM;
    int numPlanes = 3;
    PlaneDims planeDims[3]{};
    std::mutex gpuMutex;

    float staticSplitX = -1.0f;
    HANDLE shmHandle = nullptr;
    SplitSharedState* shmView = nullptr;
    bool shmWritable = false;

    // NVIDIA Hardware Optical Flow Accelerator (OFA) D3D11 backend
    bool useNvof = false;
    bool nvofHasCost = false;
    bool d3d11FlowReady = false;
    HMODULE nvofDll = nullptr;
    NV_OF_D3D11_API_FUNCTION_LIST nvofApi{};
    NvOFHandle nvofHandle = nullptr;
    int nvofW = 0, nvofH = 0;
    int nvofOutW = 0, nvofOutH = 0;
    int nvofGridSize = 4;
    int lastNvofSrc0 = -100;
    ComPtr<ID3D11Texture2D> nvofInTex[kSlotCount];
    ComPtr<ID3D11ShaderResourceView> nvofInSrv[kSlotCount];
    ComPtr<ID3D11UnorderedAccessView> nvofInUav[kSlotCount];
    NvOFGPUBufferHandle nvofInBuf[kSlotCount]{};
    ComPtr<ID3D11Texture2D> nvofFwdTex, nvofBwdTex;
    ComPtr<ID3D11ShaderResourceView> nvofFwdSrv, nvofBwdSrv;
    NvOFGPUBufferHandle nvofFwdBuf = nullptr, nvofBwdBuf = nullptr;
    ComPtr<ID3D11Texture2D> nvofFwdCostTex, nvofBwdCostTex;
    ComPtr<ID3D11ShaderResourceView> nvofFwdCostSrv, nvofBwdCostSrv;
    NvOFGPUBufferHandle nvofFwdCostBuf = nullptr, nvofBwdCostBuf = nullptr;

    ~GpuFlowData() {
        ReleaseNvOF();
        CloseSplitShm();
    }

    void ReleaseNvOF() {
        useNvof = false;
        nvofHasCost = false;
        if (nvofHandle && nvofApi.nvOFUnregisterResourceD3D11) {
            for (int i = 0; i < kSlotCount; ++i) {
                if (nvofInBuf[i]) { nvofApi.nvOFUnregisterResourceD3D11(nvofInBuf[i]); nvofInBuf[i] = nullptr; }
            }
            if (nvofFwdBuf) { nvofApi.nvOFUnregisterResourceD3D11(nvofFwdBuf); nvofFwdBuf = nullptr; }
            if (nvofBwdBuf) { nvofApi.nvOFUnregisterResourceD3D11(nvofBwdBuf); nvofBwdBuf = nullptr; }
            if (nvofFwdCostBuf) { nvofApi.nvOFUnregisterResourceD3D11(nvofFwdCostBuf); nvofFwdCostBuf = nullptr; }
            if (nvofBwdCostBuf) { nvofApi.nvOFUnregisterResourceD3D11(nvofBwdCostBuf); nvofBwdCostBuf = nullptr; }
        }
        if (nvofHandle && nvofApi.nvOFDestroy) {
            nvofApi.nvOFDestroy(nvofHandle);
            nvofHandle = nullptr;
        }
        for (int i = 0; i < kSlotCount; ++i) {
            nvofInUav[i].Reset(); nvofInSrv[i].Reset(); nvofInTex[i].Reset();
        }
        nvofFwdSrv.Reset(); nvofFwdTex.Reset();
        nvofBwdSrv.Reset(); nvofBwdTex.Reset();
        nvofFwdCostSrv.Reset(); nvofFwdCostTex.Reset();
        nvofBwdCostSrv.Reset(); nvofBwdCostTex.Reset();
        if (nvofDll) {
            FreeLibrary(nvofDll);
            nvofDll = nullptr;
        }
    }

    void OpenSplitShm(const std::wstring& name) {
        CloseSplitShm();
        if (name.empty()) return;
        HANDLE h = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, name.c_str());
        bool writable = (h != nullptr);
        if (!h) {
            h = OpenFileMappingW(FILE_MAP_READ, FALSE, name.c_str());
        }
        if (!h) return;
        void* view = MapViewOfFile(h, writable ? (FILE_MAP_READ | FILE_MAP_WRITE) : FILE_MAP_READ, 0, 0, sizeof(SplitSharedState));
        if (!view) {
            CloseHandle(h);
            return;
        }
        shmHandle = h;
        shmView = static_cast<SplitSharedState*>(view);
        shmWritable = writable;
    }

    void ReportActiveBackend(LONG backendCode) {
        if (shmView && shmWritable) {
            InterlockedExchange(&shmView->activeBackend, backendCode);
        }
    }

    void CloseSplitShm() {
        if (shmView) {
            if (shmWritable) {
                InterlockedExchange(&shmView->activeBackend, 0);
            }
            UnmapViewOfFile(shmView);
            shmView = nullptr;
        }
        shmWritable = false;
        if (shmHandle) {
            CloseHandle(shmHandle);
            shmHandle = nullptr;
        }
    }

    void ReadSplitState(float& outSplitX, int32_t& outFlip) const {
        outSplitX = -1.0f;
        outFlip = 0;
        if (shmView) {
            LONG en = shmView->enabled;
            MemoryBarrier();
            if (en != 0) {
                LONG milli = shmView->splitMilli;
                LONG flip = shmView->flipSide;
                milli = std::max<LONG>(0, std::min<LONG>(10000, milli));
                outSplitX = static_cast<float>(milli) * 0.0001f;
                outFlip = (flip != 0) ? 1 : 0;
                return;
            }
        }
        if (staticSplitX >= 0.0f) {
            outSplitX = std::max(0.0f, std::min(1.0f, staticSplitX));
            outFlip = 0;
        }
    }

    std::string adapterName;
    UINT adapterVendorId = 0;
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
    ComPtr<ID3D11ComputeShader> csNvPrep;
    ComPtr<ID3D11ComputeShader> csNvScene;
    ComPtr<ID3D11ComputeShader> csNvMid;

    int activePyrLevels = kPyrLevels;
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
        D3D11_MAPPED_SUBRESOURCE mapped{};
        if (SUCCEEDED(ctx->Map(cbParams.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped))) {
            std::memcpy(mapped.pData, &cb, sizeof(FlowParamsCB));
            ctx->Unmap(cbParams.Get(), 0);
        }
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
        HRESULT hr = CreateBestHardwareDevice(device, ctx, adapterName, &adapterVendorId);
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
        hr = device->CreateComputeShader(g_CS_NvofPrepare, sizeof(g_CS_NvofPrepare), nullptr, &csNvPrep);
        if (FAILED(hr)) return hr;
        hr = device->CreateComputeShader(g_CS_SceneCutLuma, sizeof(g_CS_SceneCutLuma), nullptr, &csNvScene);
        if (FAILED(hr)) return hr;
        hr = device->CreateComputeShader(g_CS_NvofMidpoint, sizeof(g_CS_NvofMidpoint), nullptr, &csNvMid);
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
        cbDesc.Usage = D3D11_USAGE_DYNAMIC;
        cbDesc.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        cbDesc.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        hr = device->CreateBuffer(&cbDesc, nullptr, &cbParams);
        if (FAILED(hr)) return hr;

        // Source plane SRVs (shared by both NVOF and D3D11 flow backends)
        for (int s = 0; s < kSlotCount; ++s) {
            for (int p = 0; p < numPlanes; ++p) {
                hr = CreateTex2D(planeDims[p].w, planeDims[p].h, planeFmt, D3D11_BIND_SHADER_RESOURCE,
                                 slots[s].planeTex[p], &slots[s].planeSrv[p], nullptr);
                if (FAILED(hr)) return hr;
            }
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

        // Try NVIDIA dedicated hardware Optical Flow Accelerator (OFA) first on NVIDIA GPUs;
        // AMD, Intel, pre-Turing NVIDIA, or small test clips seamlessly use optimized D3D11 HLSL flow.
        if (requestedBackend != 2 && InitNvOF()) {
            useNvof = true;
            ReportActiveBackend(2);
        } else {
            hr = InitD3D11FlowResources();
            if (FAILED(hr)) return hr;
            ReportActiveBackend(1);
        }

        // Bind static sampler and constant buffer
        ID3D11SamplerState* samplers[1] = { linearSampler.Get() };
        ctx->CSSetSamplers(0, 1, samplers);
        ID3D11Buffer* cbs[1] = { cbParams.Get() };
        ctx->CSSetConstantBuffers(0, 1, cbs);
        return S_OK;
    }

    bool InitNvOF() {
        if (adapterVendorId != 0x10DE) return false;
        nvofDll = LoadLibraryExW(L"nvofapi64.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!nvofDll) return false;
        auto createInst = reinterpret_cast<PfnNvOFCreateInstanceD3D11>(GetProcAddress(nvofDll, "NvOFAPICreateInstanceD3D11"));
        if (!createInst) { ReleaseNvOF(); return false; }
        if (createInst(NV_OF_API_VERSION, &nvofApi) != NV_OF_SUCCESS) { ReleaseNvOF(); return false; }
        if (!nvofApi.nvCreateOpticalFlowD3D11 || !nvofApi.nvOFInit || !nvofApi.nvOFExecute ||
            !nvofApi.nvOFRegisterResourceD3D11 || !nvofApi.nvOFUnregisterResourceD3D11 ||
            !nvofApi.nvOFGetSurfaceFormatCountD3D11 || !nvofApi.nvOFGetSurfaceFormatD3D11 ||
            !nvofApi.nvOFGetCaps || !nvofApi.nvOFDestroy) {
            ReleaseNvOF();
            return false;
        }
        if (nvofApi.nvCreateOpticalFlowD3D11(device.Get(), ctx.Get(), &nvofHandle) != NV_OF_SUCCESS || !nvofHandle) {
            ReleaseNvOF();
            return false;
        }

        auto getCapScalar = [&](NV_OF_CAPS cap, uint32_t defVal) -> uint32_t {
            uint32_t cnt = 0;
            if (nvofApi.nvOFGetCaps(nvofHandle, cap, nullptr, &cnt) != NV_OF_SUCCESS || cnt == 0) return defVal;
            std::vector<uint32_t> vals(cnt, 0);
            if (nvofApi.nvOFGetCaps(nvofHandle, cap, vals.data(), &cnt) != NV_OF_SUCCESS || cnt == 0) return defVal;
            return vals[0];
        };

        uint32_t minW = std::max<uint32_t>(160, getCapScalar(NV_OF_CAPS_WIDTH_MIN, 160));
        uint32_t minH = std::max<uint32_t>(120, getCapScalar(NV_OF_CAPS_HEIGHT_MIN, 120));
        uint32_t maxW = getCapScalar(NV_OF_CAPS_WIDTH_MAX, 8192);
        uint32_t maxH = getCapScalar(NV_OF_CAPS_HEIGHT_MAX, 8192);
        if (static_cast<uint32_t>(srcVi.width) < minW || static_cast<uint32_t>(srcVi.height) < minH) {
            ReleaseNvOF();
            return false;
        }

        uint32_t gridCnt = 0;
        std::vector<uint32_t> gridVals;
        if (nvofApi.nvOFGetCaps(nvofHandle, NV_OF_CAPS_SUPPORTED_OUTPUT_GRID_SIZES, nullptr, &gridCnt) == NV_OF_SUCCESS && gridCnt > 0) {
            gridVals.resize(gridCnt, 0);
            nvofApi.nvOFGetCaps(nvofHandle, NV_OF_CAPS_SUPPORTED_OUTPUT_GRID_SIZES, gridVals.data(), &gridCnt);
        }
        auto supportsGrid = [&](uint32_t g) -> bool {
            return std::find(gridVals.begin(), gridVals.end(), g) != gridVals.end();
        };

        NV_OF_OUTPUT_VECTOR_GRID_SIZE chosenGrid = NV_OF_OUTPUT_VECTOR_GRID_SIZE_4;
        chosenGrid = supportsGrid(2) ? NV_OF_OUTPUT_VECTOR_GRID_SIZE_2 :
                     (supportsGrid(4) ? NV_OF_OUTPUT_VECTOR_GRID_SIZE_4 : NV_OF_OUTPUT_VECTOR_GRID_SIZE_1);
        nvofGridSize = static_cast<int>(chosenGrid);

        auto hasDxgiFmt = [&](NV_OF_BUFFER_USAGE usage, DXGI_FORMAT wanted) -> bool {
            uint32_t cnt = 0;
            if (nvofApi.nvOFGetSurfaceFormatCountD3D11(nvofHandle, usage, NV_OF_MODE_OPTICALFLOW, &cnt) != NV_OF_SUCCESS || cnt == 0)
                return false;
            std::vector<DXGI_FORMAT> fmts(cnt);
            if (nvofApi.nvOFGetSurfaceFormatD3D11(nvofHandle, usage, NV_OF_MODE_OPTICALFLOW, fmts.data()) != NV_OF_SUCCESS)
                return false;
            return std::find(fmts.begin(), fmts.end(), wanted) != fmts.end();
        };

        if (!hasDxgiFmt(NV_OF_BUFFER_USAGE_INPUT, DXGI_FORMAT_R8_UNORM) ||
            !hasDxgiFmt(NV_OF_BUFFER_USAGE_OUTPUT, DXGI_FORMAT_R16G16_SINT)) {
            ReleaseNvOF();
            return false;
        }
        // Full YUV + FB consistency + motionGain anti-halo gating in CS_NvofMidpoint outperforms raw 8-bit OFA cost
        bool wantCost = false;

        // Pick NVOF input dimensions: 1280x720 grid 2 (640x360) for fast, 1920x1080 grid 2 (960x540) for auto & quality!
        int capW = (quality == 0) ? 1280 : 1920;
        int capH = (quality == 0) ? 720  : 1080;
        double scale = std::min(1.0, std::min(
            static_cast<double>(capW) / std::max(1, srcVi.width),
            static_cast<double>(capH) / std::max(1, srcVi.height)));
        int w = static_cast<int>(std::lround(srcVi.width * scale));
        int h = static_cast<int>(std::lround(srcVi.height * scale));
        w = ((w + 31) / 32) * 32;
        h = ((h + 15) / 16) * 16;
        w = std::max<int>(static_cast<int>(minW), std::min<int>(static_cast<int>(maxW), w));
        h = std::max<int>(static_cast<int>(minH), std::min<int>(static_cast<int>(maxH), h));
        nvofW = w;
        nvofH = h;
        nvofOutW = (nvofW + nvofGridSize - 1) / nvofGridSize;
        nvofOutH = (nvofH + nvofGridSize - 1) / nvofGridSize;

        NV_OF_INIT_PARAMS initParams{};
        initParams.width = static_cast<uint32_t>(nvofW);
        initParams.height = static_cast<uint32_t>(nvofH);
        initParams.outGridSize = chosenGrid;
        initParams.hintGridSize = NV_OF_HINT_VECTOR_GRID_SIZE_UNDEFINED;
        initParams.mode = NV_OF_MODE_OPTICALFLOW;
        initParams.perfLevel = (quality == 0) ? NV_OF_PERF_LEVEL_FAST :
                               ((quality == 1) ? NV_OF_PERF_LEVEL_MEDIUM : NV_OF_PERF_LEVEL_SLOW);
        initParams.enableExternalHints = NV_OF_FALSE;
        initParams.enableOutputCost = NV_OF_FALSE;
        initParams.hPrivData = nullptr;
        initParams.disparityRange = NV_OF_STEREO_DISPARITY_RANGE_UNDEFINED;
        initParams.enableRoi = NV_OF_FALSE;
        initParams.predDirection = NV_OF_PRED_DIRECTION_BOTH;
        initParams.enableGlobalFlow = NV_OF_FALSE;
        initParams.inputBufferFormat = NV_OF_BUFFER_FORMAT_GRAYSCALE8;

        if (nvofApi.nvOFInit(nvofHandle, &initParams) != NV_OF_SUCCESS) {
            ReleaseNvOF();
            return false;
        }

        // Allocate & register D3D11 textures for NVOF input (R8_UNORM), bidirectional flow (R16G16_SINT) & YUV guide maps
        for (int s = 0; s < kSlotCount; ++s) {
            if (FAILED(CreateTex2D(nvofW, nvofH, DXGI_FORMAT_R8_UNORM,
                                   D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                                   nvofInTex[s], &nvofInSrv[s], &nvofInUav[s]))) {
                ReleaseNvOF(); return false;
            }
            if (nvofApi.nvOFRegisterResourceD3D11(nvofHandle, nvofInTex[s].Get(), &nvofInBuf[s]) != NV_OF_SUCCESS) {
                ReleaseNvOF(); return false;
            }
            // Lightweight R8_UNORM luma + R16G16_FLOAT chroma guides at flow-grid size for color-aware midpoint & 4K Joint Bilateral
            if (FAILED(CreateTex2D(nvofOutW, nvofOutH, DXGI_FORMAT_R8_UNORM,
                                   D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                                   slots[s].lumaTex[0], &slots[s].lumaSrv[0], &slots[s].lumaUav[0])) ||
                FAILED(CreateTex2D(nvofOutW, nvofOutH, DXGI_FORMAT_R16G16_FLOAT,
                                   D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                                   slots[s].uvTex[0], &slots[s].uvSrv[0], &slots[s].uvUav[0]))) {
                ReleaseNvOF(); return false;
            }
        }
        if (FAILED(CreateTex2D(nvofOutW, nvofOutH, DXGI_FORMAT_R16G16_SINT,
                               D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                               nvofFwdTex, &nvofFwdSrv, nullptr)) ||
            FAILED(CreateTex2D(nvofOutW, nvofOutH, DXGI_FORMAT_R16G16_SINT,
                               D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                               nvofBwdTex, &nvofBwdSrv, nullptr))) {
            ReleaseNvOF(); return false;
        }
        if (nvofApi.nvOFRegisterResourceD3D11(nvofHandle, nvofFwdTex.Get(), &nvofFwdBuf) != NV_OF_SUCCESS ||
            nvofApi.nvOFRegisterResourceD3D11(nvofHandle, nvofBwdTex.Get(), &nvofBwdBuf) != NV_OF_SUCCESS) {
            ReleaseNvOF(); return false;
        }
        if (wantCost) {
            if (FAILED(CreateTex2D(nvofOutW, nvofOutH, DXGI_FORMAT_R8_UINT,
                                   D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                                   nvofFwdCostTex, &nvofFwdCostSrv, nullptr)) ||
                FAILED(CreateTex2D(nvofOutW, nvofOutH, DXGI_FORMAT_R8_UINT,
                                   D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                                   nvofBwdCostTex, &nvofBwdCostSrv, nullptr)) ||
                nvofApi.nvOFRegisterResourceD3D11(nvofHandle, nvofFwdCostTex.Get(), &nvofFwdCostBuf) != NV_OF_SUCCESS ||
                nvofApi.nvOFRegisterResourceD3D11(nvofHandle, nvofBwdCostTex.Get(), &nvofBwdCostBuf) != NV_OF_SUCCESS) {
                ReleaseNvOF(); return false;
            }
        }

        pyrW[0] = nvofOutW;
        pyrH[0] = nvofOutH;
        for (int b = 0; b < 2; ++b) {
            if (FAILED(CreateTex2D(nvofOutW, nvofOutH, DXGI_FORMAT_R16G16B16A16_FLOAT,
                                   D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                                   midTex[b], &midSrv[b], &midUav[b]))) {
                ReleaseNvOF(); return false;
            }
        }
        nvofHasCost = wantCost;
        return true;
    }

    HRESULT InitD3D11FlowResources() {
        if (d3d11FlowReady) return S_OK;
        activePyrLevels = (quality == 0) ? 4 : kPyrLevels;
        int maxFlowW = (quality == 0) ? 512 : (quality == 1 ? 864 : 1280);
        int maxFlowH = (quality == 0) ? 288 : (quality == 1 ? 486 : 720);
        double scale = std::min(1.0, std::min(
            static_cast<double>(maxFlowW) / std::max(1, srcVi.width),
            static_cast<double>(maxFlowH) / std::max(1, srcVi.height)));
        pyrW[0] = std::max(32, static_cast<int>(std::lround(srcVi.width * scale)));
        pyrH[0] = std::max(32, static_cast<int>(std::lround(srcVi.height * scale)));
        for (int lv = 1; lv < activePyrLevels; ++lv) {
            pyrW[lv] = std::max(16, (pyrW[lv - 1] + 1) / 2);
            pyrH[lv] = std::max(16, (pyrH[lv - 1] + 1) / 2);
        }

        HRESULT hr = S_OK;
        for (int s = 0; s < kSlotCount; ++s) {
            for (int lv = 0; lv < activePyrLevels; ++lv) {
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
        for (int lv = 0; lv < activePyrLevels; ++lv) {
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
        d3d11FlowReady = true;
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

        if (useNvof) {
            // 1. Prepare 8-bit R8_UNORM luma input for NVIDIA hardware OFA
            FlowParamsCB cb{};
            cb.dstW = static_cast<uint32_t>(nvofW);
            cb.dstH = static_cast<uint32_t>(nvofH);
            cb.invDstW = 1.0f / cb.dstW;
            cb.invDstH = 1.0f / cb.dstH;
            cb.valueScale = valueScale;
            cb.hasChroma = 0;
            UpdateCB(cb);
            ID3D11ShaderResourceView* inSrv[1] = { sl.planeSrv[0].Get() };
            ID3D11UnorderedAccessView* inUav[1] = { nvofInUav[victim].Get() };
            ctx->CSSetShader(csNvPrep.Get(), nullptr, 0);
            ctx->CSSetShaderResources(0, 1, inSrv);
            ctx->CSSetUnorderedAccessViews(0, 1, inUav, nullptr);
            ctx->Dispatch(DivUp(nvofW, 16), DivUp(nvofH, 16), 1);
            UnbindCS();

            // 2. Downsample source Y, U, V -> lightweight R8_UNORM luma + R8G8_UNORM chroma guides at flow-grid size
            cb.dstW = static_cast<uint32_t>(nvofOutW);
            cb.dstH = static_cast<uint32_t>(nvofOutH);
            cb.invDstW = 1.0f / cb.dstW;
            cb.invDstH = 1.0f / cb.dstH;
            cb.valueScale = valueScale;
            cb.hasChroma = (numPlanes >= 3) ? 1 : 0;
            UpdateCB(cb);
            ID3D11ShaderResourceView* gSrv[3] = {
                sl.planeSrv[0].Get(),
                (numPlanes >= 3) ? sl.planeSrv[1].Get() : nullptr,
                (numPlanes >= 3) ? sl.planeSrv[2].Get() : nullptr
            };
            ID3D11UnorderedAccessView* gUav[2] = { sl.lumaUav[0].Get(), sl.uvUav[0].Get() };
            ctx->CSSetShader(csNvPrep.Get(), nullptr, 0);
            ctx->CSSetShaderResources(0, 3, gSrv);
            ctx->CSSetUnorderedAccessViews(0, 2, gUav, nullptr);
            ctx->Dispatch(DivUp(nvofOutW, 16), DivUp(nvofOutH, 16), 1);
            UnbindCS();
        } else {
            BuildD3D11SlotPyramid(sl);
        }

        sl.srcIndex = srcIndex;
        sl.fingerprint = fp;
        sl.generation = nextGen++;
        return victim;
    }

    void BuildD3D11SlotPyramid(FrameSlot& sl) {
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

        // Downsample levels 1..activePyrLevels-1 (both Luma + UV in one dispatch!)
        ctx->CSSetShader(csDown.Get(), nullptr, 0);
        for (int lv = 1; lv < activePyrLevels; ++lv) {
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

        // Build 4-channel (L, Gx, Gy, HP) feature maps at every active level
        ctx->CSSetShader(csFeat.Get(), nullptr, 0);
        for (int lv = 0; lv < activePyrLevels; ++lv) {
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
    }

    int ComputeDirectionalFlow(const FrameSlot& slotA, const FrameSlot& slotB, FlowLevel* flowPyr) {
        FlowParamsCB cb{};
        cb.valueScale = valueScale;
        cb.maxValNorm = maxValNorm;

        int prevBuf = 0;
        for (int lv = activePyrLevels - 1; lv >= 0; --lv) {
            bool coarsest = (lv == activePyrLevels - 1);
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

            // 2. Color+Luma Edge-preserving 3x3 Median + Joint Bilateral Smooth
            int curBuf = 0;
            int smoothPasses = (quality >= 2 && lv <= 2) ? 2 : ((quality == 1 && lv == 0) ? 2 : 1);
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

            // 3. Sub-pixel 3x3 Lucas-Kanade refinement (auto: lv 0; quality: lv 0 & 1)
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
                if (quality >= 2 || lv == 0) {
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

        if (useNvof) {
            // 1. Lightweight scene-cut + duplicate-frame metric on guide luma (1 threadgroup, 0 CPU sync)
            ID3D11ShaderResourceView* scSrvs[2] = { s0.lumaSrv[0].Get(), s1.lumaSrv[0].Get() };
            ID3D11UnorderedAccessView* scUav[1] = { sceneUav.Get() };
            ctx->CSSetShader(csNvScene.Get(), nullptr, 0);
            ctx->CSSetShaderResources(0, 2, scSrvs);
            ctx->CSSetUnorderedAccessViews(0, 1, scUav, nullptr);
            ctx->Dispatch(1, 1, 1);
            UnbindCS();

            // 2. Run dedicated NVIDIA hardware Optical Flow Accelerator (bidirectional, temporally independent to avoid pulldown/cut smears)
            NV_OF_EXECUTE_INPUT_PARAMS inP{};
            inP.inputFrame = nvofInBuf[idx0];
            inP.referenceFrame = nvofInBuf[idx1];
            inP.disableTemporalHints = NV_OF_TRUE;

            NV_OF_EXECUTE_OUTPUT_PARAMS outP{};
            outP.outputBuffer = nvofFwdBuf;
            outP.bwdOutputBuffer = nvofBwdBuf;
            if (nvofHasCost) {
                outP.outputCostBuffer = nvofFwdCostBuf;
                outP.bwdOutputCostBuffer = nvofBwdCostBuf;
            }

            if (nvofApi.nvOFExecute(nvofHandle, &inP, &outP) == NV_OF_SUCCESS) {
                lastNvofSrc0 = s0.srcIndex;
                cachedFlowGen0 = s0.generation;
                cachedFlowGen1 = s1.generation;
                return;
            }

            // Runtime NVOF failure -> tear down NVOF cleanly and fall back to D3D11 HLSL flow without breaking playback!
            ReleaseNvOF();
            if (SUCCEEDED(InitD3D11FlowResources())) {
                ReportActiveBackend(1);
                BuildD3D11SlotPyramid(slots[idx0]);
                BuildD3D11SlotPyramid(slots[idx1]);
            } else {
                ReportActiveBackend(0);
                return;
            }
        }

        // Scene-cut + duplicate-frame metric on coarsest level (zero CPU sync!)
        int coarsest = activePyrLevels - 1;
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

    bool SynthesizeFrame(int idx0, int idx1, float fracT, float splitX, int32_t splitFlip, VSFrame* dst, const VSAPI* vsapi) {
        const FrameSlot& s0 = slots[idx0];
        const FrameSlot& s1 = slots[idx1];

        // 1. Compute midpoint flow + FB consistency & trust at level 0 -> midTex[0] (and optional smooth -> midTex[1])
        int finalMidBuf = 0;
        {
            FlowParamsCB cb{};
            cb.srcW = static_cast<uint32_t>(useNvof ? nvofW : pyrW[0]);
            cb.srcH = static_cast<uint32_t>(useNvof ? nvofH : pyrH[0]);
            cb.dstW = static_cast<uint32_t>(pyrW[0]);
            cb.dstH = static_cast<uint32_t>(pyrH[0]);
            cb.invSrcW = 1.0f / cb.srcW;
            cb.invSrcH = 1.0f / cb.srcH;
            cb.invDstW = 1.0f / cb.dstW;
            cb.invDstH = 1.0f / cb.dstH;
            cb.fracT = fracT;
            cb.qualityLevel = quality;
            cb.hasChroma = (numPlanes >= 3) ? 1 : 0;
            UpdateCB(cb);

            if (useNvof) {
                ID3D11ShaderResourceView* nvSrvs[6] = {
                    nvofFwdSrv.Get(),
                    nvofBwdSrv.Get(),
                    (numPlanes >= 3) ? s0.uvSrv[0].Get() : nullptr,
                    (numPlanes >= 3) ? s1.uvSrv[0].Get() : nullptr,
                    s0.lumaSrv[0].Get(),
                    s1.lumaSrv[0].Get()
                };
                ID3D11UnorderedAccessView* uav[1] = { midUav[0].Get() };
                ctx->CSSetShader(csNvMid.Get(), nullptr, 0);
                ctx->CSSetShaderResources(0, 6, nvSrvs);
                ctx->CSSetUnorderedAccessViews(0, 1, uav, nullptr);
                ctx->Dispatch(DivUp(pyrW[0], 16), DivUp(pyrH[0], 16), 1);
                UnbindCS();
            } else {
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
            }

            // 1b. Edge-preserving smooth midpoint flow -> midTex[1] (skipped in fast mode to maximize throughput!)
            if (quality >= 1) {
                ID3D11ShaderResourceView* smSrvs[3] = {
                    useNvof ? s0.lumaSrv[0].Get() : s0.featSrv[0].Get(),
                    useNvof ? s1.lumaSrv[0].Get() : s1.featSrv[0].Get(),
                    midSrv[0].Get()
                };
                ID3D11UnorderedAccessView* smUav[1] = { midUav[1].Get() };
                ctx->CSSetShader(csMidSmooth.Get(), nullptr, 0);
                ctx->CSSetShaderResources(0, 3, smSrvs);
                ctx->CSSetUnorderedAccessViews(0, 1, smUav, nullptr);
                ctx->Dispatch(DivUp(pyrW[0], 16), DivUp(pyrH[0], 16), 1);
                UnbindCS();
                finalMidBuf = 1;
            }
        }

        // 2. Warp Y, U, V planes cleanly (fast: bilinear; auto: Joint Bilateral + bilinear; quality: Joint Bilateral + Catmull-Rom)
        ctx->CSSetShader(csWarp.Get(), nullptr, 0);
        for (int p = 0; p < numPlanes; ++p) {
            FlowParamsCB cb{};
            cb.srcW = (p == 0) ? 1u : 0u; // flag: 1 = luma plane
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
            cb.splitX = splitX;
            cb.splitFlip = splitFlip;
            UpdateCB(cb);

            ID3D11ShaderResourceView* srvs[6] = {
                s0.planeSrv[p].Get(),
                s1.planeSrv[p].Get(),
                midSrv[finalMidBuf].Get(),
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

        float splitX = -1.0f;
        int32_t splitFlip = 0;
        d->ReadSplitState(splitX, splitFlip);
        if (splitX >= 0.0f &&
            ((splitFlip == 0 && splitX >= 0.9999f) || (splitFlip != 0 && splitX <= 0.0001f))) {
            VSFrame* out = vsapi->copyFrame(src0, core);
            vsapi->freeFrame(src0);
            vsapi->freeFrame(src1);
            if (out) SetFrameDuration(out, d->dstVi.fpsNum, d->dstVi.fpsDen, vsapi);
            return out;
        }

        VSFrame* dst = vsapi->newVideoFrame(&d->dstVi.format, d->dstVi.width, d->dstVi.height, src0, core);
        bool ok = false;
        if (dst) {
            std::lock_guard<std::mutex> lock(d->gpuMutex);
            int slot0 = d->EnsureSlotUploaded(f0, src0, vsapi, -1);
            int slot1 = d->EnsureSlotUploaded(f1, src1, vsapi, slot0);
            d->EnsureFlowComputed(slot0, slot1);
            ok = d->SynthesizeFrame(slot0, slot1, static_cast<float>(frac), splitX, splitFlip, dst, vsapi);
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

    double splitXArg = vsapi->mapGetFloat(in, "split_x", 0, &err);
    float staticSplitX = err ? -1.0f : static_cast<float>(splitXArg);

    std::wstring shmName;
    const char* shmArg = vsapi->mapGetData(in, "shm_name", 0, &err);
    if (!err && shmArg) {
        int shmLen = vsapi->mapGetDataSize(in, "shm_name", 0, &err);
        if (!err && shmLen > 0) shmName = Utf8ToWide(shmArg, shmLen);
    }
    if (shmName.empty()) {
        wchar_t envBuf[256]{};
        DWORD envLen = GetEnvironmentVariableW(L"DOLLVIEW_GPUFLOW_SHM", envBuf, static_cast<DWORD>(std::size(envBuf)));
        if (envLen > 0 && envLen < std::size(envBuf)) {
            shmName.assign(envBuf, envLen);
        }
    }

    int requestedBackend = 0; // 0=auto, 1=nvof, 2=d3d11
    const char* backendArg = vsapi->mapGetData(in, "backend", 0, &err);
    if (!err && backendArg) {
        int bLen = vsapi->mapGetDataSize(in, "backend", 0, &err);
        if (!err && bLen > 0) {
            std::string b(backendArg, static_cast<size_t>(bLen));
            if (b == "d3d11") requestedBackend = 2;
            else if (b == "nvof") requestedBackend = 1;
        }
    }

    auto data = std::make_unique<GpuFlowData>();
    data->requestedBackend = requestedBackend;
    data->staticSplitX = staticSplitX;
    data->OpenSplitShm(shmName);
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
    UINT vendorId = 0;
    HRESULT hr = CreateBestHardwareDevice(dev, ctx, adapter, &vendorId);
    if (SUCCEEDED(hr)) {
        bool nvof = ProbeNvOFHardware(dev.Get(), ctx.Get(), vendorId);
        const char* backend = nvof ? "nvof" : "d3d11";
        vsapi->mapSetData(out, "adapter", adapter.c_str(), static_cast<int>(adapter.size()), dtUtf8, maReplace);
        vsapi->mapSetData(out, "backend", backend, static_cast<int>(std::strlen(backend)), dtUtf8, maReplace);
        vsapi->mapSetInt(out, "nvof", nvof ? 1 : 0, maReplace);
        vsapi->mapSetInt(out, "available", 1, maReplace);
    } else {
        vsapi->mapSetData(out, "adapter", "", 0, dtUtf8, maReplace);
        vsapi->mapSetData(out, "backend", "none", 4, dtUtf8, maReplace);
        vsapi->mapSetInt(out, "nvof", 0, maReplace);
        vsapi->mapSetInt(out, "available", 0, maReplace);
    }
}

} // namespace

VS_EXTERNAL_API(void) VapourSynthPluginInit2(VSPlugin* plugin, const VSPLUGINAPI* vspapi) {
    vspapi->configPlugin(
        "com.dollview.gpuflow",
        "gpuflow",
        "DollView Hybrid NVIDIA NVOF + Direct3D 11 Optical Flow Interpolation",
        VS_MAKE_VERSION(1, 0),
        VAPOURSYNTH_API_VERSION,
        0,
        plugin);
    vspapi->registerFunction(
        "Interpolate",
        "clip:vnode;fpsnum:int;fpsden:int:opt;quality:int:opt;scene_thresh:float:opt;split_x:float:opt;shm_name:data:opt;backend:data:opt;",
        "clip:vnode;",
        GpuFlowCreate,
        nullptr,
        plugin);
    vspapi->registerFunction(
        "Info",
        "",
        "adapter:data;backend:data;nvof:int;available:int;",
        GpuFlowInfo,
        nullptr,
        plugin);
}

extern "C" int __stdcall DollView_ProbeGpuBackend() {
    ComPtr<ID3D11Device> dev;
    ComPtr<ID3D11DeviceContext> ctx;
    std::string adapter;
    UINT vendorId = 0;
    if (FAILED(CreateBestHardwareDevice(dev, ctx, adapter, &vendorId))) return 0;
    return ProbeNvOFHardware(dev.Get(), ctx.Get(), vendorId) ? 2 : 1;
}

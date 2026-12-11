#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d12.h>
#include <wrl/client.h>
#include <filesystem>
#include <fstream>
#include <map>
#include <mutex>
#include <vector>

using Microsoft::WRL::ComPtr;
using Bytes = std::vector<unsigned char>;
namespace fs = std::filesystem;
namespace {
struct Target {
    fs::path directory;
    Bytes ps, vs, replacement;
    explicit operator bool() const { return !ps.empty() && !vs.empty() && !replacement.empty(); }
};

Bytes Read(const fs::path& file) {
    std::error_code error;
    const auto size = fs::file_size(file, error);
    if (error || size < 32 || size > 4 * 1024 * 1024) return {};
    Bytes data(static_cast<size_t>(size));
    std::ifstream input(file, std::ios::binary);
    if (!input.read(reinterpret_cast<char*>(data.data()), data.size()) || memcmp(data.data(), "DXBC", 4)) return {};
    return data;
}

const Target& Config() {
    static const Target config = [] {
        wchar_t path[32768]{};
        if (!GetModuleFileNameW(nullptr, path, 32768)) return Target{};
        if (_wcsicmp(fs::path(path).filename().c_str(), L"WinPixEngineHost.exe")) return Target{};
        const fs::path host = fs::path(path).parent_path();
        HMODULE self;
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            reinterpret_cast<LPCWSTR>(&Config), &self) || !GetModuleFileNameW(self, path, 32768) ||
            _wcsicmp(host.c_str(), fs::path(path).parent_path().c_str())) return Target{};
        const DWORD count = GetEnvironmentVariableW(L"PIX_FRAME_WORKBENCH_SHADER_REPLAY", path, 32768);
        if (!count || count >= 32768) return Target{};
        const fs::path directory(path);
        if (!directory.is_absolute()) return Target{};
        return Target{ directory, Read(directory / L"original.ps"), Read(directory / L"original.vs"), Read(directory / L"candidate.ps") };
    }();
    return config;
}

void Log(const char* kind, HRESULT hr = S_OK) {
    static std::mutex guard;
    if (!Config()) return;
    std::lock_guard lock(guard);
    std::ofstream file(Config().directory / L"shader-replay.log", std::ios::app);
    if (file) file << GetCurrentProcessId() << '\t' << kind << '\t' << std::hex << hr << '\n';
}

std::mutex hooksLock;
std::map<void**, void*> hooks;
void** Slot(void* object, size_t index) { return &(*reinterpret_cast<void***>(object))[index]; }

void Hook(void* object, size_t index, void* replacement) {
    std::lock_guard lock(hooksLock);
    void** slot = Slot(object, index);
    if (hooks.count(slot)) return;
    DWORD oldProtection;
    if (!VirtualProtect(slot, sizeof(*slot), PAGE_READWRITE, &oldProtection)) return;
    hooks.emplace(slot, *slot);
    InterlockedExchangePointer(slot, replacement);
    DWORD unused;
    VirtualProtect(slot, sizeof(*slot), oldProtection, &unused);
}

template<class Function>
Function Original(void* object, size_t index) {
    std::lock_guard lock(hooksLock);
    auto found = hooks.find(Slot(object, index));
    return found != hooks.end() ? reinterpret_cast<Function>(found->second) : nullptr;
}

HMODULE SystemRuntime() {
    static HMODULE module = LoadLibraryExW(L"d3d12.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    return module;
}

template<class Function>
Function Forward(const char* name) { return reinterpret_cast<Function>(GetProcAddress(SystemRuntime(), name)); }

bool Equal(D3D12_SHADER_BYTECODE code, const Bytes& expected) {
    if (!code.pShaderBytecode || code.BytecodeLength != expected.size()) return false;
    Bytes actual(code.BytecodeLength);
    return ReadProcessMemory(GetCurrentProcess(), code.pShaderBytecode, actual.data(), actual.size(), nullptr) && actual == expected;
}

// D3D12 pipeline stream entries are tagged, pointer-aligned SDK structures.
#pragma warning(push)
#pragma warning(disable: 4324)
template<class T>
struct alignas(void*) StreamField { D3D12_PIPELINE_STATE_SUBOBJECT_TYPE type; T value; };
#pragma warning(pop)

size_t FieldSize(D3D12_PIPELINE_STATE_SUBOBJECT_TYPE type) {
    switch (type) {
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_VS:
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_PS:
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_DS:
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_HS:
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_GS:
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_CS:
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_AS:
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_MS: return sizeof(StreamField<D3D12_SHADER_BYTECODE>);
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_ROOT_SIGNATURE: return sizeof(StreamField<ID3D12RootSignature*>);
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_STREAM_OUTPUT: return sizeof(StreamField<D3D12_STREAM_OUTPUT_DESC>);
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_BLEND: return sizeof(StreamField<D3D12_BLEND_DESC>);
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_SAMPLE_MASK:
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_NODE_MASK:
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_FLAGS:
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_IB_STRIP_CUT_VALUE:
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_PRIMITIVE_TOPOLOGY:
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_DEPTH_STENCIL_FORMAT: return sizeof(StreamField<UINT>);
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_RASTERIZER: return sizeof(StreamField<D3D12_RASTERIZER_DESC>);
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_RASTERIZER1: return sizeof(StreamField<D3D12_RASTERIZER_DESC1>);
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_RASTERIZER2: return sizeof(StreamField<D3D12_RASTERIZER_DESC2>);
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_DEPTH_STENCIL: return sizeof(StreamField<D3D12_DEPTH_STENCIL_DESC>);
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_DEPTH_STENCIL1: return sizeof(StreamField<D3D12_DEPTH_STENCIL_DESC1>);
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_DEPTH_STENCIL2: return sizeof(StreamField<D3D12_DEPTH_STENCIL_DESC2>);
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_INPUT_LAYOUT: return sizeof(StreamField<D3D12_INPUT_LAYOUT_DESC>);
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_RENDER_TARGET_FORMATS: return sizeof(StreamField<D3D12_RT_FORMAT_ARRAY>);
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_SAMPLE_DESC: return sizeof(StreamField<DXGI_SAMPLE_DESC>);
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_CACHED_PSO: return sizeof(StreamField<D3D12_CACHED_PIPELINE_STATE>);
    case D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_VIEW_INSTANCING: return sizeof(StreamField<D3D12_VIEW_INSTANCING_DESC>);
    default: return 0;
    }
}

HRESULT STDMETHODCALLTYPE Graphics(ID3D12Device* device, const D3D12_GRAPHICS_PIPELINE_STATE_DESC* description, REFIID riid, void** pipeline) {
    const auto native = Original<decltype(&Graphics)>(device, 10);
    if (!native) return E_UNEXPECTED;
    const auto& target = Config();
    if (!description || !Equal(description->PS, target.ps) || !Equal(description->VS, target.vs))
        return native(device, description, riid, pipeline);
    auto staged = *description;
    staged.PS = { target.replacement.data(), target.replacement.size() };
    staged.CachedPSO = {};
    const auto hr = native(device, &staged, riid, pipeline);
    Log("graphics-override", hr);
    return hr;
}

HRESULT STDMETHODCALLTYPE Stream(ID3D12Device2* device, const D3D12_PIPELINE_STATE_STREAM_DESC* description, REFIID riid, void** pipeline) {
    const auto native = Original<decltype(&Stream)>(device, 47);
    if (!native) return E_UNEXPECTED;
    if (!description || !description->pPipelineStateSubobjectStream || description->SizeInBytes > 8192)
        return native(device, description, riid, pipeline);
    const auto& target = Config();
    const auto data = static_cast<const unsigned char*>(description->pPipelineStateSubobjectStream);
    using ShaderField = StreamField<D3D12_SHADER_BYTECODE>;
    const ShaderField* ps = nullptr;
    const ShaderField* vs = nullptr;
    const StreamField<D3D12_CACHED_PIPELINE_STATE>* cache = nullptr;
    unsigned seen = 0;
    for (size_t offset = 0; offset < description->SizeInBytes;) {
        if (description->SizeInBytes - offset < sizeof(D3D12_PIPELINE_STATE_SUBOBJECT_TYPE))
            return native(device, description, riid, pipeline);
        D3D12_PIPELINE_STATE_SUBOBJECT_TYPE type;
        memcpy(&type, data + offset, sizeof(type));
        const size_t size = FieldSize(type);
        if (!size || size > description->SizeInBytes - offset || (seen & (1U << type)))
            return native(device, description, riid, pipeline);
        seen |= 1U << type;
        if (type == D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_PS) ps = reinterpret_cast<const ShaderField*>(data + offset);
        if (type == D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_VS) vs = reinterpret_cast<const ShaderField*>(data + offset);
        if (type == D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_CACHED_PSO)
            cache = reinterpret_cast<const StreamField<D3D12_CACHED_PIPELINE_STATE>*>(data + offset);
        offset += size;
    }
    if (!ps || !vs || !Equal(ps->value, target.ps) || !Equal(vs->value, target.vs))
        return native(device, description, riid, pipeline);
    Bytes staged(data, data + description->SizeInBytes);
    D3D12_SHADER_BYTECODE replacement{ target.replacement.data(), target.replacement.size() };
    memcpy(staged.data() + (reinterpret_cast<const unsigned char*>(&ps->value) - data), &replacement, sizeof(replacement));
    if (cache) {
        const D3D12_CACHED_PIPELINE_STATE empty{};
        memcpy(staged.data() + (reinterpret_cast<const unsigned char*>(&cache->value) - data), &empty, sizeof(empty));
    }
    D3D12_PIPELINE_STATE_STREAM_DESC changed{ staged.size(), staged.data() };
    const auto hr = native(device, &changed, riid, pipeline);
    Log("stream-override", hr);
    return hr;
}

void HookDevice(IUnknown* result) {
    if (!Config() || !result) return;
    ComPtr<ID3D12Device> device;
    if (SUCCEEDED(result->QueryInterface(IID_PPV_ARGS(&device)))) Hook(device.Get(), 10, reinterpret_cast<void*>(&Graphics));
    ComPtr<ID3D12Device2> device2;
    if (SUCCEEDED(result->QueryInterface(IID_PPV_ARGS(&device2)))) Hook(device2.Get(), 47, reinterpret_cast<void*>(&Stream));
    Log("device");
}

HRESULT STDMETHODCALLTYPE FactoryDevice(ID3D12DeviceFactory* factory, IUnknown* adapter, D3D_FEATURE_LEVEL level, REFIID riid, void** device) {
    const auto native = Original<decltype(&FactoryDevice)>(factory, 9);
    if (!native) return E_UNEXPECTED;
    const auto hr = native(factory, adapter, level, riid, device);
    if (SUCCEEDED(hr) && device) HookDevice(static_cast<IUnknown*>(*device));
    return hr;
}

void HookFactory(IUnknown* result) {
    if (!Config() || !result) return;
    ComPtr<ID3D12DeviceFactory> factory;
    if (SUCCEEDED(result->QueryInterface(IID_PPV_ARGS(&factory)))) Hook(factory.Get(), 9, reinterpret_cast<void*>(&FactoryDevice));
}

HRESULT STDMETHODCALLTYPE ConfigurationFactory(ID3D12SDKConfiguration1* sdk, UINT version, LPCSTR path, REFIID riid, void** factory) {
    const auto native = Original<decltype(&ConfigurationFactory)>(sdk, 4);
    if (!native) return E_UNEXPECTED;
    const auto hr = native(sdk, version, path, riid, factory);
    if (SUCCEEDED(hr) && factory) HookFactory(static_cast<IUnknown*>(*factory));
    return hr;
}
}

extern "C" HRESULT WINAPI PxCreateDevice(IUnknown* adapter, D3D_FEATURE_LEVEL level, REFIID riid, void** device) {
    const auto native = Forward<decltype(&PxCreateDevice)>("D3D12CreateDevice");
    if (!native) return E_NOTIMPL;
    const auto hr = native(adapter, level, riid, device);
    if (SUCCEEDED(hr) && device) HookDevice(static_cast<IUnknown*>(*device));
    return hr;
}

extern "C" HRESULT WINAPI PxGetInterface(REFCLSID clsid, REFIID riid, void** result) {
    const auto native = Forward<decltype(&PxGetInterface)>("D3D12GetInterface");
    if (!native) return E_NOTIMPL;
    const auto hr = native(clsid, riid, result);
    if (Config() && SUCCEEDED(hr) && result && *result) {
        auto object = static_cast<IUnknown*>(*result);
        HookFactory(object);
        ComPtr<ID3D12SDKConfiguration1> sdk;
        if (SUCCEEDED(object->QueryInterface(IID_PPV_ARGS(&sdk)))) Hook(sdk.Get(), 4, reinterpret_cast<void*>(&ConfigurationFactory));
        Log("interface");
    }
    return hr;
}

extern "C" HRESULT WINAPI PxGetDebugInterface(REFIID riid, void** result) {
    const auto native = Forward<decltype(&PxGetDebugInterface)>("D3D12GetDebugInterface");
    return native ? native(riid, result) : E_NOTIMPL;
}

extern "C" HRESULT WINAPI PxDeserialize(LPCVOID blob, SIZE_T length, REFIID riid, void** result) {
    const auto native = Forward<decltype(&PxDeserialize)>("D3D12CreateVersionedRootSignatureDeserializer");
    return native ? native(blob, length, riid, result) : E_NOTIMPL;
}

extern "C" HRESULT WINAPI PxSerialize(const D3D12_VERSIONED_ROOT_SIGNATURE_DESC* signature, ID3DBlob** result, ID3DBlob** errors) {
    const auto native = Forward<decltype(&PxSerialize)>("D3D12SerializeVersionedRootSignature");
    return native ? native(signature, result, errors) : E_NOTIMPL;
}

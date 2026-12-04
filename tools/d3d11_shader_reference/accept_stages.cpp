// Diagnostic only: asks D3D11 to create stages from the CLI's exact DXBC
// bytes. Successful creation does not prove that the program draws correctly.
#define WIN32_LEAN_AND_MEAN
#include <d3d11.h>
#include <d3d11shader.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <array>
#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string>
#include <string_view>
#include <vector>

using Microsoft::WRL::ComPtr;

static void check(HRESULT result, const char* operation)
{
    if (FAILED(result)) {
        std::cerr << operation << " failed: HRESULT 0x" << std::hex << static_cast<unsigned long>(result) << '\n';
        throw std::runtime_error("D3D11 rejected the request");
    }
}

static std::vector<char> load_bytes(const std::filesystem::path& path, std::streamoff minSize, std::streamoff maxSize)
{
    std::ifstream file(path, std::ios::binary | std::ios::ate);
    const auto size = file.tellg();
    if (size < minSize || size > maxSize)
        throw std::runtime_error("Missing input or input size outside bounds: " + path.filename().string());
    std::vector<char> bytes(static_cast<size_t>(size));
    file.seekg(0);
    if (!file.read(bytes.data(), static_cast<std::streamsize>(bytes.size())))
        throw std::runtime_error("Input could not be read");
    return bytes;
}

static std::vector<char> load(const std::filesystem::path& path)
{
    auto bytes = load_bytes(path, 32, 4 * 1024 * 1024);
    if (std::string_view(bytes.data(), 4) != "DXBC") throw std::runtime_error("Input is not a DXBC container");
    return bytes;
}

// Fixed interleaved layout for the 1432 reference draw, not a general DXBC
// input-layout guess. Use signature reflection to reject incompatible inputs.
struct ParticleVertex {
    float position[3], color[4], uv0[4], uv1[4], uv4[4], weights[4];
    std::uint32_t indices[4];
};
static_assert(sizeof(ParticleVertex) == 108);

static ComPtr<ID3D11InputLayout> check_particle_layout(ID3D11Device* device, const std::vector<char>& vertex)
{
    struct Field { D3D11_INPUT_ELEMENT_DESC element; D3D_REGISTER_COMPONENT_TYPE type; BYTE mask; };
    constexpr std::array<Field, 7> fields{{
        {{"POSITION", 0, DXGI_FORMAT_R32G32B32_FLOAT, 0, offsetof(ParticleVertex, position), D3D11_INPUT_PER_VERTEX_DATA, 0}, D3D_REGISTER_COMPONENT_FLOAT32, 7},
        {{"COLOR", 0, DXGI_FORMAT_R32G32B32A32_FLOAT, 0, offsetof(ParticleVertex, color), D3D11_INPUT_PER_VERTEX_DATA, 0}, D3D_REGISTER_COMPONENT_FLOAT32, 15},
        {{"TEXCOORD", 0, DXGI_FORMAT_R32G32B32A32_FLOAT, 0, offsetof(ParticleVertex, uv0), D3D11_INPUT_PER_VERTEX_DATA, 0}, D3D_REGISTER_COMPONENT_FLOAT32, 15},
        {{"TEXCOORD", 1, DXGI_FORMAT_R32G32B32A32_FLOAT, 0, offsetof(ParticleVertex, uv1), D3D11_INPUT_PER_VERTEX_DATA, 0}, D3D_REGISTER_COMPONENT_FLOAT32, 15},
        {{"TEXCOORD", 4, DXGI_FORMAT_R32G32B32A32_FLOAT, 0, offsetof(ParticleVertex, uv4), D3D11_INPUT_PER_VERTEX_DATA, 0}, D3D_REGISTER_COMPONENT_FLOAT32, 15},
        {{"BLENDWEIGHTS", 0, DXGI_FORMAT_R32G32B32A32_FLOAT, 0, offsetof(ParticleVertex, weights), D3D11_INPUT_PER_VERTEX_DATA, 0}, D3D_REGISTER_COMPONENT_FLOAT32, 15},
        {{"BLENDINDICES", 0, DXGI_FORMAT_R32G32B32A32_UINT, 0, offsetof(ParticleVertex, indices), D3D11_INPUT_PER_VERTEX_DATA, 0}, D3D_REGISTER_COMPONENT_UINT32, 15},
    }};
    ComPtr<ID3D11ShaderReflection> reflection;
    check(D3DReflect(vertex.data(), vertex.size(), IID_ID3D11ShaderReflection,
        reinterpret_cast<void**>(reflection.GetAddressOf())), "D3DReflect (vertex)");
    D3D11_SHADER_DESC shader{};
    check(reflection->GetDesc(&shader), "GetDesc (vertex)");
    if (shader.InputParameters != fields.size()) throw std::runtime_error("Unexpected particle signature input count");
    std::array<D3D11_INPUT_ELEMENT_DESC, fields.size()> layout{};
    for (UINT i = 0; i < static_cast<UINT>(fields.size()); i++) {
        D3D11_SIGNATURE_PARAMETER_DESC input{};
        check(reflection->GetInputParameterDesc(i, &input), "GetInputParameterDesc");
        const auto& field = fields[i];
        if (std::string_view(input.SemanticName) != field.element.SemanticName || input.SemanticIndex != field.element.SemanticIndex ||
            input.SystemValueType != D3D_NAME_UNDEFINED || input.ComponentType != field.type || input.Mask != field.mask)
            throw std::runtime_error("Incompatible particle signature at input " + std::to_string(i));
        layout[i] = field.element;
    }
    ComPtr<ID3D11InputLayout> inputLayout;
    check(device->CreateInputLayout(layout.data(), static_cast<UINT>(layout.size()), vertex.data(), vertex.size(),
        inputLayout.GetAddressOf()), "CreateInputLayout (particle)");
    std::cout << "Accepted particle input layout: " << layout.size() << " elements, " << sizeof(ParticleVertex) << " bytes per vertex\n";
    return inputLayout;
}

#include "draw_white_fixture.h"

int wmain(int argc, wchar_t** argv)
{
    const bool hardware = argc > 1 && std::wstring_view(argv[argc - 1]) == L"--hardware";
    if (hardware) --argc;
    const bool layoutOnly = argc == 4 && std::wstring_view(argv[3]) == L"--particle-layout";
    const bool drawWhite = argc == 5 && std::wstring_view(argv[3]) == L"--draw-white-fixture";
    const bool drawIndexed = argc == 5 && std::wstring_view(argv[3]) == L"--draw-indexed-white-fixture";
    const bool textured = argc == 5 && std::wstring_view(argv[3]) == L"--draw-indexed-textured-fixture";
    if (!(argc == 3 || layoutOnly || drawWhite || drawIndexed || textured)) {
        std::cerr << "Usage: accept_stages <vertex.dxbc> <fragment.dxbc> [--particle-layout | --draw-white-fixture <directory> | --draw-indexed-white-fixture <directory> | --draw-indexed-textured-fixture <directory>] [--hardware]\n";
        return 2;
    }
    try {
        const auto vertex = load(argv[1]);
        const auto fragment = load(argv[2]);
        ComPtr<ID3D11Device> device;
        constexpr D3D_FEATURE_LEVEL requested = D3D_FEATURE_LEVEL_11_0;
        D3D_FEATURE_LEVEL actual{};
        check(D3D11CreateDevice(nullptr, hardware ? D3D_DRIVER_TYPE_HARDWARE : D3D_DRIVER_TYPE_WARP,
            nullptr, 0, &requested, 1, D3D11_SDK_VERSION, device.GetAddressOf(), &actual, nullptr),
            hardware ? "D3D11CreateDevice (hardware)" : "D3D11CreateDevice (WARP)");
        ComPtr<IDXGIDevice> dxgi;
        check(device.As(&dxgi), "QueryInterface (IDXGIDevice)");
        ComPtr<IDXGIAdapter> adapter;
        check(dxgi->GetAdapter(adapter.GetAddressOf()), "GetAdapter");
        DXGI_ADAPTER_DESC adapterDesc{};
        check(adapter->GetDesc(&adapterDesc), "GetDesc (adapter)");
        std::wcout << L"Adapter: " << adapterDesc.Description << std::endl;
        ComPtr<ID3D11VertexShader> vs;
        ComPtr<ID3D11PixelShader> ps;
        check(device->CreateVertexShader(vertex.data(), vertex.size(), nullptr, vs.GetAddressOf()), "CreateVertexShader");
        check(device->CreatePixelShader(fragment.data(), fragment.size(), nullptr, ps.GetAddressOf()), "CreatePixelShader");
        std::cout << "D3D11 " << (hardware ? "hardware" : "WARP") << " feature level 0x" << std::hex << static_cast<unsigned>(actual) << std::dec
                  << ": accepted " << vertex.size() << " vertex bytes and " << fragment.size()
                  << " fragment bytes (no draw)\n";
        if (layoutOnly || drawWhite || drawIndexed || textured) {
            auto layout = check_particle_layout(device.Get(), vertex);
            if (!layoutOnly) draw_white_fixture(device.Get(), layout.Get(), vs.Get(), ps.Get(), argv[4], drawIndexed || textured, textured);
        }
        return 0;
    }
    catch (const std::exception& error) {
        std::cerr << error.what() << '\n';
        return 1;
    }
}

// Independent D3D11 control for ComparisonSampler.shader. No game assets.
#define WIN32_LEAN_AND_MEAN
#include <d3d11.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <array>
#include <cstdint>
#include <iostream>
#include <stdexcept>

using Microsoft::WRL::ComPtr;

static void check(HRESULT result, const char* operation)
{
    if (FAILED(result)) {
        std::cerr << operation << ": HRESULT 0x" << std::hex << static_cast<unsigned long>(result) << '\n';
        throw std::runtime_error(operation);
    }
}

static constexpr char shader[] = R"(
Texture2D<float> depthTexture : register(t0);
SamplerComparisonState depthSampler : register(s2);
float4 vs(uint id : SV_VertexID) : SV_Position {
    return float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 0, 1);
}
float4 ps(float4 position : SV_Position) : SV_Target {
    if (position.x >= 3)
        return float4(depthTexture.SampleCmpLevelZero(depthSampler, float2(-.125,.5), .5),
                      depthTexture.SampleCmpLevelZero(depthSampler, float2(1.125,.5), .5), 0, 1);
    return float4(depthTexture.SampleCmpLevelZero(depthSampler, float2(.5,.5), .25),
                  depthTexture.SampleCmpLevelZero(depthSampler, float2(.5,.5), .75),
                  depthTexture.SampleCmpLevelZero(depthSampler, float2(.125,.5), 0),
                  depthTexture.SampleCmpLevelZero(depthSampler, float2(.875,.5), 1));
}
)";

int main()
{
    try {
        ComPtr<ID3D11Device> device;
        ComPtr<ID3D11DeviceContext> context;
        constexpr D3D_FEATURE_LEVEL level = D3D_FEATURE_LEVEL_11_0;
        check(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, 0, &level, 1,
            D3D11_SDK_VERSION, device.GetAddressOf(), nullptr, context.GetAddressOf()), "D3D11CreateDevice (WARP)");
        auto compile = [](const char* entry, const char* profile) {
            ComPtr<ID3DBlob> code, errors;
            HRESULT result = D3DCompile(shader, sizeof(shader) - 1, "comparison fixture", nullptr, nullptr,
                entry, profile, D3DCOMPILE_ENABLE_STRICTNESS, 0, code.GetAddressOf(), errors.GetAddressOf());
            if (FAILED(result) && errors) std::cerr << static_cast<const char*>(errors->GetBufferPointer());
            check(result, "D3DCompile");
            return code;
        };
        const auto vc = compile("vs", "vs_5_0"), pc = compile("ps", "ps_5_0");
        ComPtr<ID3D11VertexShader> vs;
        ComPtr<ID3D11PixelShader> ps;
        check(device->CreateVertexShader(vc->GetBufferPointer(), vc->GetBufferSize(), nullptr, vs.GetAddressOf()), "CreateVertexShader");
        check(device->CreatePixelShader(pc->GetBufferPointer(), pc->GetBufferSize(), nullptr, ps.GetAddressOf()), "CreatePixelShader");

        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = desc.Height = 4;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_R32_TYPELESS;
        desc.BindFlags = D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_SHADER_RESOURCE;
        ComPtr<ID3D11Texture2D> depth;
        check(device->CreateTexture2D(&desc, nullptr, depth.GetAddressOf()), "CreateTexture2D (depth)");
        D3D11_DEPTH_STENCIL_VIEW_DESC dsvDesc{};
        dsvDesc.Format = DXGI_FORMAT_D32_FLOAT;
        dsvDesc.ViewDimension = D3D11_DSV_DIMENSION_TEXTURE2D;
        ComPtr<ID3D11DepthStencilView> dsv;
        check(device->CreateDepthStencilView(depth.Get(), &dsvDesc, dsv.GetAddressOf()), "CreateDepthStencilView");
        context->ClearDepthStencilView(dsv.Get(), D3D11_CLEAR_DEPTH, .5f, 0);
        D3D11_SHADER_RESOURCE_VIEW_DESC srvDesc{};
        srvDesc.Format = DXGI_FORMAT_R32_FLOAT;
        srvDesc.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        srvDesc.Texture2D.MipLevels = 1;
        ComPtr<ID3D11ShaderResourceView> srv;
        check(device->CreateShaderResourceView(depth.Get(), &srvDesc, srv.GetAddressOf()), "CreateShaderResourceView");

        std::array<float, 16> splitDepth{};
        for (size_t i = 0; i < splitDepth.size(); ++i) splitDepth[i] = i % 4 < 2 ? 0.f : 1.f;
        const D3D11_SUBRESOURCE_DATA splitData{splitDepth.data(), 4 * sizeof(float), 0};
        ComPtr<ID3D11Texture2D> split;
        check(device->CreateTexture2D(&desc, &splitData, split.GetAddressOf()), "CreateTexture2D (split depth)");
        ComPtr<ID3D11ShaderResourceView> splitSrv;
        check(device->CreateShaderResourceView(split.Get(), &srvDesc, splitSrv.GetAddressOf()), "CreateShaderResourceView (split depth)");

        desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        desc.BindFlags = D3D11_BIND_RENDER_TARGET;
        ComPtr<ID3D11Texture2D> target, staging;
        ComPtr<ID3D11RenderTargetView> rtv;
        check(device->CreateTexture2D(&desc, nullptr, target.GetAddressOf()), "CreateTexture2D (color)");
        check(device->CreateRenderTargetView(target.Get(), nullptr, rtv.GetAddressOf()), "CreateRenderTargetView");
        desc.Usage = D3D11_USAGE_STAGING;
        desc.BindFlags = 0;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        check(device->CreateTexture2D(&desc, nullptr, staging.GetAddressOf()), "CreateTexture2D (staging)");
        D3D11_RASTERIZER_DESC raster{};
        raster.FillMode = D3D11_FILL_SOLID;
        raster.CullMode = D3D11_CULL_NONE;
        raster.DepthClipEnable = TRUE;
        ComPtr<ID3D11RasterizerState> rs;
        check(device->CreateRasterizerState(&raster, rs.GetAddressOf()), "CreateRasterizerState");
        const D3D11_VIEWPORT viewport{0, 0, 4, 4, 0, 1};
        context->RSSetState(rs.Get());
        context->RSSetViewports(1, &viewport);
        context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->VSSetShader(vs.Get(), nullptr, 0);
        context->PSSetShader(ps.Get(), nullptr, 0);
        struct Case { D3D11_COMPARISON_FUNC func; const char* name; bool split; std::uint32_t expected; bool repeat = false; };
        constexpr std::array<Case, 6> cases{{
            {D3D11_COMPARISON_GREATER_EQUAL, "GreaterEqual", false, 0xff00ff00},
            {D3D11_COMPARISON_LESS_EQUAL, "LessEqual", false, 0x00ff00ff},
            {D3D11_COMPARISON_GREATER, "Greater", true, 0x00008080},
            {D3D11_COMPARISON_GREATER, "Greater", true, 0x00008080, true},
            {D3D11_COMPARISON_GREATER_EQUAL, "GreaterEqual", true, 0xffff8080},
            {D3D11_COMPARISON_GREATER, "Greater", false, 0xff00ff00},
        }};
        for (const auto& test : cases) {
            D3D11_SAMPLER_DESC samplerDesc{};
            samplerDesc.Filter = D3D11_FILTER_COMPARISON_MIN_MAG_LINEAR_MIP_POINT;
            samplerDesc.AddressU = samplerDesc.AddressV = samplerDesc.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
            if (test.repeat) samplerDesc.AddressU = D3D11_TEXTURE_ADDRESS_WRAP;
            samplerDesc.ComparisonFunc = test.func;
            samplerDesc.MaxAnisotropy = 1;
            ComPtr<ID3D11SamplerState> sampler;
            check(device->CreateSamplerState(&samplerDesc, sampler.GetAddressOf()), "CreateSamplerState");
            context->PSSetSamplers(2, 1, sampler.GetAddressOf());
            context->PSSetShaderResources(0, 1, test.split ? splitSrv.GetAddressOf() : srv.GetAddressOf());
            constexpr float clear[]{0, 0, 1, 1};
            context->ClearRenderTargetView(rtv.Get(), clear);
            context->OMSetRenderTargets(1, rtv.GetAddressOf(), nullptr);
            context->Draw(3, 0);
            context->OMSetRenderTargets(0, nullptr, nullptr);
            context->CopyResource(staging.Get(), target.Get());
            D3D11_MAPPED_SUBRESOURCE mapped{};
            check(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped), "Map");
            const auto* pixel = static_cast<const unsigned char*>(mapped.pData) + 2 * mapped.RowPitch + 8;
            const std::uint32_t rgba = pixel[0] | (std::uint32_t(pixel[1]) << 8) |
                (std::uint32_t(pixel[2]) << 16) | (std::uint32_t(pixel[3]) << 24);
            const auto* edge = static_cast<const unsigned char*>(mapped.pData) + 2 * mapped.RowPitch + 12;
            const std::array<unsigned char, 4> address{edge[0], edge[1], edge[2], edge[3]};
            context->Unmap(staging.Get(), 0);
            if (test.split) {
                const std::array<unsigned char, 4> expected = test.repeat
                    ? std::array<unsigned char, 4>{0, 255, 0, 255} : std::array<unsigned char, 4>{255, 0, 0, 255};
                if (address != expected) throw std::runtime_error("Out-of-range U comparison pixel mismatch");
                std::cout << (test.repeat ? "Repeat U" : "Clamp U") << " out-of-range RGBA: "
                          << +address[0] << ' ' << +address[1] << ' ' << +address[2] << ' ' << +address[3] << '\n';
            }
            bool matches = true;
            std::cout << "D3D11 WARP 11_0 " << test.name << (test.split ? " split" : " uniform") << " RGBA:";
            for (unsigned shift = 0; shift < 32; shift += 8) {
                int actual = (rgba >> shift) & 255, expected = (test.expected >> shift) & 255;
                std::cout << ' ' << actual;
                matches &= std::abs(actual - expected) <= (test.split && shift < 16 ? 1 : 0);
            }
            std::cout << '\n';
            if (!matches) throw std::runtime_error("Comparison fixture pixel mismatch");
        }
        return 0;
    } catch (const std::exception& error) {
        std::cerr << error.what() << '\n';
        return 1;
    }
}

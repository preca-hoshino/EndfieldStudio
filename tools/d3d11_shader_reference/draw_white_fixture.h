// Included by accept_stages.cpp. Fixed diagnostic state, not captured engine state.
#include <cstring>

static void draw_white_fixture(ID3D11Device* device, ID3D11InputLayout* layout,
    ID3D11VertexShader* vs, ID3D11PixelShader* ps, const std::filesystem::path& directory, bool indexed, bool textured)
{
    ComPtr<ID3D11DeviceContext> ctx;
    device->GetImmediateContext(ctx.GetAddressOf());
    auto buffer = [&](const void* data, UINT size, UINT bind) {
        D3D11_BUFFER_DESC desc{};
        desc.ByteWidth = size;
        desc.BindFlags = bind;
        desc.Usage = D3D11_USAGE_IMMUTABLE;
        D3D11_SUBRESOURCE_DATA initial{data, 0, 0};
        ComPtr<ID3D11Buffer> result;
        check(device->CreateBuffer(&desc, &initial, result.GetAddressOf()), "CreateBuffer");
        return result;
    };
    for (int stage = 0; stage < 2; ++stage) {
        constexpr UINT sizes[2][5] = {{32,1312,1760,240,720}, {448,1760,80,736,0}};
        for (UINT slot = 0; slot < (stage == 0 ? 5u : 4u); ++slot) {
            auto name = std::string(stage == 0 ? "vs" : "ps") + std::to_string(slot) + ".bin";
            auto data = load_bytes(directory / name, sizes[stage][slot], sizes[stage][slot]);
            auto cb = buffer(data.data(), static_cast<UINT>(data.size()), D3D11_BIND_CONSTANT_BUFFER);
            auto* ptr = cb.Get();
            if (stage == 0) ctx->VSSetConstantBuffers(slot, 1, &ptr);
            else ctx->PSSetConstantBuffers(slot, 1, &ptr);
        }
    }
    ParticleVertex vertices[3]{};
    constexpr float xy[3][2] = {{-.8f,-.8f},{.8f,-.8f},{0,.8f}};
    for (UINT i = 0; i < 3; ++i) {
        vertices[i].position[0] = xy[i][0];
        vertices[i].position[1] = xy[i][1];
        vertices[i].position[2] = .5f;
        for (auto& c : vertices[i].color) c = 1;
        vertices[i].uv0[0] = vertices[i].uv0[1] = .5f;
        vertices[i].uv1[0] = vertices[i].uv1[1] = .5f;
        vertices[i].uv1[2] = .75f;
    }
    ComPtr<ID3D11Buffer> vb, ib;
    UINT indexCount = 0;
    if (indexed) {
        const auto vbData = load_bytes(directory / "vertices.bin", sizeof(ParticleVertex), 65536 * sizeof(ParticleVertex));
        const auto ibData = load_bytes(directory / "indices.bin", 12, 4 * 1024 * 1024);
        if (vbData.size() % sizeof(ParticleVertex) || ibData.size() % 12)
            throw std::runtime_error("Incomplete vertex or triangle data");
        for (size_t i = 0; i < ibData.size(); i += sizeof(std::uint32_t)) {
            std::uint32_t index;
            std::memcpy(&index, ibData.data() + i, sizeof(index));
            if (index >= vbData.size() / sizeof(ParticleVertex))
                throw std::runtime_error("Triangle index outside vertex range");
        }
        vb = buffer(vbData.data(), static_cast<UINT>(vbData.size()), D3D11_BIND_VERTEX_BUFFER);
        ib = buffer(ibData.data(), static_cast<UINT>(ibData.size()), D3D11_BIND_INDEX_BUFFER);
        indexCount = static_cast<UINT>(ibData.size() / sizeof(std::uint32_t));
        ctx->IASetIndexBuffer(ib.Get(), DXGI_FORMAT_R32_UINT, 0);
    } else {
        vb = buffer(vertices, sizeof(vertices), D3D11_BIND_VERTEX_BUFFER);
    }
    UINT stride = sizeof(ParticleVertex), offset = 0;
    auto* vertexBuffer = vb.Get();
    ctx->IASetVertexBuffers(0, 1, &vertexBuffer, &stride, &offset);
    ctx->IASetInputLayout(layout);
    ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    ctx->VSSetShader(vs, nullptr, 0);
    ctx->PSSetShader(ps, nullptr, 0);

    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = desc.Height = desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
    desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    const std::uint32_t white = UINT32_MAX;
    D3D11_SUBRESOURCE_DATA initial{&white, 4, 4};
    ComPtr<ID3D11Texture2D> texture;
    check(device->CreateTexture2D(&desc, &initial, texture.GetAddressOf()), "CreateTexture2D (white)");
    ComPtr<ID3D11ShaderResourceView> srv;
    check(device->CreateShaderResourceView(texture.Get(), nullptr, srv.GetAddressOf()), "CreateShaderResourceView");
    D3D11_SAMPLER_DESC samplerDesc{};
    samplerDesc.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
    samplerDesc.AddressU = samplerDesc.AddressV = samplerDesc.AddressW =
        textured ? D3D11_TEXTURE_ADDRESS_WRAP : D3D11_TEXTURE_ADDRESS_CLAMP;
    samplerDesc.ComparisonFunc = D3D11_COMPARISON_NEVER;
    samplerDesc.MaxAnisotropy = 1;
    samplerDesc.MaxLOD = D3D11_FLOAT32_MAX;
    // Optional diagnostic input: ASCII U,V pairs in sampler-register order,
    // with 0 = repeat and 1 = clamp. Never infer these from texture bindings.
    std::vector<char> samplerWraps;
    const auto wrapPath = directory / "sampler-wraps.txt";
    if (textured && std::filesystem::exists(wrapPath)) {
        samplerWraps = load_bytes(wrapPath, 10, 10);
        for (char mode : samplerWraps)
            if (mode != '0' && mode != '1') throw std::runtime_error("Expected five repeat/clamp sampler pairs");
        std::cout << "Explicit sampler U/V pairs s0-s4: " << std::string(samplerWraps.begin(), samplerWraps.end()) << '\n';
    }
    for (UINT i = 0; i < 5; ++i) {
        ComPtr<ID3D11ShaderResourceView> supplied;
        if (textured) {
            // Little-endian width/height followed by tightly packed RGBA8 rows.
            auto data = load_bytes(directory / ("t" + std::to_string(i) + ".bin"), 12, 8 + 4 * 2048 * 2048);
            UINT width, height;
            std::memcpy(&width, data.data(), 4);
            std::memcpy(&height, data.data() + 4, 4);
            if (!width || !height || width > 2048 || height > 2048 || data.size() != 8ull + 4ull * width * height)
                throw std::runtime_error("Invalid RGBA8 texture extent at t" + std::to_string(i));
            auto textureDesc = desc;
            textureDesc.Width = width;
            textureDesc.Height = height;
            D3D11_SUBRESOURCE_DATA input{data.data() + 8, width * 4, 0};
            ComPtr<ID3D11Texture2D> resource;
            check(device->CreateTexture2D(&textureDesc, &input, resource.GetAddressOf()), "CreateTexture2D (fixture texture)");
            check(device->CreateShaderResourceView(resource.Get(), nullptr, supplied.GetAddressOf()), "CreateShaderResourceView (fixture texture)");
        }
        auto slotSampler = samplerDesc;
        if (!samplerWraps.empty()) {
            slotSampler.AddressU = samplerWraps[2 * i] == '1' ? D3D11_TEXTURE_ADDRESS_CLAMP : D3D11_TEXTURE_ADDRESS_WRAP;
            slotSampler.AddressV = samplerWraps[2 * i + 1] == '1' ? D3D11_TEXTURE_ADDRESS_CLAMP : D3D11_TEXTURE_ADDRESS_WRAP;
        }
        ComPtr<ID3D11SamplerState> sampler;
        check(device->CreateSamplerState(&slotSampler, sampler.GetAddressOf()), "CreateSamplerState");
        auto* resource = supplied ? supplied.Get() : srv.Get();
        auto* state = sampler.Get();
        ctx->PSSetShaderResources(i, 1, &resource);
        ctx->PSSetSamplers(i, 1, &state);
    }

    constexpr UINT side = 32;
    desc.Width = desc.Height = side;
    desc.BindFlags = D3D11_BIND_RENDER_TARGET;
    ComPtr<ID3D11Texture2D> targets[2];
    ComPtr<ID3D11RenderTargetView> views[2];
    const float black[] = {0,0,0,1}, red[] = {1,0,0,1};
    for (UINT i = 0; i < 2; ++i) {
        check(device->CreateTexture2D(&desc, nullptr, targets[i].GetAddressOf()), "CreateTexture2D (target)");
        check(device->CreateRenderTargetView(targets[i].Get(), nullptr, views[i].GetAddressOf()), "CreateRenderTargetView");
        ctx->ClearRenderTargetView(views[i].Get(), i == 0 ? black : red);
    }
    ID3D11RenderTargetView* rtv[] = {views[0].Get(), views[1].Get()};
    // Match the CLI probe pass for material 510, not the game's full MRT state.
    auto depthDesc = desc;
    depthDesc.Format = DXGI_FORMAT_D24_UNORM_S8_UINT;
    depthDesc.BindFlags = D3D11_BIND_DEPTH_STENCIL;
    ComPtr<ID3D11Texture2D> depth;
    check(device->CreateTexture2D(&depthDesc, nullptr, depth.GetAddressOf()), "CreateTexture2D (depth)");
    ComPtr<ID3D11DepthStencilView> depthView;
    check(device->CreateDepthStencilView(depth.Get(), nullptr, depthView.GetAddressOf()), "CreateDepthStencilView");
    ctx->ClearDepthStencilView(depthView.Get(), D3D11_CLEAR_DEPTH, 1.0f, 0);
    ctx->OMSetRenderTargets(2, rtv, depthView.Get());
    D3D11_DEPTH_STENCIL_DESC depthStateDesc{};
    depthStateDesc.DepthEnable = TRUE;
    depthStateDesc.DepthWriteMask = D3D11_DEPTH_WRITE_MASK_ZERO;
    depthStateDesc.DepthFunc = D3D11_COMPARISON_LESS_EQUAL;
    ComPtr<ID3D11DepthStencilState> depthState;
    check(device->CreateDepthStencilState(&depthStateDesc, depthState.GetAddressOf()), "CreateDepthStencilState");
    ctx->OMSetDepthStencilState(depthState.Get(), 0);

    D3D11_BLEND_DESC blendDesc{};
    blendDesc.IndependentBlendEnable = TRUE;
    for (auto& target : blendDesc.RenderTarget) {
        target.SrcBlend = target.SrcBlendAlpha = D3D11_BLEND_ONE;
        target.DestBlend = target.DestBlendAlpha = D3D11_BLEND_ZERO;
        target.BlendOp = target.BlendOpAlpha = D3D11_BLEND_OP_ADD;
        target.RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
    }
    blendDesc.RenderTarget[0].BlendEnable = TRUE;
    blendDesc.RenderTarget[0].DestBlend = blendDesc.RenderTarget[0].DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA;
    ComPtr<ID3D11BlendState> blend;
    check(device->CreateBlendState(&blendDesc, blend.GetAddressOf()), "CreateBlendState");
    ctx->OMSetBlendState(blend.Get(), nullptr, UINT32_MAX);

    D3D11_RASTERIZER_DESC raster{};
    raster.FillMode = D3D11_FILL_SOLID;
    raster.CullMode = D3D11_CULL_BACK;
    raster.FrontCounterClockwise = TRUE; // Native fixture projection is vertically mirrored relative to Unity.
    raster.DepthClipEnable = TRUE;
    ComPtr<ID3D11RasterizerState> rs;
    check(device->CreateRasterizerState(&raster, rs.GetAddressOf()), "CreateRasterizerState");
    ctx->RSSetState(rs.Get());
    D3D11_VIEWPORT viewport{0,0,side,side,0,1};
    ctx->RSSetViewports(1, &viewport);
    if (indexed) ctx->DrawIndexed(indexCount, 0, 0);
    else ctx->Draw(3, 0);
    ctx->OMSetRenderTargets(0, nullptr, nullptr);
    desc.Usage = D3D11_USAGE_STAGING;
    desc.BindFlags = 0;
    desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    ComPtr<ID3D11Texture2D> staging;
    check(device->CreateTexture2D(&desc, nullptr, staging.GetAddressOf()), "CreateTexture2D (readback)");
    for (UINT i = 0; i < 2; ++i) {
        ctx->CopyResource(staging.Get(), targets[i].Get());
        D3D11_MAPPED_SUBRESOURCE mapped{};
        check(ctx->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped), "Map render target");
        std::array<unsigned char, side * side * 4> pixels{};
        for (UINT y = 0; y < side; ++y)
            std::memcpy(pixels.data() + y * side * 4, static_cast<const char*>(mapped.pData) + y * mapped.RowPitch, side * 4);
        ctx->Unmap(staging.Get(), 0);
        auto path = directory / ("rt" + std::to_string(i) + ".rgba");
        std::ofstream out(path, std::ios::binary);
        if (!out.write(reinterpret_cast<const char*>(pixels.data()), pixels.size())) throw std::runtime_error("Cannot write RGBA target");
    }
}

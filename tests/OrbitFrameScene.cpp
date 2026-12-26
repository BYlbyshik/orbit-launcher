// Isolated Direct3D 11 workload. The fixture never opens or instruments another process.
// A tiny transparent window supplies an HWND for the launcher's normal game matching logic.
// The measured render target is private to this process and never reaches the desktop.
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <chrono>
#include <cstdint>
#include <future>
#include <iomanip>
#include <iostream>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>

using Microsoft::WRL::ComPtr;
using Clock = std::chrono::steady_clock;
using Ms = std::chrono::duration<double, std::milli>;

static void check(HRESULT hr) {
    if (FAILED(hr)) throw std::runtime_error("D3D error " + std::to_string(hr));
}
static constexpr char shader[] = R"(
cbuffer Step : register(b0) { float tick; float3 reserved; }
float4 vertex(uint id : SV_VertexID) : SV_Position {
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
}
float4 pixel(float4 pos : SV_Position) : SV_Target {
    float2 p = (pos.xy - float2(640, 360)) / 720;
    float3 c = float3(.02, .03, .08);
    [unroll] for (int i = 0; i < 12; ++i) {
        float a = tick * (.23 + i * .031) + i * 1.74;
        float2 center = .31 * float2(cos(a), sin(a * 1.42));
        float r = length(p - center) * 2;
        float wave = .5 + .5 * cos(r * 26 + tick + i * 2.8);
        c += float3(.024 + .003 * i, .06, .105 - .002 * i) * wave / (.32 + r * r);
    }
    return float4(c, 1);
}
)";
static ComPtr<ID3DBlob> compile(const char* name, const char* profile) {
    ComPtr<ID3DBlob> program, errors;
    auto hr = D3DCompile(shader, sizeof(shader) - 1, nullptr, nullptr, nullptr, name, profile,
                        D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &program, &errors);
    if (FAILED(hr) && errors) std::cerr << static_cast<char*>(errors->GetBufferPointer());
    check(hr);
    return program;
}

class Frames {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11VertexShader> vs;
    ComPtr<ID3D11PixelShader> ps;
    ComPtr<ID3D11Texture2D> target, staging;
    ComPtr<ID3D11RenderTargetView> view;
    ComPtr<ID3D11Buffer> step;
    HANDLE timer{};
public:
    Frames() {
        // A software fallback would measure a fundamentally different workload.
        check(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION,
                                &device, nullptr, &context));
        auto vert = compile("vertex", "vs_4_0"), frag = compile("pixel", "ps_4_0");
        check(device->CreateVertexShader(vert->GetBufferPointer(), vert->GetBufferSize(), nullptr, &vs));
        check(device->CreatePixelShader(frag->GetBufferPointer(), frag->GetBufferSize(), nullptr, &ps));
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = 1280; desc.Height = 720; desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM; desc.BindFlags = D3D11_BIND_RENDER_TARGET;
        check(device->CreateTexture2D(&desc, nullptr, &target));
        check(device->CreateRenderTargetView(target.Get(), nullptr, &view));
        desc.Width = desc.Height = 1; desc.BindFlags = 0;
        desc.Usage = D3D11_USAGE_STAGING; desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        check(device->CreateTexture2D(&desc, nullptr, &staging));
        D3D11_BUFFER_DESC cb{}; cb.ByteWidth = 16; cb.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        check(device->CreateBuffer(&cb, nullptr, &step));
        D3D11_VIEWPORT viewport{0, 0, 1280, 720, 0, 1};
        context->RSSetViewports(1, &viewport);
        context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->VSSetShader(vs.Get(), nullptr, 0);
        context->PSSetShader(ps.Get(), nullptr, 0);
        context->PSSetConstantBuffers(0, 1, step.GetAddressOf());
        context->OMSetRenderTargets(1, view.GetAddressOf(), nullptr);
        timer = CreateWaitableTimerExW(nullptr, nullptr, 2, TIMER_ALL_ACCESS);
        if (!timer) timer = CreateWaitableTimerW(nullptr, FALSE, nullptr);
        if (!timer) throw std::runtime_error("Cannot create pacing timer");
    }
    ~Frames() { CloseHandle(timer); }

    uint32_t draw(int frame) {
        const float input[4]{frame / 60.f, 0, 0, 0};
        context->UpdateSubresource(step.Get(), 0, nullptr, input, 0, 0);
        context->Draw(3, 0);
        // Wait for the actual draw via one pixel of readback, not just CPU command submission.
        const D3D11_BOX region{640, 360, 0, 641, 361, 1};
        context->CopySubresourceRegion(staging.Get(), 0, 0, 0, 0, target.Get(), 0, &region);
        D3D11_MAPPED_SUBRESOURCE out{};
        check(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &out));
        auto value = *static_cast<const uint32_t*>(out.pData);
        context->Unmap(staging.Get(), 0);
        return value;
    }

    void batch(int count) {
        std::vector<std::pair<double,double>> timings;
        timings.reserve(count);
        const auto period = std::chrono::nanoseconds(16666667);
        auto due = Clock::now();
        auto last = due;
        uint32_t first = 0;
        bool animated = false;
        for (int i = -10; i < count; ++i) {
            LARGE_INTEGER wait{};
            wait.QuadPart = -std::chrono::duration_cast<std::chrono::nanoseconds>(due - Clock::now()).count() / 100;
            if (wait.QuadPart < 0) {
                if (!SetWaitableTimer(timer, &wait, 0, nullptr, nullptr, false) ||
                    WaitForSingleObject(timer, 1000) != WAIT_OBJECT_0) throw std::runtime_error("Timer failed");
            }
            auto start = Clock::now();
            auto stamp = draw(i);
            auto end = Clock::now();
            if (i == 0) first = stamp;
            if (i > 0 && stamp != first) animated = true;
            if (i >= 0) timings.emplace_back(Ms(end-start).count(), Ms(end-last).count());
            last = end;
            due += period;
            if (due < end) due = end; // do not render catch-up bursts
        }
        if (!animated) throw std::runtime_error("Static render target");
        std::cout << std::fixed << std::setprecision(5);
        for (auto [draw, gap] : timings) std::cout << draw << ',' << gap << ' ';
        std::cout << std::endl;
    }
};

int main() {
    try {
        Frames frames;
        std::promise<HWND> ready;
        auto future = ready.get_future();
        std::thread ui([&ready] {
            auto win = CreateWindowExW(WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW,
                L"STATIC", L"Orbit D3D11 timing fixture", WS_POPUP, 0, 0, 96, 96, nullptr, nullptr,
                GetModuleHandle(nullptr), nullptr);
            if (win && SetLayeredWindowAttributes(win, 0, 0, LWA_ALPHA)) ShowWindow(win, SW_SHOWNOACTIVATE);
            ready.set_value(win);
            MSG msg{};
            while (GetMessage(&msg, nullptr, 0, 0) > 0) {
                if (msg.message == WM_CLOSE && msg.hwnd == win) break;
                TranslateMessage(&msg);
                DispatchMessage(&msg);
            }
            DestroyWindow(win);
        });
        auto win = future.get();
        if (!win) { PostThreadMessage(GetThreadId(ui.native_handle()), WM_QUIT, 0, 0); ui.join(); return 2; }
        std::cout << reinterpret_cast<uintptr_t>(win) << std::endl;
        int result = 0;
        try {
            int count;
            while (std::cin >> count && count >= 30 && count <= 600) frames.batch(count);
        } catch (const std::exception& e) { std::cerr << e.what() << '\n'; result = 1; }
        PostMessage(win, WM_CLOSE, 0, 0);
        ui.join();
        return result;
    } catch (const std::exception& e) {
        std::cerr << e.what() << '\n';
        return 1;
    }
}

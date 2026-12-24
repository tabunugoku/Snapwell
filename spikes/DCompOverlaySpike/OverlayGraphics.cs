using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct2D;
using Windows.Win32.Graphics.Direct2D.Common;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.DirectComposition;
using Windows.Win32.Graphics.Dxgi;
using Windows.Win32.Graphics.Dxgi.Common;
using Windows.Win32.System.Com;

namespace DCompOverlaySpike;

/// <summary>1 フレームの所要（ms）。CPU が命令を出し終えるまでで、GPU の完了は含まない。</summary>
internal readonly record struct FrameCost(double Draw, double Present, double Commit)
{
    public double Total => Draw + Present + Commit;
}

/// <summary>D3D11・D2D・DirectComposition のデバイスと、表示中だけ持つスワップチェーン。</summary>
[SupportedOSPlatform("windows10.0.22000")]
internal sealed unsafe class OverlayGraphics : IDisposable
{
    // DXGI_FORMAT_B8G8R8A8_UNORM へそのまま書く sRGB の値。予測点は画面の画素と照合するため不透明にする。
    private static readonly D2D1_COLOR_F _fillColor = new() { r = 0.23f, g = 0.51f, b = 0.96f, a = 0.24f };
    private static readonly D2D1_COLOR_F _lineColor = new() { r = 0.23f, g = 0.51f, b = 0.96f, a = 0.9f };
    private static readonly D2D1_COLOR_F _pointColor = new() { r = 0.1f, g = 0.3f, b = 0.8f, a = 1 };
    private static readonly Vector4 _shadowColor = new(0, 0, 0, 0.35f);
    // 測定を打ち切る安全のための上限。正常なら数十 ms で終わる。
    private static readonly TimeSpan _gpuTimeout = TimeSpan.FromSeconds(2);

    private readonly HWND _window;
    private readonly bool _forceWarp;
    private readonly bool _drawShadow;
    private ID3D11Device* _device;
    private ID3D11DeviceContext* _immediate;
    private ID3D11Query* _query;
    private IDXGIDevice3* _dxgiDevice;
    private IDXGIAdapter3* _adapter;
    private IDXGIFactory2* _dxgiFactory;
    private ID2D1Factory1* _factory;
    private ID2D1Device* _d2dDevice;
    private ID2D1DeviceContext* _context;
    private ID2D1SolidColorBrush* _fill;
    private ID2D1SolidColorBrush* _line;
    private ID2D1SolidColorBrush* _point;
    private ID2D1StrokeStyle* _dash;
    private ID2D1Effect* _shadow;
    private IDCompositionDevice* _composition;
    private IDCompositionTarget* _target;
    private IDCompositionVisual* _visual;
    private IDXGISwapChain1* _swapChain;
    private ID2D1Bitmap1* _backBuffer;

    public OverlayGraphics(HWND window, bool forceWarp, bool drawShadow)
    {
        _window = window;
        _forceWarp = forceWarp;
        _drawShadow = drawShadow;
    }

    /// <summary>実際に使っているアダプターの名前。</summary>
    public string AdapterName { get; private set; } = "";

    /// <summary>ソフトウェア描画（WARP）で動いているか。</summary>
    public bool IsWarp { get; private set; }

    /// <summary>予測点の色（R, G, B）。画面に出たかの照合に使う。</summary>
    public static (int R, int G, int B) PointRgb => ((int)MathF.Round(_pointColor.r * 255),
        (int)MathF.Round(_pointColor.g * 255), (int)MathF.Round(_pointColor.b * 255));

    /// <summary>デバイス一式を作る。ハードウェアが使えなければ WARP に替える。</summary>
    public void CreateDevices()
    {
        ReleaseDevices();
        try
        {
            CreateDevicesCore();
        }
        catch
        {
            ReleaseDevices();
            throw;
        }
    }

    /// <summary>指定の寸法のスワップチェーンを作り、ビジュアルに結ぶ。</summary>
    public void CreateSurface(int width, int height)
    {
        ReleaseSurface();
        var description = new DXGI_SWAP_CHAIN_DESC1
        {
            Width = (uint)width,
            Height = (uint)height,
            Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new() { Count = 1 },
            BufferUsage = DXGI_USAGE.DXGI_USAGE_RENDER_TARGET_OUTPUT,
            BufferCount = 2,
            // CreateSwapChainForComposition は STRETCH 以外を受け付けない。
            Scaling = DXGI_SCALING.DXGI_SCALING_STRETCH,
            SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
            AlphaMode = DXGI_ALPHA_MODE.DXGI_ALPHA_MODE_PREMULTIPLIED,
        };
        fixed (IDXGISwapChain1** swapChain = &_swapChain)
        {
            _dxgiFactory->CreateSwapChainForComposition((IUnknown*)_device, &description, null, swapChain);
        }

        IDXGISurface* surface = null;
        try
        {
            var iid = IDXGISurface.IID_Guid;
            _swapChain->GetBuffer(0, &iid, (void**)&surface);
            var properties = new D2D1_BITMAP_PROPERTIES1
            {
                pixelFormat = new()
                {
                    format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                    alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED,
                },
                dpiX = 96,
                dpiY = 96,
                bitmapOptions = D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_TARGET |
                    D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
            };
            // D3D11 のフリップ モデルではバッファ 0 が常に次の描画先なので、一つを使い回せる。
            fixed (ID2D1Bitmap1** bitmap = &_backBuffer)
            {
                _context->CreateBitmapFromDxgiSurface(surface, &properties, bitmap);
            }
        }
        finally
        {
            ComPointer.Release(ref surface);
        }

        _visual->SetContent((IUnknown*)_swapChain);
        _composition->Commit();
    }

    /// <summary>1 フレームを描いて出す。デバイスが失われたら <c>null</c> を返し、作り直しは呼び出し側が決める。</summary>
    public FrameCost? Render(SpringScene scene)
    {
        var start = Stopwatch.GetTimestamp();
        var result = Draw(scene);
        if (IsDeviceLost(result))
        {
            return null;
        }

        result.ThrowOnFailure();
        var drawn = Stopwatch.GetTimestamp();
        // 待ちは DwmFlush に任せる。同期間隔 1 にすると Present が垂直同期で止まり、所要を測れない。
        result = _swapChain->Present(0, 0);
        if (IsDeviceLost(result))
        {
            return null;
        }

        result.ThrowOnFailure();
        var presented = Stopwatch.GetTimestamp();
        _composition->Commit();
        var committed = Stopwatch.GetTimestamp();
        return new(Stopwatch.GetElapsedTime(start, drawn).TotalMilliseconds,
            Stopwatch.GetElapsedTime(drawn, presented).TotalMilliseconds,
            Stopwatch.GetElapsedTime(presented, committed).TotalMilliseconds);
    }

    /// <summary>
    /// ここまでに出した描画命令を GPU（WARP では CPU の描画スレッド）が終えるまで待つ。
    /// 上限を過ぎたら <see cref="TimeoutException"/>、API の失敗なら <see cref="InvalidOperationException"/> を投げる。
    /// </summary>
    public void WaitForGpu()
    {
        _immediate->End((ID3D11Asynchronous*)_query);
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            // S_FALSE (未完了) のとき出力の値は保証されないので、HRESULT だけで判定する。
            // 生成コードが戻り値を例外に変えて S_FALSE を捨てないよう、NativeMethods.json で PreserveSig にしている。
            BOOL done;
            var result = _immediate->GetData((ID3D11Asynchronous*)_query, &done, (uint)sizeof(BOOL), 0);
            if (result == HRESULT.S_OK)
            {
                return;
            }

            if (result != HRESULT.S_FALSE)
            {
                throw new InvalidOperationException($"GetData が失敗した (0x{result.Value:X8})。");
            }

            if (Stopwatch.GetElapsedTime(start) > _gpuTimeout)
            {
                throw new TimeoutException($"描画の完了を {_gpuTimeout.TotalSeconds:F0} 秒待っても終わらない。");
            }

            Thread.SpinWait(50);
        }
    }

    /// <summary>このプロセスが使っている GPU メモリー（ローカルと非ローカルの合計）。</summary>
    public ulong QueryVideoMemory()
    {
        DXGI_QUERY_VIDEO_MEMORY_INFO local;
        DXGI_QUERY_VIDEO_MEMORY_INFO shared;
        _adapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP.DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &local);
        _adapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP.DXGI_MEMORY_SEGMENT_GROUP_NON_LOCAL, &shared);
        return local.CurrentUsage + shared.CurrentUsage;
    }

    /// <summary>スワップチェーンとキャッシュだけを手放す。デバイスは残るので、次の表示が速い。</summary>
    public void ReleaseSurface()
    {
        if (_swapChain is null)
        {
            return;
        }

        _context->SetTarget(null);
        ComPointer.Release(ref _backBuffer);
        _visual->SetContent(null);
        _composition->Commit();
        ComPointer.Release(ref _swapChain);
        // フリップ モデルの破棄は遅延されるため、明示的に流してから未使用のメモリーを返す。
        _immediate->ClearState();
        _immediate->Flush();
        _d2dDevice->ClearResources(0);
        _dxgiDevice->Trim();
    }

    /// <summary>デバイス一式を手放す。</summary>
    public void ReleaseDevices()
    {
        // デバイスロスト後は Commit などが失敗しうるので、ReleaseSurface を通さずに参照だけを返す。
        if (_context is not null)
        {
            _context->SetTarget(null);
        }

        ComPointer.Release(ref _backBuffer);
        ComPointer.Release(ref _visual);
        ComPointer.Release(ref _target);
        ComPointer.Release(ref _composition);
        ComPointer.Release(ref _swapChain);
        ComPointer.Release(ref _shadow);
        ComPointer.Release(ref _dash);
        ComPointer.Release(ref _point);
        ComPointer.Release(ref _line);
        ComPointer.Release(ref _fill);
        ComPointer.Release(ref _context);
        ComPointer.Release(ref _d2dDevice);
        ComPointer.Release(ref _factory);
        ComPointer.Release(ref _query);
        if (_immediate is not null)
        {
            _immediate->ClearState();
            _immediate->Flush();
        }

        ComPointer.Release(ref _immediate);
        ComPointer.Release(ref _dxgiFactory);
        ComPointer.Release(ref _adapter);
        ComPointer.Release(ref _dxgiDevice);
        ComPointer.Release(ref _device);
    }

    public void Dispose() => ReleaseDevices();

    private static bool IsDeviceLost(HRESULT result) => result == HRESULT.D2DERR_RECREATE_TARGET ||
        result == HRESULT.DXGI_ERROR_DEVICE_REMOVED || result == HRESULT.DXGI_ERROR_DEVICE_RESET;

    private void CreateDevicesCore()
    {
        var result = _forceWarp ? default : CreateD3D(D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE);
        IsWarp = _forceWarp || result.Failed;
        if (IsWarp)
        {
            CreateD3D(D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP).ThrowOnFailure();
        }

        _device->QueryInterface(out _dxgiDevice).ThrowOnFailure();
        IDXGIAdapter* adapter = null;
        try
        {
            _dxgiDevice->GetAdapter(&adapter);
            adapter->QueryInterface(out _adapter).ThrowOnFailure();
            adapter->GetParent(out _dxgiFactory);
            AdapterName = adapter->GetDesc().Description.ToString();
        }
        finally
        {
            ComPointer.Release(ref adapter);
        }

        var queryDescription = new D3D11_QUERY_DESC { Query = D3D11_QUERY.D3D11_QUERY_EVENT };
        fixed (ID3D11Query** query = &_query)
        {
            _device->CreateQuery(&queryDescription, query);
        }

        CreateDirect2D();

        PInvoke.DCompositionCreateDevice((IDXGIDevice*)_dxgiDevice, out _composition).ThrowOnFailure();
        fixed (IDCompositionTarget** target = &_target)
        fixed (IDCompositionVisual** visual = &_visual)
        {
            _composition->CreateTargetForHwnd(_window, true, target);
            _composition->CreateVisual(visual);
        }

        _target->SetRoot(_visual);
    }

    private HRESULT CreateD3D(D3D_DRIVER_TYPE type)
    {
        fixed (ID3D11Device** device = &_device)
        fixed (ID3D11DeviceContext** immediate = &_immediate)
        {
            return PInvoke.D3D11CreateDevice(null, type, default,
                D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT, null, 0, PInvoke.D3D11_SDK_VERSION,
                device, null, immediate);
        }
    }

    private void CreateDirect2D()
    {
        PInvoke.D2D1CreateFactory(D2D1_FACTORY_TYPE.D2D1_FACTORY_TYPE_SINGLE_THREADED, ID2D1Factory1.IID_Guid,
            null, out var factory).ThrowOnFailure();
        _factory = (ID2D1Factory1*)factory;
        fixed (ID2D1Device** device = &_d2dDevice)
        {
            _factory->CreateDevice((IDXGIDevice*)_dxgiDevice, device);
        }

        fixed (ID2D1DeviceContext** context = &_context)
        {
            _d2dDevice->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS.D2D1_DEVICE_CONTEXT_OPTIONS_NONE, context);
        }

        // 座標は物理ピクセルで渡す。D2D の DIP 換算を挟まない。
        _context->SetUnitMode(D2D1_UNIT_MODE.D2D1_UNIT_MODE_PIXELS);
        fixed (ID2D1SolidColorBrush** fill = &_fill, line = &_line, point = &_point)
        {
            _context->CreateSolidColorBrush(_fillColor, null, fill);
            _context->CreateSolidColorBrush(_lineColor, null, line);
            _context->CreateSolidColorBrush(_pointColor, null, point);
        }

        var dash = new D2D1_STROKE_STYLE_PROPERTIES
        {
            startCap = D2D1_CAP_STYLE.D2D1_CAP_STYLE_ROUND,
            endCap = D2D1_CAP_STYLE.D2D1_CAP_STYLE_ROUND,
            dashCap = D2D1_CAP_STYLE.D2D1_CAP_STYLE_ROUND,
            miterLimit = 10,
            dashStyle = D2D1_DASH_STYLE.D2D1_DASH_STYLE_DASH,
        };
        fixed (ID2D1StrokeStyle** style = &_dash)
        {
            _factory->CreateStrokeStyle(&dash, null, 0, style);
        }

        fixed (ID2D1Effect** shadow = &_shadow)
        {
            _context->CreateEffect(PInvoke.CLSID_D2D1Shadow, shadow);
        }

        _shadow->SetValue((uint)D2D1_SHADOW_PROP.D2D1_SHADOW_PROP_COLOR,
            D2D1_PROPERTY_TYPE.D2D1_PROPERTY_TYPE_UNKNOWN,
            MemoryMarshal.AsBytes(new ReadOnlySpan<Vector4>(in _shadowColor)));
    }

    private HRESULT Draw(SpringScene scene)
    {
        var scale = scene.Scale;
        var (center, half) = (scene.Current.Center, scene.Current.Size / 2);
        var zone = new D2D1_ROUNDED_RECT
        {
            rect = new()
            {
                left = center.X - half.X,
                top = center.Y - half.Y,
                right = center.X + half.X,
                bottom = center.Y + half.Y,
            },
            radiusX = 8 * scale,
            radiusY = 8 * scale,
        };

        var transparent = default(D2D1_COLOR_F);
        _context->BeginDraw();
        _context->SetTarget((ID2D1Image*)_backBuffer);
        _context->Clear(&transparent);
        if (_drawShadow)
        {
            DrawShadow(&zone, scale);
        }

        // 半透明の塗りに影が透けないよう、内側は影を塗りで置き換える。
        _context->SetPrimitiveBlend(D2D1_PRIMITIVE_BLEND.D2D1_PRIMITIVE_BLEND_COPY);
        _context->FillRoundedRectangle(&zone, (ID2D1Brush*)_fill);
        _context->SetPrimitiveBlend(D2D1_PRIMITIVE_BLEND.D2D1_PRIMITIVE_BLEND_SOURCE_OVER);
        _context->DrawRoundedRectangle(&zone, (ID2D1Brush*)_line, 2 * scale, null);

        var prediction = new D2D_POINT_2F { x = scene.Prediction.X, y = scene.Prediction.Y };
        _context->DrawLine(new() { x = center.X, y = center.Y }, prediction, (ID2D1Brush*)_line, 2 * scale, _dash);
        var point = new D2D1_ELLIPSE { point = prediction, radiusX = 5 * scale, radiusY = 5 * scale };
        _context->FillEllipse(&point, (ID2D1Brush*)_point);
        return _context->EndDraw(null, null);
    }

    /// <summary>区画の形をぼかした影を描く。寸法が毎フレーム変わるので、毎回ぼかし直す。</summary>
    private void DrawShadow(D2D1_ROUNDED_RECT* zone, float scale)
    {
        ID2D1CommandList* silhouette = null;
        ID2D1Image* blurred = null;
        try
        {
            _context->CreateCommandList(&silhouette);
            _context->SetTarget((ID2D1Image*)silhouette);
            _context->FillRoundedRectangle(zone, (ID2D1Brush*)_point);
            _context->SetTarget((ID2D1Image*)_backBuffer);
            silhouette->Close();

            var deviation = 5 * scale;
            _shadow->SetValue((uint)D2D1_SHADOW_PROP.D2D1_SHADOW_PROP_BLUR_STANDARD_DEVIATION,
                D2D1_PROPERTY_TYPE.D2D1_PROPERTY_TYPE_UNKNOWN, (byte*)&deviation, sizeof(float));
            _shadow->SetInput(0, (ID2D1Image*)silhouette, true);
            _shadow->GetOutput(&blurred);
            var offset = new D2D_POINT_2F { y = 2 * scale };
            _context->DrawImage(blurred, &offset, null, D2D1_INTERPOLATION_MODE.D2D1_INTERPOLATION_MODE_LINEAR,
                D2D1_COMPOSITE_MODE.D2D1_COMPOSITE_MODE_SOURCE_OVER);
        }
        finally
        {
            _shadow->SetInput(0, null, true);
            ComPointer.Release(ref blurred);
            ComPointer.Release(ref silhouette);
        }
    }
}

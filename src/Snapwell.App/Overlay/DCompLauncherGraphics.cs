using System.Runtime.Versioning;
using Snapwell.Core.Geometry;
using Snapwell.Core.Overlay;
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

namespace Snapwell.App.Overlay;

/// <summary>
/// ランチャーを描く D3D11・Direct2D・DirectComposition のデバイスと、表示中のスワップチェーン。作ったスレッドだけで使う。
/// グリッドは図形のまま描き、文字を含むパネルとウィンドウの一覧だけを小さい画像として転送する。
/// </summary>
[SupportedOSPlatform("windows10.0.22000")]
internal sealed unsafe class DCompLauncherGraphics(HWND window) : IDisposable
{
    // 一度にまとめて描く図形が多いと、ドライバーが約 64 MB を確保し、デバイスを解放しても戻らない。角丸 16 個では
    // 起きず、32 個で起きた (ARM64、Adreno X1-85 で確認)。塗りと枠で 1 区画に 2 個使う。
    private const int CellsPerPass = 8;

    private ID3D11Device* _device;
    private ID3D11DeviceContext* _immediate;
    private IDXGIDevice* _dxgiDevice;
    private IDXGIFactory2* _dxgiFactory;
    private ID2D1Factory1* _factory;
    private ID2D1Device* _d2dDevice;
    private ID2D1DeviceContext* _context;
    private ID2D1SolidColorBrush* _brush;
    private IDCompositionDevice* _composition;
    private IDCompositionTarget* _target;
    private IDCompositionVisual* _visual;
    private readonly UploadedLayer _label = new();
    private readonly UploadedLayer _panel = new();
    private readonly UploadedLayer _windowList = new();
    private readonly UploadedLayer _shadow = new();
    private (int HalfWidth, int HalfHeight, double Scale)? _shadowKey;
    private LauncherPanelLayer? _shadowLayer;
    private Surface? _shown;
    private Surface? _next;

    /// <summary>ソフトウェア描画（WARP）で動いているか。</summary>
    internal bool IsWarp { get; private set; }

    /// <summary>描く先が、すでに結んであるスワップチェーンか。切り替え待ちなら false。</summary>
    internal bool IsCommitted => _shown is not null && _next is null;

    /// <summary>
    /// 画面に出ていないバッファーへ描く。矩形が変わったときは別のスワップチェーンに描き、<see cref="Commit"/> まで
    /// 画面に出さない。参照が変わらない層は、転送し直さずに前回の画像を使う。
    /// </summary>
    internal void Draw(LauncherFrame frame)
    {
        if (_visual is null)
        {
            CreateDevices();
        }

        // 前の要求が途中で無効になると、切り替えなかったスワップチェーンが残る。
        _next?.Release();
        _next = null;
        if (_shown?.Bounds != frame.Scene.WorkArea)
        {
            CreateSurface(frame.Scene.WorkArea);
        }

        var layers = frame.Layers;
        Upload(_label, layers.Label);
        Upload(_panel, layers.Panel);
        Upload(_windowList, layers.WindowList);
        PrepareShadow(layers.ShadowCaster, frame.Scene.Scale);
        DrawFrame(frame, (ID2D1Image*)(_next ?? _shown!).Bitmap);
    }

    /// <summary>描いたバッファーをスワップチェーンへ渡す。</summary>
    internal void Present()
    {
        // 垂直同期を待たない。表示の周期は DWM の合成に任せる。
        (_next ?? _shown!).SwapChain->Present(0, 0).ThrowOnFailure();
    }

    /// <summary>描き終えた新しいスワップチェーンに切り替え、古いほうを手放す。</summary>
    internal void Commit()
    {
        if (_next is null)
        {
            return;
        }

        _visual->SetContent((IUnknown*)_next.SwapChain);
        _composition->Commit();
        _shown?.Release();
        _shown = _next;
        _next = null;
        // フリップ モデルの破棄は遅延されるので、明示的に流す。
        _immediate->Flush();
    }

    /// <summary>デバイス一式を手放す。デバイスを失った後や、作成の途中で失敗した後にも呼べる。</summary>
    internal void ReleaseDevices()
    {
        if (_context is not null)
        {
            _context->SetTarget(null);
        }

        DCompComPointer.Release(ref _visual);
        DCompComPointer.Release(ref _target);
        DCompComPointer.Release(ref _composition);
        _next?.Release();
        _next = null;
        _shown?.Release();
        _shown = null;
        _label.Release();
        _panel.Release();
        _windowList.Release();
        _shadow.Release();
        _shadowKey = null;
        _shadowLayer = null;
        DCompComPointer.Release(ref _brush);
        DCompComPointer.Release(ref _context);
        DCompComPointer.Release(ref _d2dDevice);
        DCompComPointer.Release(ref _factory);
        if (_immediate is not null)
        {
            _immediate->ClearState();
            _immediate->Flush();
        }

        DCompComPointer.Release(ref _immediate);
        DCompComPointer.Release(ref _dxgiFactory);
        DCompComPointer.Release(ref _dxgiDevice);
        DCompComPointer.Release(ref _device);
    }

    public void Dispose() => ReleaseDevices();

    private void CreateDevices()
    {
        IsWarp = CreateD3D(D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE).Failed;
        if (IsWarp)
        {
            CreateD3D(D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP).ThrowOnFailure();
        }

        _device->QueryInterface(out _dxgiDevice).ThrowOnFailure();
        IDXGIAdapter* adapter = null;
        try
        {
            _dxgiDevice->GetAdapter(&adapter);
            adapter->GetParent(out _dxgiFactory);
        }
        finally
        {
            DCompComPointer.Release(ref adapter);
        }

        CreateDirect2D();
        PInvoke.DCompositionCreateDevice(_dxgiDevice, out _composition).ThrowOnFailure();
        fixed (IDCompositionTarget** target = &_target)
        fixed (IDCompositionVisual** visual = &_visual)
        {
            _composition->CreateTargetForHwnd(window, true, target);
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
            _factory->CreateDevice(_dxgiDevice, device);
        }

        fixed (ID2D1DeviceContext** context = &_context)
        {
            _d2dDevice->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS.D2D1_DEVICE_CONTEXT_OPTIONS_NONE, context);
        }

        // 座標は物理ピクセルで渡す。D2D の DIP 換算を挟まない。
        _context->SetUnitMode(D2D1_UNIT_MODE.D2D1_UNIT_MODE_PIXELS);
        var transparent = default(D2D1_COLOR_F);
        fixed (ID2D1SolidColorBrush** brush = &_brush)
        {
            _context->CreateSolidColorBrush(&transparent, null, brush);
        }
    }

    /// <summary>指定の寸法のスワップチェーンを作る。まだビジュアルには結ばない。</summary>
    private void CreateSurface(PixelRect bounds)
    {
        // 途中で失敗しても ReleaseDevices が片付けられるよう、先に登録する。
        _next = new(bounds);
        var description = new DXGI_SWAP_CHAIN_DESC1
        {
            Width = (uint)bounds.Width,
            Height = (uint)bounds.Height,
            Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new() { Count = 1 },
            BufferUsage = DXGI_USAGE.DXGI_USAGE_RENDER_TARGET_OUTPUT,
            BufferCount = 2,
            // CreateSwapChainForComposition は STRETCH 以外を受け付けない。
            Scaling = DXGI_SCALING.DXGI_SCALING_STRETCH,
            SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
            AlphaMode = DXGI_ALPHA_MODE.DXGI_ALPHA_MODE_PREMULTIPLIED,
        };
        fixed (IDXGISwapChain1** swapChain = &_next.SwapChain)
        {
            _dxgiFactory->CreateSwapChainForComposition((IUnknown*)_device, &description, null, swapChain);
        }

        IDXGISurface* buffer = null;
        try
        {
            var iid = IDXGISurface.IID_Guid;
            _next.SwapChain->GetBuffer(0, &iid, (void**)&buffer);
            var properties = BitmapProperties(D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_TARGET |
                D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_CANNOT_DRAW);
            // D3D11 のフリップ モデルではバッファ 0 が常に次の描画先なので、一つを使い回せる。
            fixed (ID2D1Bitmap1** bitmap = &_next.Bitmap)
            {
                _context->CreateBitmapFromDxgiSurface(buffer, &properties, bitmap);
            }
        }
        finally
        {
            DCompComPointer.Release(ref buffer);
        }
    }

    private static D2D1_BITMAP_PROPERTIES1 BitmapProperties(D2D1_BITMAP_OPTIONS options) => new()
    {
        pixelFormat = new()
        {
            format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED,
        },
        dpiX = 96,
        dpiY = 96,
        bitmapOptions = options,
    };

    /// <summary>層の参照が前回と違うときだけ、画素を GPU へ転送する。</summary>
    private void Upload(UploadedLayer target, LauncherPanelLayer? layer)
    {
        if (ReferenceEquals(target.Source, layer))
        {
            return;
        }

        target.Release();
        if (layer is null)
        {
            return;
        }

        var frame = layer.Frame;
        var properties = BitmapProperties(D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_NONE);
        fixed (byte* pixels = frame.Pixels)
        fixed (ID2D1Bitmap1** bitmap = &target.Bitmap)
        {
            _context->CreateBitmap(new() { width = (uint)frame.Width, height = (uint)frame.Height }, pixels,
                (uint)frame.Width * 4, &properties, bitmap);
        }

        target.Source = layer;
    }

    /// <summary>
    /// パネルの影を、角と幅 1 px の辺だけの小さい画像で用意する。パネルの全面をぼかすと、広さに応じた時間がかかり、
    /// D2D の効果では中間の画像のメモリーがデバイスの解放後もドライバーに残る (ARM64、Adreno X1-85 で確認)。
    /// </summary>
    private void PrepareShadow(PixelRect? caster, double scale)
    {
        // ソフトウェア描画では、区画プレビューと同じく影を省いて CPU の負荷を抑える。
        if (IsWarp || caster is not { } panel)
        {
            return;
        }

        // 角の丸み 12 px とぼかしの広がりを含めれば、残りの辺はどこでも同じ絵になる。
        var corner = (int)Math.Ceiling((12 + 48) * scale);
        var key = (Math.Min(corner, (panel.Width - 1) / 2), Math.Min(corner, (panel.Height - 1) / 2), scale);
        if (_shadowKey != key)
        {
            _shadowLayer = OverlayPainter.CreatePanelShadow(2 * key.Item1 + 1, 2 * key.Item2 + 1, scale);
            _shadowKey = key;
        }

        Upload(_shadow, _shadowLayer);
    }

    private void DrawFrame(LauncherFrame frame, ID2D1Image* target)
    {
        var scene = frame.Scene;
        var area = scene.WorkArea;
        var transparent = default(D2D1_COLOR_F);
        var whole = ToRect(0, 0, area.Width, area.Height);
        HRESULT result;
        _context->BeginDraw();
        try
        {
            _context->SetTarget(target);
            // 背景の色で直接消去しても、図形の数と同じくドライバーが約 64 MB を抱え込む。透明にしてから塗る。
            _context->Clear(&transparent);
            SetColor(scene.Palette.Dim);
            _context->FillRectangle(&whole, (ID2D1Brush*)_brush);
            for (var index = 0; index < scene.Cells.Count; index++)
            {
                if (index > 0 && index % CellsPerPass == 0)
                {
                    // D2D が溜めた命令を渡し、続けて D3D にも区切りを入れる。D2D だけでは区切りにならない。
                    _context->Flush(null, null);
                    _immediate->Flush();
                }

                DrawCell(scene.Cells[index]);
            }

            if (scene.CursorBorder is { } cursor)
            {
                DrawBorder(cursor);
            }

            DrawLayer(_label, area);
            if (frame.Layers.ShadowCaster is { } panel)
            {
                DrawShadow(panel, area);
            }

            DrawLayer(_panel, area);
            DrawLayer(_windowList, area);
        }
        finally
        {
            // BeginDraw と必ず対にする。ここで投げると描画中の例外が失われるので、結果は正常に終えたときだけ調べる。
            result = _context->EndDraw(null, null);
        }

        result.ThrowOnFailure();
    }

    private void DrawCell(LauncherSceneCell cell)
    {
        var bounds = cell.Bounds;
        var fill = ToRounded(new(bounds.X, bounds.Y, bounds.Width, bounds.Height), cell.CornerRadius);
        SetColor(cell.FillColor);
        _context->FillRoundedRectangle(&fill, (ID2D1Brush*)_brush);
        if (cell.Border is { } border)
        {
            DrawBorder(border);
        }
    }

    private void DrawBorder(LauncherSceneBorder border)
    {
        var line = ToRounded(border.Center, border.Radius);
        SetColor(border.Color);
        _context->DrawRoundedRectangle(&line, (ID2D1Brush*)_brush, (float)border.Thickness, null);
    }

    private void DrawLayer(UploadedLayer layer, PixelRect area)
    {
        if (layer.Source is not { } source)
        {
            return;
        }

        var bounds = source.Bounds;
        var (x, y) = (bounds.X - area.X, bounds.Y - area.Y);
        var to = ToRect(x, y, x + bounds.Width, y + bounds.Height);
        _context->DrawBitmap((ID2D1Bitmap*)layer.Bitmap, &to, 1,
            D2D1_INTERPOLATION_MODE.D2D1_INTERPOLATION_MODE_NEAREST_NEIGHBOR, null, null);
    }

    /// <summary>小さい影の画像を 9 つに分け、角はそのまま、辺は引き伸ばして貼る。</summary>
    private void DrawShadow(PixelRect panel, PixelRect area)
    {
        if (_shadowKey is not { } key || _shadow.Source is not { } source)
        {
            return;
        }

        var (halfWidth, halfHeight, _) = key;
        var margin = -source.Bounds.X;
        var (width, height) = (source.Bounds.Width, source.Bounds.Height);
        var left = panel.X - area.X + source.Bounds.X;
        var top = panel.Y - area.Y + source.Bounds.Y;
        var (right, bottom) = (left + panel.Width + 2 * margin, top + panel.Height + 2 * margin);
        ReadOnlySpan<int> sourceX = [0, margin + halfWidth, margin + halfWidth + 1, width];
        ReadOnlySpan<int> sourceY = [0, margin + halfHeight, margin + halfHeight + 1, height];
        ReadOnlySpan<int> targetX = [left, left + margin + halfWidth, right - margin - halfWidth, right];
        ReadOnlySpan<int> targetY = [top, top + margin + halfHeight, bottom - margin - halfHeight, bottom];
        for (var row = 0; row < 3; row++)
        {
            for (var column = 0; column < 3; column++)
            {
                // 中央は不透明なパネルに隠れる。
                if (row == 1 && column == 1)
                {
                    continue;
                }

                var from = ToRect(sourceX[column], sourceY[row], sourceX[column + 1], sourceY[row + 1]);
                var to = ToRect(targetX[column], targetY[row], targetX[column + 1], targetY[row + 1]);
                _context->DrawBitmap((ID2D1Bitmap*)_shadow.Bitmap, &to, 1,
                    D2D1_INTERPOLATION_MODE.D2D1_INTERPOLATION_MODE_NEAREST_NEIGHBOR, &from, null);
            }
        }
    }

    private void SetColor(OverlayColor color)
    {
        var value = ToColor(color);
        _brush->SetColor(&value);
    }

    private static D2D_RECT_F ToRect(double left, double top, double right, double bottom) =>
        new() { left = (float)left, top = (float)top, right = (float)right, bottom = (float)bottom };

    private static D2D1_ROUNDED_RECT ToRounded(SceneRect bounds, double radius) => new()
    {
        rect = ToRect(bounds.X, bounds.Y, bounds.X + bounds.Width, bounds.Y + bounds.Height),
        radiusX = (float)radius,
        radiusY = (float)radius,
    };

    // DXGI_FORMAT_B8G8R8A8_UNORM へ sRGB の値をそのまま書く。乗算は D2D に任せる。
    private static D2D1_COLOR_F ToColor(OverlayColor color) => new()
    {
        r = color.Red / 255f,
        g = color.Green / 255f,
        b = color.Blue / 255f,
        a = color.Alpha / 255f,
    };

    /// <summary>一つの矩形に対応するスワップチェーンと、その描画先。</summary>
    private sealed class Surface(PixelRect bounds)
    {
        internal IDXGISwapChain1* SwapChain;
        internal ID2D1Bitmap1* Bitmap;

        internal PixelRect Bounds { get; } = bounds;

        internal void Release()
        {
            DCompComPointer.Release(ref Bitmap);
            DCompComPointer.Release(ref SwapChain);
        }
    }

    /// <summary>転送済みの画像と、その元の層。</summary>
    private sealed class UploadedLayer
    {
        internal ID2D1Bitmap1* Bitmap;

        internal LauncherPanelLayer? Source { get; set; }

        internal void Release()
        {
            DCompComPointer.Release(ref Bitmap);
            Source = null;
        }
    }
}

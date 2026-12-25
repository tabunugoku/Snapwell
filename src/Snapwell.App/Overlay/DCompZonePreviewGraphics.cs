using System.Numerics;
using System.Runtime.InteropServices;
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

/// <summary>D3D11・Direct2D・DirectComposition のデバイスと、表示中のスワップチェーン。作ったスレッドだけで使う。</summary>
[SupportedOSPlatform("windows10.0.22000")]
internal sealed unsafe class DCompZonePreviewGraphics(HWND window) : IDisposable
{
    private ID3D11Device* _device;
    private ID3D11DeviceContext* _immediate;
    private IDXGIDevice* _dxgiDevice;
    private IDXGIFactory2* _dxgiFactory;
    private ID2D1Factory1* _factory;
    private ID2D1Device* _d2dDevice;
    private ID2D1DeviceContext* _context;
    private ID2D1SolidColorBrush* _brush;
    private ID2D1Effect* _shadow;
    private IDCompositionDevice* _composition;
    private IDCompositionTarget* _target;
    private IDCompositionVisual* _visual;
    private Surface? _shown;
    private Surface? _next;

    /// <summary>ソフトウェア描画（WARP）で動いているか。</summary>
    internal bool IsWarp { get; private set; }

    /// <summary>
    /// 画面に出ていないバッファーへ描く。矩形が変わったときは別のスワップチェーンに描き、<see cref="Commit"/> まで
    /// 画面に出さない。先にウィンドウを動かすと、古い絵が新しい位置に見えるため。
    /// </summary>
    internal void Draw(ZonePreviewScene scene)
    {
        if (_visual is null)
        {
            CreateDevices();
        }

        // 前の要求が途中で無効になると、切り替えなかったスワップチェーンが残る。
        _next?.Release();
        _next = null;
        if (_shown?.Bounds != scene.SurfaceBounds)
        {
            CreateSurface(scene.SurfaceBounds);
        }

        DrawScene(scene, (ID2D1Image*)(_next ?? _shown!).Bitmap);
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

    /// <summary>デバイスを作り直せば復帰できる失敗か。</summary>
    internal static bool IsDeviceLost(Exception exception)
    {
        var result = (HRESULT)exception.HResult;
        return result == HRESULT.D2DERR_RECREATE_TARGET || result == HRESULT.DXGI_ERROR_DEVICE_REMOVED ||
            result == HRESULT.DXGI_ERROR_DEVICE_RESET || result == HRESULT.DXGI_ERROR_DEVICE_HUNG ||
            result == HRESULT.DXGI_ERROR_DRIVER_INTERNAL_ERROR;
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
        DCompComPointer.Release(ref _shadow);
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

        // WARP の負荷のほとんどは影のぼかしなので、ソフトウェア描画では影を省く (docs/SPIKES.md §8)。
        if (!IsWarp)
        {
            fixed (ID2D1Effect** shadow = &_shadow)
            {
                _context->CreateEffect(PInvoke.CLSID_D2D1Shadow, shadow);
            }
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

    private void DrawScene(ZonePreviewScene scene, ID2D1Image* target)
    {
        var transparent = default(D2D1_COLOR_F);
        HRESULT result;
        _context->BeginDraw();
        try
        {
            _context->SetTarget(target);
            _context->Clear(&transparent);
            if (scene.Zone is { } zone)
            {
                DrawZone(zone, scene.DashLength, target);
            }

            if (scene.Prediction is { } prediction)
            {
                DrawPrediction(prediction, scene.LineThickness, scene.DashLength);
            }
        }
        finally
        {
            // BeginDraw と必ず対にする。ここで投げると描画中の例外が失われるので、結果は正常に終えたときだけ調べる。
            result = _context->EndDraw(null, null);
        }

        result.ThrowOnFailure();
    }

    private void DrawZone(ZonePreviewZone zone, double dashLength, ID2D1Image* target)
    {
        if (_shadow is not null)
        {
            DrawShadow(zone, target);
        }

        var fill = ToRounded(zone.Bounds, zone.CornerRadius);
        // 半透明の塗りに影が透けないよう、内側は影を塗りで置き換える。
        SetColor(zone.FillColor);
        _context->SetPrimitiveBlend(D2D1_PRIMITIVE_BLEND.D2D1_PRIMITIVE_BLEND_COPY);
        _context->FillRoundedRectangle(&fill, (ID2D1Brush*)_brush);
        _context->SetPrimitiveBlend(D2D1_PRIMITIVE_BLEND.D2D1_PRIMITIVE_BLEND_SOURCE_OVER);
        if (zone.BorderColor is { } color)
        {
            foreach (var side in zone.GetBorderSides())
            {
                DrawDashedLine(side.Start, side.End, side.Position, zone.BorderThickness, dashLength, color);
                DrawDashedCorner(side, zone, dashLength, color);
            }
        }
    }

    /// <summary>
    /// 区画の縁の影を描く。区画の全面をぼかすと、広い区画では中間の画像のメモリーがデバイスの解放後も
    /// ドライバーに残る (ARM64、Adreno X1-85 で確認)。角と幅 1 px の辺だけの小さい形をぼかし、辺を伸ばして貼る。
    /// </summary>
    private void DrawShadow(ZonePreviewZone zone, ID2D1Image* target)
    {
        var (bounds, shadow) = (zone.Bounds, zone.Shadow);
        // 角の丸みとぼかしの影響がなくなる所まで含めれば、残りの辺はどこでも同じ絵になる。
        var margin = (int)Math.Ceiling(3 * shadow.BlurDeviation);
        var corner = (int)Math.Ceiling(zone.CornerRadius) + margin;
        var halfWidth = Math.Min(corner, ((int)bounds.Width - 1) / 2);
        var halfHeight = Math.Min(corner, ((int)bounds.Height - 1) / 2);
        var (width, height) = (2 * halfWidth + 1, 2 * halfHeight + 1);

        ID2D1Bitmap1* patch = null;
        try
        {
            var properties = BitmapProperties(D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_TARGET);
            _context->CreateBitmap(new() { width = (uint)(width + 2 * margin), height = (uint)(height + 2 * margin) },
                null, 0, &properties, &patch);
            DrawBlurred(new(margin, margin, width, height), zone, (ID2D1Image*)patch);
            _context->SetTarget(target);

            var (x, y) = (bounds.X, bounds.Y + shadow.OffsetY);
            ReadOnlySpan<double> sourceX = [0, margin + halfWidth, margin + halfWidth + 1, width + 2 * margin];
            ReadOnlySpan<double> sourceY = [0, margin + halfHeight, margin + halfHeight + 1, height + 2 * margin];
            ReadOnlySpan<double> targetX =
                [x - margin, x + halfWidth, x + bounds.Width - halfWidth, x + bounds.Width + margin];
            ReadOnlySpan<double> targetY =
                [y - margin, y + halfHeight, y + bounds.Height - halfHeight, y + bounds.Height + margin];
            for (var row = 0; row < 3; row++)
            {
                for (var column = 0; column < 3; column++)
                {
                    // 中央は区画の塗りで置き換わる。
                    if (row == 1 && column == 1)
                    {
                        continue;
                    }

                    var from = ToRect(sourceX[column], sourceY[row], sourceX[column + 1], sourceY[row + 1]);
                    var to = ToRect(targetX[column], targetY[row], targetX[column + 1], targetY[row + 1]);
                    _context->DrawBitmap((ID2D1Bitmap*)patch, &to, 1,
                        D2D1_INTERPOLATION_MODE.D2D1_INTERPOLATION_MODE_NEAREST_NEIGHBOR, &from, null);
                }
            }
        }
        finally
        {
            DCompComPointer.Release(ref patch);
        }
    }

    /// <summary>区画と同じ角丸の影を、ぼかして描画先に置く。</summary>
    private void DrawBlurred(SceneRect shape, ZonePreviewZone zone, ID2D1Image* target)
    {
        ID2D1CommandList* silhouette = null;
        ID2D1Image* blurred = null;
        try
        {
            _context->CreateCommandList(&silhouette);
            _context->SetTarget((ID2D1Image*)silhouette);
            SetColor(new(0, 0, 0, 255));
            var rounded = ToRounded(shape, zone.CornerRadius);
            _context->FillRoundedRectangle(&rounded, (ID2D1Brush*)_brush);
            _context->SetTarget(target);
            silhouette->Close();

            var deviation = (float)zone.Shadow.BlurDeviation;
            _shadow->SetValue((uint)D2D1_SHADOW_PROP.D2D1_SHADOW_PROP_BLUR_STANDARD_DEVIATION,
                D2D1_PROPERTY_TYPE.D2D1_PROPERTY_TYPE_UNKNOWN, (byte*)&deviation, sizeof(float));
            var color = ToColor(zone.Shadow.Color);
            var vector = new Vector4(color.r, color.g, color.b, color.a);
            _shadow->SetValue((uint)D2D1_SHADOW_PROP.D2D1_SHADOW_PROP_COLOR,
                D2D1_PROPERTY_TYPE.D2D1_PROPERTY_TYPE_UNKNOWN,
                MemoryMarshal.AsBytes(new ReadOnlySpan<Vector4>(in vector)));
            _shadow->SetInput(0, (ID2D1Image*)silhouette, true);
            _shadow->GetOutput(&blurred);
            var transparent = default(D2D1_COLOR_F);
            _context->Clear(&transparent);
            _context->DrawImage(blurred, null, null, D2D1_INTERPOLATION_MODE.D2D1_INTERPOLATION_MODE_LINEAR,
                D2D1_COMPOSITE_MODE.D2D1_COMPOSITE_MODE_SOURCE_OVER);
        }
        finally
        {
            _shadow->SetInput(0, null, true);
            DCompComPointer.Release(ref blurred);
            DCompComPointer.Release(ref silhouette);
        }
    }

    private void DrawPrediction(ZonePreviewPrediction prediction, double thickness, double dashLength)
    {
        if (prediction.HasLine)
        {
            DrawDashedLine(prediction.Start, prediction.End, 0, thickness, dashLength, prediction.LineColor);
        }

        var radius = (float)prediction.PointRadius;
        var point = new D2D1_ELLIPSE { point = ToPoint(prediction.PointCenter), radiusX = radius, radiusY = radius };
        SetColor(prediction.PointColor);
        _context->FillEllipse(&point, (ID2D1Brush*)_brush);
    }

    /// <summary>
    /// 破線を、折り返すグラデーションで塗った 1 本の線として描く。破線のスタイルで広い画面の枠を描くと、
    /// 図形の数に応じてドライバーが約 64 MB を確保し、デバイスを解放しても戻らない (ARM64、Adreno X1-85 で確認)。
    /// </summary>
    private void DrawDashedLine(Vec2 start, Vec2 end, double position, double thickness, double dashLength,
        OverlayColor color)
    {
        var length = (end - start).Length;
        if (length <= 0)
        {
            return;
        }

        var direction = (end - start) * (1 / length);
        var origin = start - direction * (position % (2 * dashLength));
        var painted = ToColor(color);
        var blank = painted with { a = 0 };
        var stops = stackalloc D2D1_GRADIENT_STOP[]
        {
            new() { position = 0, color = painted },
            new() { position = 0.5f, color = painted },
            new() { position = 0.5f, color = blank },
            new() { position = 1, color = blank },
        };
        var properties = new D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES
        {
            startPoint = ToPoint(origin),
            endPoint = ToPoint(origin + direction * (2 * dashLength)),
        };
        ID2D1GradientStopCollection* collection = null;
        ID2D1LinearGradientBrush* brush = null;
        try
        {
            ((ID2D1RenderTarget*)_context)->CreateGradientStopCollection(stops, 4, D2D1_GAMMA.D2D1_GAMMA_2_2,
                D2D1_EXTEND_MODE.D2D1_EXTEND_MODE_WRAP, &collection);
            _context->CreateLinearGradientBrush(&properties, null, collection, &brush);
            _context->DrawLine(ToPoint(start), ToPoint(end), (ID2D1Brush*)brush, (float)thickness, null);
        }
        finally
        {
            DCompComPointer.Release(ref brush);
            DCompComPointer.Release(ref collection);
        }
    }

    /// <summary>角の円弧を破線で描く。短いので、図形の数は区画の広さによらない。</summary>
    private void DrawDashedCorner(ZonePreviewBorderSide side, ZonePreviewZone zone, double dashLength,
        OverlayColor color)
    {
        var radius = (float)zone.BorderRadius;
        if (radius <= 0)
        {
            return;
        }

        // 位相は外周の長さで決まる。D2D は線の中心の長さで測るので、半径の比で縮める。
        // 破線の長さは、線幅に対する倍率で渡す。
        var unit = zone.BorderRadius / zone.CornerRadius / zone.BorderThickness;
        var properties = new D2D1_STROKE_STYLE_PROPERTIES
        {
            startCap = D2D1_CAP_STYLE.D2D1_CAP_STYLE_FLAT,
            endCap = D2D1_CAP_STYLE.D2D1_CAP_STYLE_FLAT,
            dashCap = D2D1_CAP_STYLE.D2D1_CAP_STYLE_FLAT,
            miterLimit = 10,
            dashStyle = D2D1_DASH_STYLE.D2D1_DASH_STYLE_CUSTOM,
            dashOffset = (float)(side.CornerPosition % (2 * dashLength) * unit),
        };
        var dash = (float)(dashLength * unit);
        var dashes = stackalloc float[] { dash, dash };
        var arc = new D2D1_ARC_SEGMENT
        {
            point = ToPoint(side.CornerEnd),
            size = new() { width = radius, height = radius },
            sweepDirection = D2D1_SWEEP_DIRECTION.D2D1_SWEEP_DIRECTION_CLOCKWISE,
        };
        ID2D1PathGeometry1* path = null;
        ID2D1GeometrySink* sink = null;
        ID2D1StrokeStyle* style = null;
        try
        {
            _factory->CreatePathGeometry(&path);
            path->Open(&sink);
            sink->BeginFigure(ToPoint(side.End), D2D1_FIGURE_BEGIN.D2D1_FIGURE_BEGIN_HOLLOW);
            sink->AddArc(&arc);
            sink->EndFigure(D2D1_FIGURE_END.D2D1_FIGURE_END_OPEN);
            sink->Close();
            _factory->CreateStrokeStyle(&properties, dashes, 2, &style);
            SetColor(color);
            _context->DrawGeometry((ID2D1Geometry*)path, (ID2D1Brush*)_brush, (float)zone.BorderThickness, style);
        }
        finally
        {
            DCompComPointer.Release(ref style);
            DCompComPointer.Release(ref sink);
            DCompComPointer.Release(ref path);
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

    private static D2D_POINT_2F ToPoint(Vec2 value) => new() { x = (float)value.X, y = (float)value.Y };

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
}

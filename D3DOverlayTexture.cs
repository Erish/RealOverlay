// =====================================================================
// D3DOverlayTexture.cs — D3D11共有テクスチャによるオーバーレイ提示
//
// 【役割】
//   描画済みビットマップ（BGRAピクセル列）をD3D11の共有テクスチャへ
//   アップロードし、SetOverlayTexture() でSteamVRオーバーレイに提示する。
//
// 【他ファイルとの関係】
//   - VrControlPanel.cs : 呼び出し側。グリーンバック用とダッシュボード用の
//                         2インスタンスを持ち、UploadSurface() から
//                         Upload() を呼ぶ。false が返ったら
//                         SetOverlayRaw() へフォールバックする。
//   - InputActions.cs   : 診断ログ Log() の定義元（MainWindow.Log）。
//
// 【なぜ共有テクスチャか】
//   コンポジタが共有テクスチャを毎フレーム読むため、ホバー表示や
//   スライダー値のような連続更新でもチラつかない
//   （OVR Advanced Settings 等と同じ提示方式）。
//   対する SetOverlayRaw() は書き込むたびにチラつき、さらに
//   1プロセスあたり約200回でSteamVRが受け付けなくなる制限がある。
//   そのためRaw経路はフォールバック専用で、呼び出し側では
//   同一内容の再送回避・スロットリング・ドラッグ中の遅延送出といった
//   抑制策が前提になっている。D3D経路ではその抑制は不要。
//
// 【壊しやすい不変条件】
//   - Texture_t.eType は必ず DXGISharedHandle。DirectX と誤ると
//     コンポジタが共有ハンドルの値をテクスチャポインタとして参照し、
//     起動時クラッシュした過去の不具合がある（Upload() 内コメント参照）。
//   - ピクセル形式は B8G8R8A8（BGRA）。呼び出し側のバイト列もBGRAで、
//     Rawフォールバック時だけ呼び出し側がRGBAへ入れ替えている。
//   - Upload() が一度でも false を返すと、呼び出し側はRaw経路に固定し
//     以後D3Dを試さない（再接続でリセットされるまで戻らない）。
//     一時的な失敗でも戻れない点に注意。
// =====================================================================
using System;
using Valve.VR;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace RealOverlay;

/// <summary>
/// D3D11共有テクスチャを裏付けとするオーバーレイテクスチャ。
/// OVR Advanced Settings 等と同じ提示方式で、コンポジタが共有テクスチャを
/// 毎フレーム読むため、ホバー表示やスライダー値のような内容更新でも
/// チラつかない。対する SetOverlayRaw() は書き込むたびにチラつき、
/// 1プロセスあたり約200回でSteamVRが受け付けなくなる。
/// </summary>
internal sealed class D3DOverlayTexture : IDisposable
{
    // D3Dデバイスとコンテキストは全インスタンス共有（グリーンバック用／
    // ダッシュボード用で1つ）。Dispose() でも破棄しない。
    private static ID3D11Device? _device;
    private static ID3D11DeviceContext? _context;
    // デバイス作成に一度失敗したら以後再試行しないラッチ。
    // 失敗環境で毎回作成を試みてティックを重くしないためで、
    // その場合はRawフォールバックに任せる。
    private static bool _deviceFailed;

    private ID3D11Texture2D? _texture;  // コンポジタへ渡す共有テクスチャ
    private ID3D11Texture2D? _staging;  // CPUから書くための中継テクスチャ
    private bool _loggedFirstUpload;    // 初回アップロードだけ段階ログを出すため
    private IntPtr _sharedHandle;       // _texture のDXGI共有ハンドル
    private int _width;                 // 現在のテクスチャサイズ。変化したら作り直す
    private int _height;

    /// <summary>共有テクスチャが作成済みかどうか。</summary>
    public bool Available => _texture != null;

    /// <summary>
    /// D3D11デバイスを（未作成なら）作成する。BgraSupport は
    /// B8G8R8A8 形式のテクスチャを使うために必須。作成に失敗したら
    /// _deviceFailed を立てて以後再試行せず、false を返す。
    /// </summary>
    private static bool EnsureDevice()
    {
        if (_device != null) return true;
        if (_deviceFailed) return false;
        try
        {
            MainWindow.Log("d3d: creating device");
            _device = D3D11.D3D11CreateDevice(
                DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                FeatureLevel.Level_11_0);
            _context = _device.ImmediateContext;
            MainWindow.Log("d3d: device created");
            return true;
        }
        catch (Exception ex)
        {
            MainWindow.Log($"d3d: device creation failed: {ex.GetType().Name}: {ex.Message}");
            _deviceFailed = true;
            return false;
        }
    }

    /// <summary>
    /// BGRAピクセル列（1ピクセル4バイト、行の詰め物なし）を共有
    /// テクスチャへアップロードし、オーバーレイへ提示する。
    /// サイズが前回と違う場合はテクスチャを作り直す。
    /// D3Dが使えない／失敗した場合は false を返し、呼び出し側が
    /// SetOverlayRaw() にフォールバックする。
    /// </summary>
    public bool Upload(ulong overlayHandle, byte[] bgra, int width, int height)
    {
        if (!EnsureDevice()) return false;
        try
        {
            // 初回、またはサイズ変更時（設定UIの表示切替で高さが変わる等）は
            // ステージングと共有テクスチャの両方を作り直す。
            if (_texture == null || _width != width || _height != height)
            {
                MainWindow.Log($"d3d: creating shared texture {width}x{height}");
                _texture?.Dispose();
                _staging?.Dispose();
                // ステージング: CPUから書き込める中継用。バインド先なし。
                // 形式は本体と同じ B8G8R8A8 で揃える（CopyResource の前提）。
                _staging = _device!.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging,
                    BindFlags = BindFlags.None,
                    CPUAccessFlags = CpuAccessFlags.Write,
                    MiscFlags = ResourceOptionFlags.None
                });
                // 共有テクスチャ: コンポジタが読む本体。
                // ResourceOptionFlags.Shared がないと共有ハンドルを取得できない。
                _texture = _device!.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource,
                    CPUAccessFlags = CpuAccessFlags.None,
                    MiscFlags = ResourceOptionFlags.Shared
                });
                // DXGIリソース経由で共有ハンドルを取り出す。このハンドル値を
                // Texture_t に載せてコンポジタへ渡す。
                using var resource = _texture.QueryInterface<IDXGIResource>();
                _sharedHandle = resource.SharedHandle;
                _width = width;
                _height = height;
                MainWindow.Log($"d3d: shared handle={_sharedHandle}");
                if (_sharedHandle == IntPtr.Zero) return false;
            }

            // 初回だけ各段階をログに残し、クラッシュ時にどこまで進んだか
            // 特定できるようにする（2回目以降はログを汚さない）。
            bool trace = !_loggedFirstUpload;
            if (trace) MainWindow.Log("d3d: mapping staging texture");
            // ステージングへ行ごとにコピーする。マップ先の RowPitch は
            // width*4 と一致するとは限らない（アライメントで広がる）ため、
            // 一括コピーに置き換えてはいけない。
            var mapped = _context!.Map(_staging!, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None);
            try
            {
                for (int y = 0; y < height; y++)
                    System.Runtime.InteropServices.Marshal.Copy(
                        bgra, y * width * 4,
                        mapped.DataPointer + y * (int)mapped.RowPitch, width * 4);
            }
            finally
            {
                _context.Unmap(_staging!, 0);
            }
            if (trace) MainWindow.Log("d3d: copying staging to shared texture");
            // ステージングから共有テクスチャへGPUコピーし、Flush で
            // コンポジタが読む前にコマンドを送り出す。
            _context.CopyResource(_texture, _staging);
            _context.Flush();

            var texture = new Texture_t
            {
                // ★最重要: eType は DXGISharedHandle でなければならない。
                // DirectX は「ID3D11Texture2D* ポインタを渡す」意味であり、
                // DXGI共有ハンドルを DirectX と誤って渡すと、コンポジタが
                // ハンドルの値をポインタとして参照してクラッシュする。
                // 実際に v0.4.0〜v0.4.3 がこの誤りで起動時クラッシュした。
                // 「DirectXの方が自然に見える」からといって戻さないこと。
                handle = _sharedHandle,
                eType = ETextureType.DXGISharedHandle,
                eColorSpace = EColorSpace.Gamma
            };
            if (trace) MainWindow.Log("d3d: calling SetOverlayTexture");
            // 内容を更新するたびに再バインドして提示する（同一ハンドルでも
            // 省略しない現行方式）。エラー時は false を返してRawへ落とす。
            var err = OpenVR.Overlay.SetOverlayTexture(overlayHandle, ref texture);
            if (trace) MainWindow.Log($"d3d: SetOverlayTexture -> {err}");
            _loggedFirstUpload = true;
            if (err != EVROverlayError.None)
                MainWindow.Log($"d3d: SetOverlayTexture -> {err}");
            return err == EVROverlayError.None;
        }
        // 例外はここで止めて false を返し、Rawフォールバックに任せる。
        // VRティック側へ例外を伝播させない。
        catch (Exception ex)
        {
            MainWindow.Log($"d3d: upload failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// このインスタンスのテクスチャ類を破棄する。デバイス／コンテキストは
    /// 全インスタンス共有のため破棄せず、再接続時も再利用する。
    /// 次回 Upload() でテクスチャは作り直される。
    /// </summary>
    public void Dispose()
    {
        _texture?.Dispose();
        _texture = null;
        _staging?.Dispose();
        _staging = null;
        _sharedHandle = IntPtr.Zero;
        _width = _height = 0;
    }
}

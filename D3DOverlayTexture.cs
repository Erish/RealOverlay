using System;
using Valve.VR;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace RealOverlay;

/// <summary>
/// Overlay texture backed by a D3D11 shared texture, the way OVR Advanced
/// Settings and similar overlays present: the compositor reads the shared
/// texture every frame, so content updates (hover, slider values) are
/// flicker-free. SetOverlayRaw, by contrast, blinks on every write and
/// SteamVR stops accepting it after roughly 200 calls per process.
/// </summary>
internal sealed class D3DOverlayTexture : IDisposable
{
    private static ID3D11Device? _device;
    private static ID3D11DeviceContext? _context;
    private static bool _deviceFailed;

    private ID3D11Texture2D? _texture;
    private ID3D11Texture2D? _staging;
    private bool _loggedFirstUpload;
    private IntPtr _sharedHandle;
    private int _width;
    private int _height;

    public bool Available => _texture != null;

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
    /// Uploads BGRA pixels and (re)binds the shared texture to the overlay.
    /// Returns false when D3D is unavailable so the caller can fall back to
    /// SetOverlayRaw.
    /// </summary>
    public bool Upload(ulong overlayHandle, byte[] bgra, int width, int height)
    {
        if (!EnsureDevice()) return false;
        try
        {
            if (_texture == null || _width != width || _height != height)
            {
                MainWindow.Log($"d3d: creating shared texture {width}x{height}");
                _texture?.Dispose();
                _staging?.Dispose();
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
                using var resource = _texture.QueryInterface<IDXGIResource>();
                _sharedHandle = resource.SharedHandle;
                _width = width;
                _height = height;
                MainWindow.Log($"d3d: shared handle={_sharedHandle}");
                if (_sharedHandle == IntPtr.Zero) return false;
            }

            bool trace = !_loggedFirstUpload;
            if (trace) MainWindow.Log("d3d: mapping staging texture");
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
            _context.CopyResource(_texture, _staging);
            _context.Flush();

            var texture = new Texture_t
            {
                // DirectX would mean an ID3D11Texture2D* pointer; a DXGI
                // shared handle must be tagged DXGISharedHandle or the
                // compositor dereferences it as a pointer and crashes.
                handle = _sharedHandle,
                eType = ETextureType.DXGISharedHandle,
                eColorSpace = EColorSpace.Gamma
            };
            if (trace) MainWindow.Log("d3d: calling SetOverlayTexture");
            var err = OpenVR.Overlay.SetOverlayTexture(overlayHandle, ref texture);
            if (trace) MainWindow.Log($"d3d: SetOverlayTexture -> {err}");
            _loggedFirstUpload = true;
            if (err != EVROverlayError.None)
                MainWindow.Log($"d3d: SetOverlayTexture -> {err}");
            return err == EVROverlayError.None;
        }
        catch (Exception ex)
        {
            MainWindow.Log($"d3d: upload failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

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

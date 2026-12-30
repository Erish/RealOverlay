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
            MainForm.Log("d3d: creating device");
            _device = D3D11.D3D11CreateDevice(
                DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                FeatureLevel.Level_11_0);
            _context = _device.ImmediateContext;
            MainForm.Log("d3d: device created");
            return true;
        }
        catch (Exception ex)
        {
            MainForm.Log($"d3d: device creation failed: {ex.GetType().Name}: {ex.Message}");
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
                MainForm.Log($"d3d: creating shared texture {width}x{height}");
                _texture?.Dispose();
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
                MainForm.Log($"d3d: shared handle={_sharedHandle}");
                if (_sharedHandle == IntPtr.Zero) return false;
            }

            var pinned = System.Runtime.InteropServices.GCHandle.Alloc(
                bgra, System.Runtime.InteropServices.GCHandleType.Pinned);
            try
            {
                var mapped = new MappedSubresource(
                    pinned.AddrOfPinnedObject(), (uint)(width * 4), 0);
                _context!.UpdateSubresource(mapped, _texture, 0);
            }
            finally
            {
                pinned.Free();
            }
            _context!.Flush();

            var texture = new Texture_t
            {
                handle = _sharedHandle,
                eType = ETextureType.DirectX,
                eColorSpace = EColorSpace.Gamma
            };
            var err = OpenVR.Overlay.SetOverlayTexture(overlayHandle, ref texture);
            if (err != EVROverlayError.None)
                MainForm.Log($"d3d: SetOverlayTexture -> {err}");
            return err == EVROverlayError.None;
        }
        catch (Exception ex)
        {
            MainForm.Log($"d3d: upload failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    public void Dispose()
    {
        _texture?.Dispose();
        _texture = null;
        _sharedHandle = IntPtr.Zero;
        _width = _height = 0;
    }
}

using System.Runtime.InteropServices;
using QARecorder.Core;
using QARecorder.Core.Video;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using Windows.Foundation.Metadata;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.Windows.Windows;
using IDirect3DDxgiInterfaceAccess = TerraFX.Interop.WinRT.IDirect3DDxgiInterfaceAccess;
using IGraphicsCaptureItemInterop = TerraFX.Interop.WinRT.IGraphicsCaptureItemInterop;
using IInspectable = TerraFX.Interop.WinRT.IInspectable;
using WinRTInterop = TerraFX.Interop.WinRT.WinRT;

namespace QARecorder.Win;

/// <summary>The screen can no longer be captured the way it was asked: monitor gone, resolution changed.</summary>
public sealed class CaptureStoppedException(string message) : Exception(message);

/// <summary>
/// Captures one monitor with Windows.Graphics.Capture and hands out pictures ready for the encoder.
///
/// Windows composes the monitor into a texture on the graphics card and only when something on
/// screen changed. Every such picture is taken from Windows the moment it arrives and the newest
/// one is kept; <see cref="TryCapture"/> copies its wanted area into main memory and converts it
/// (scaling, BT.709) into an <see cref="Nv12Frame"/>.
///
/// Taking pictures at once matters. Windows has only a few textures to hand them out in, and
/// while all are waiting for us it drops what it composes next. Looking in only ten times a
/// second would then give stale pictures, and the last change before the screen went still
/// (the last typed letter) would be missing until something else moved.
///
/// Our own windows are kept out of the picture by the windows themselves (display affinity),
/// not here. On Windows 10 the system draws a yellow border around a captured monitor; Windows 11
/// lets us turn it off.
///
/// Create, use and dispose on one thread. Windows delivers pictures on a thread of its own;
/// that side touches only the newest-picture slot, under a lock.
/// </summary>
internal sealed unsafe class ScreenCapture : IDisposable
{
    // One picture being converted, one waiting in the slot, one for Windows to compose into.
    private const int FramePoolSize = 3;

    private readonly PixelRect? area;
    private readonly int outputWidth;
    private readonly int outputHeight;
    private readonly BgraToNv12Converter converter = new();

    private ID3D11Device* device;
    private ID3D11DeviceContext* context;
    private ID3D11Texture2D* staging;
    private (uint Width, uint Height) stagingSize;

    private IDirect3DDevice? winrtDevice;
    private GraphicsCaptureItem? item;
    private Direct3D11CaptureFramePool? pool;
    private GraphicsCaptureSession? session;
    private SizeInt32 poolSize;
    private volatile bool closed;

    private readonly Lock frameGate = new();
    // Guarded by frameGate.
    private Direct3D11CaptureFrame? latest;
    private Exception? deliveryError;
    private bool disposed;

    /// <summary>The monitor was disconnected or the system ended the capture.</summary>
    public bool IsClosed => closed;

    /// <summary>How the capture was set up; for diagnostics.</summary>
    public string Description { get; private set; } = "";

    /// <param name="area"><c>null</c> records the whole monitor, whatever its resolution becomes.</param>
    public ScreenCapture(DisplayInfo display, PixelRect? area, int outputWidth, int outputHeight, bool showsCursor)
    {
        this.area = area;
        this.outputWidth = outputWidth;
        this.outputHeight = outputHeight;
        try
        {
            if (!GraphicsCaptureSession.IsSupported())
            {
                throw new NotSupportedException("Эта версия Windows не умеет записывать экран. Нужна Windows 10 версии 2004 или новее.");
            }
            CreateDevice();
            item = CreateItem(display.Handle);
            item.Closed += (_, _) => closed = true;
            poolSize = item.Size;
            pool = Direct3D11CaptureFramePool.CreateFreeThreaded(winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized,
                                                                 FramePoolSize, poolSize);
            pool.FrameArrived += OnFrameArrived;
            session = pool.CreateCaptureSession(item);
            var cursor = TrySet(() => session.IsCursorCaptureEnabled = showsCursor);
            var border = "рамка Windows остаётся";
            if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
            {
                // Windows 11. Asking first is what makes the setting take effect.
                TrySet(() => GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless).AsTask().Wait(2000));
                if (TrySet(() => session.IsBorderRequired = false)) border = "без рамки Windows";
            }
            session.StartCapture();
            Description += $"; монитор {poolSize.Width}×{poolSize.Height}; курсор {(cursor ? (showsCursor ? "виден" : "скрыт") : "как решит Windows")}; {border}";
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// The newest picture of the screen, or <c>null</c> if nothing changed since the last call.
    /// <paramref name="time"/> is when Windows composed it (the system's monotonic clock).
    /// </summary>
    public Nv12Frame? TryCapture(out TimeSpan time)
    {
        time = default;
        if (pool is null || winrtDevice is null) return null;

        Direct3D11CaptureFrame? newest;
        lock (frameGate)
        {
            if (deliveryError is { } error)
            {
                deliveryError = null;
                throw new CaptureStoppedException($"Windows перестала отдавать изображение экрана: {error.Message}");
            }
            newest = latest;
            latest = null;
        }
        if (newest is null) return null;

        using (newest)
        {
            var size = newest.ContentSize;
            if (size.Width != poolSize.Width || size.Height != poolSize.Height)
            {
                // The resolution changed. Textures of the new size come with the next picture.
                if (size.Width < 1 || size.Height < 1) return null;
                poolSize = size;
                pool.Recreate(winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, FramePoolSize, size);
                return null;
            }
            time = newest.SystemRelativeTime;

            ID3D11Texture2D* texture = GetTexture(newest.Surface);
            try
            {
                D3D11_TEXTURE2D_DESC description;
                texture->GetDesc(&description);
                var available = new PixelRect(0, 0, (int)Math.Min(description.Width, (uint)size.Width),
                                              (int)Math.Min(description.Height, (uint)size.Height));
                var source = area ?? available;
                if (source.X < 0 || source.Y < 0 || source.Width < 2 || source.Height < 2
                    || source.X + source.Width > available.Width || source.Y + source.Height > available.Height)
                {
                    throw new CaptureStoppedException(
                        $"Область записи не помещается на экране: разрешение монитора стало {available.Width}×{available.Height}.");
                }
                return Convert(texture, source);
            }
            finally
            {
                texture->Release();
            }
        }
    }

    /// <summary>Runs on a thread of Windows whenever a new picture of the screen is ready.</summary>
    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        lock (frameGate)
        {
            if (disposed) return;
            try
            {
                while (sender.TryGetNextFrame() is { } next)
                {
                    latest?.Dispose();
                    latest = next;
                }
            }
            catch (Exception error)
            {
                // Graphics driver restarted, capture torn down: reported by the next TryCapture.
                deliveryError = error;
            }
        }
    }

    public void Dispose()
    {
        Direct3D11CaptureFrame? waiting;
        lock (frameGate)
        {
            disposed = true;
            waiting = latest;
            latest = null;
        }
        if (pool is { } framePool) TrySet(() => framePool.FrameArrived -= OnFrameArrived);
        // The session first: it stops Windows from writing into the textures we are about to free.
        TrySet(() => session?.Dispose());
        TrySet(() => waiting?.Dispose());
        TrySet(() => pool?.Dispose());
        session = null;
        pool = null;
        item = null;
        TrySet(() => (winrtDevice as IDisposable)?.Dispose());
        winrtDevice = null;
        Native.Release(ref staging);
        Native.Release(ref context);
        Native.Release(ref device);
    }

    private Nv12Frame Convert(ID3D11Texture2D* texture, PixelRect source)
    {
        EnsureStaging((uint)source.Width, (uint)source.Height);
        var box = new D3D11_BOX
        {
            left = (uint)source.X, top = (uint)source.Y, front = 0,
            right = (uint)(source.X + source.Width), bottom = (uint)(source.Y + source.Height), back = 1,
        };
        context->CopySubresourceRegion((ID3D11Resource*)staging, 0, 0, 0, 0, (ID3D11Resource*)texture, 0, &box);

        D3D11_MAPPED_SUBRESOURCE mapped;
        Native.Check(context->Map((ID3D11Resource*)staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped),
                     "Не удалось получить изображение экрана от видеокарты");
        var frame = Nv12Frame.Rent(outputWidth, outputHeight);
        try
        {
            converter.Convert((byte*)mapped.pData, (int)mapped.RowPitch, source.Width, source.Height, frame);
            return frame;
        }
        catch
        {
            frame.Dispose();
            throw;
        }
        finally
        {
            context->Unmap((ID3D11Resource*)staging, 0);
        }
    }

    /// <summary>A texture in main-memory reach, the size of the recorded area.</summary>
    private void EnsureStaging(uint width, uint height)
    {
        if (staging is not null && stagingSize == (width, height)) return;
        Native.Release(ref staging);
        var description = new D3D11_TEXTURE2D_DESC
        {
            Width = width, Height = height, MipLevels = 1, ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            BindFlags = 0,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
            MiscFlags = 0,
        };
        ID3D11Texture2D* created = null;
        Native.Check(device->CreateTexture2D(&description, null, &created), "Не удалось выделить память видеокарты для кадра");
        staging = created;
        stagingSize = (width, height);
    }

    private void CreateDevice()
    {
        ID3D11Device* createdDevice = null;
        ID3D11DeviceContext* createdContext = null;
        const uint Flags = (uint)D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT;
        var result = D3D11CreateDevice(null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE, HMODULE.NULL, Flags, null, 0,
                                       D3D11.D3D11_SDK_VERSION, &createdDevice, null, &createdContext);
        Description = "видеокарта";
        if (result.FAILED)
        {
            // No usable graphics card (a virtual machine, a remote session): the software renderer does the job.
            result = D3D11CreateDevice(null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP, HMODULE.NULL, Flags, null, 0,
                                       D3D11.D3D11_SDK_VERSION, &createdDevice, null, &createdContext);
            Description = "программная отрисовка (WARP)";
        }
        Native.Check(result, "Не удалось подключиться к видеокарте (Direct3D 11)");
        device = createdDevice;
        context = createdContext;

        // Windows fills the capture textures from its own threads through this same device.
        ID3D11Multithread* multithread = null;
        if (context->QueryInterface(__uuidof<ID3D11Multithread>(), (void**)&multithread).SUCCEEDED)
        {
            multithread->SetMultithreadProtected(BOOL.TRUE);
            multithread->Release();
        }

        IDXGIDevice* dxgiDevice = null;
        Native.Check(device->QueryInterface(__uuidof<IDXGIDevice>(), (void**)&dxgiDevice), "Не удалось подключиться к видеокарте (DXGI)");
        try
        {
            IInspectable* inspectable = null;
            Native.Check(WinRTInterop.CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, &inspectable),
                         "Не удалось подготовить видеокарту для записи экрана");
            try
            {
                winrtDevice = global::WinRT.MarshalInterface<IDirect3DDevice>.FromAbi((nint)inspectable);
            }
            finally
            {
                inspectable->Release();
            }
        }
        finally
        {
            dxgiDevice->Release();
        }
    }

    // The bindings mark the two interop interfaces below as "Windows 10 21H1+", after the SDK
    // they were generated from. Both have been in Windows since version 1803.
#pragma warning disable CA1416

    /// <summary>A capture source for a monitor: desktop programs get it through a COM side door.</summary>
    private static GraphicsCaptureItem CreateItem(nint monitor)
    {
        const string ClassName = "Windows.Graphics.Capture.GraphicsCaptureItem";
        IGraphicsCaptureItemInterop* factory = null;
        fixed (char* name = ClassName)
        {
            TerraFX.Interop.WinRT.HSTRING classId;
            Native.Check(WinRTInterop.WindowsCreateString(name, (uint)ClassName.Length, &classId), "Не удалось обратиться к службе записи экрана");
            try
            {
                Native.Check(WinRTInterop.RoGetActivationFactory(classId, __uuidof<IGraphicsCaptureItemInterop>(), (void**)&factory),
                             "Служба записи экрана Windows недоступна");
            }
            finally
            {
                WinRTInterop.WindowsDeleteString(classId);
            }
        }
        try
        {
            // IGraphicsCaptureItem, the default interface of the object we want back.
            var itemInterface = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
            void* raw = null;
            Native.Check(factory->CreateForMonitor((HMONITOR)monitor, &itemInterface, &raw),
                         "Windows не разрешила записывать этот монитор");
            try
            {
                return GraphicsCaptureItem.FromAbi((nint)raw);
            }
            finally
            {
                Marshal.Release((nint)raw);
            }
        }
        finally
        {
            factory->Release();
        }
    }

    /// <summary>The Direct3D texture behind a captured frame.</summary>
    private static ID3D11Texture2D* GetTexture(IDirect3DSurface surface)
    {
        var unknown = global::WinRT.MarshalInterface<IDirect3DSurface>.FromManaged(surface);
        try
        {
            IDirect3DDxgiInterfaceAccess* access = null;
            Native.Check(((IUnknown*)unknown)->QueryInterface(__uuidof<IDirect3DDxgiInterfaceAccess>(), (void**)&access),
                         "Не удалось получить кадр экрана");
            try
            {
                ID3D11Texture2D* texture = null;
                Native.Check(access->GetInterface(__uuidof<ID3D11Texture2D>(), (void**)&texture), "Не удалось получить кадр экрана");
                return texture;
            }
            finally
            {
                access->Release();
            }
        }
        finally
        {
            Marshal.Release(unknown);
        }
    }

#pragma warning restore CA1416

    /// <summary>Optional settings and cleanup must not break the capture if a Windows build lacks them.</summary>
    private static bool TrySet(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

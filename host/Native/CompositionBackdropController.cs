using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AppleMusicLyrics.Services;
using Windows.Foundation;
using Windows.Graphics.Effects;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;

namespace AppleMusicLyrics.Native;

/// <summary>
/// v1.6.1 Hardware-Accelerated Continuous Backdrop Blur Engine powered by Windows.UI.Composition
/// (Compositor + CreateHostBackdropBrush + Direct2D CLSID_D2D1GaussianBlur via zero-dependency
/// IGraphicsEffectD2D1Interop COM vtable).
///
/// Key properties:
///   - Zero external NuGet dependencies (0 KB bloat, 100% compatible with PublishSingleFile).
///   - Single long-lived Compositor / DesktopWindowTarget / CompositionEffectBrush created ONCE
///     per main lyrics window (zero WinRT GC finalizer churn!).
///   - Smooth, cliff-free 0% -> 100% continuous blur transition driven on the GPU via
///     `blurVisual.Opacity` (0.0 -> 1.0 seamless ramp across 0%..35%) + `Blur.BlurAmount`
///     (0.0px -> 36.0px continuous Gaussian radius, safely below Windows DWM's ~50px cap).
///   - Cleanly hides the blur visual in Normal / Clear / Opaque modes without ever changing
///     SetWindowCompositionAttribute at runtime (zero flicker, zero black-screen regressions).
/// </summary>
public sealed class CompositionBackdropController : IDisposable
{
    private static readonly Guid IID_ICompositorDesktopInterop = new("29E691FA-4567-4DCA-B319-D0F207EB6807");

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int dwSize;
        public int threadType;
        public int apartmentType;
    }

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(
        DispatcherQueueOptions options,
        out IntPtr dispatcherQueueController);

    private IntPtr _dispatcherQueueController;
    private Compositor? _compositor;
    private DesktopWindowTarget? _target;
    private ContainerVisual? _rootVisual;
    private SpriteVisual? _blurVisual;
    private CompositionBackdropBrush? _hostBackdropBrush;
    private CompositionEffectFactory? _effectFactory;
    private CompositionEffectBrush? _effectBrush;
    private bool _disposed;
    private bool _hidden;

    private string _lastStyle = string.Empty;
    private int _lastStrength = -1;

    public bool IsActive { get; private set; }

    public bool TryAttach(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _disposed) return false;
        // HostBackdropBrush + DesktopWindowTarget requires Windows 10 1809+ (build 17763+)
        if (Environment.OSVersion.Version.Build < 17763) return false;

        try
        {
            var opts = new DispatcherQueueOptions
            {
                dwSize = Marshal.SizeOf<DispatcherQueueOptions>(),
                threadType = 2,    // DQTYPE_THREAD_CURRENT
                apartmentType = 2  // DQTAT_COM_STA
            };
            int hrDq = CreateDispatcherQueueController(opts, out _dispatcherQueueController);
            // 0x80070057 / RPC_E_CHANGED_MODE can occur if a DispatcherQueue already exists on this thread;
            // we can still instantiate Compositor cleanly if one already exists.
            if (hrDq < 0 && _dispatcherQueueController == IntPtr.Zero)
            {
                AppLogger.Log($"CompositionBackdropController: CreateDispatcherQueueController hr=0x{hrDq:X8} (continuing with existing queue if present)");
            }

            _compositor = new Compositor();
            _target = CreateDesktopWindowTarget(_compositor, hwnd, isTopmost: false);

            _hostBackdropBrush = _compositor.CreateHostBackdropBrush();
            var effect = NativeGaussianBlurEffect.Create(
                "Blur",
                new CompositionEffectSourceParameter("source"),
                initialBlurAmount: 0f);
            _effectFactory = _compositor.CreateEffectFactory(effect, new[] { "Blur.BlurAmount" });
            _effectBrush = _effectFactory.CreateBrush();
            _effectBrush.SetSourceParameter("source", _hostBackdropBrush);

            _rootVisual = _compositor.CreateContainerVisual();
            _rootVisual.RelativeSizeAdjustment = Vector2.One;

            _blurVisual = _compositor.CreateSpriteVisual();
            _blurVisual.RelativeSizeAdjustment = Vector2.One;
            _blurVisual.Brush = _effectBrush;
            _blurVisual.IsVisible = false;
            _blurVisual.Opacity = 0f;

            _rootVisual.Children.InsertAtBottom(_blurVisual);
            _target.Root = _rootVisual;

            IsActive = true;
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Log($"CompositionBackdropController.TryAttach fallback to Win32 DWM: {ex.Message}");
            CleanupInternal();
            IsActive = false;
            return false;
        }
    }

    public void SetHidden(bool hidden)
    {
        _hidden = hidden;
        if (!IsActive || _rootVisual is null) return;
        try
        {
            _rootVisual.IsVisible = !hidden;
        }
        catch { }
    }

    /// <summary>
    /// Updates GPU backdrop blur state instantaneously (zero DWM flush, 120fps slider-safe).
    /// </summary>
    public void Apply(string style, int blurStrengthPercent)
    {
        if (!IsActive || _disposed || _blurVisual is null || _effectBrush is null) return;

        int strength = Math.Clamp(blurStrengthPercent, 0, 100);
        if (string.Equals(_lastStyle, style, StringComparison.OrdinalIgnoreCase) && _lastStrength == strength)
            return;

        _lastStyle = style;
        _lastStrength = strength;

        try
        {
            if (style == "blur")
            {
                if (strength <= 0)
                {
                    _blurVisual.IsVisible = false;
                    _blurVisual.Opacity = 0f;
                    _effectBrush.Properties.InsertScalar("Blur.BlurAmount", 0f);
                }
                else
                {
                    float t = strength / 100f;
                    // Seamless 0% -> 1% -> 5% -> 20% -> 50% -> 100% curve:
                    //   - Smoothly ramps diffusion opacity across 1%..35% to eliminate the OS HostBackdrop
                    //     minimum-blur cliff (1% ≈ 0.05 subtle mist, 5% ≈ 0.19, 20% ≈ 0.62, >=35% = 1.00).
                    //   - Continuously scales Direct2D GaussianBlur StandardDeviation from 0.28px -> 36.0px
                    //     (strictly below Windows DWM's ~50px hard cap so 100% never drops the brush).
                    float blurOpacity = MathF.Min(1.0f, MathF.Pow(t / 0.35f, 0.85f));
                    float blurPx = MathF.Min(36.0f, t * 28.0f + MathF.Pow(t, 2.2f) * 8.0f);

                    _blurVisual.IsVisible = true;
                    _blurVisual.Opacity = blurOpacity;
                    _effectBrush.Properties.InsertScalar("Blur.BlurAmount", blurPx);
                }
            }
            else if (style == "acrylic")
            {
                _blurVisual.IsVisible = true;
                _blurVisual.Opacity = 1.0f;
                _effectBrush.Properties.InsertScalar("Blur.BlurAmount", 26.0f);
            }
            else
            {
                // normal | clear | opaque -> completely hide blur visual so behind content stays 100% sharp
                _blurVisual.IsVisible = false;
                _blurVisual.Opacity = 0f;
            }

            if (_rootVisual is not null)
            {
                _rootVisual.IsVisible = !_hidden;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log($"CompositionBackdropController.Apply warning: {ex.Message}");
        }
    }

    private static unsafe DesktopWindowTarget CreateDesktopWindowTarget(Compositor compositor, IntPtr hwnd, bool isTopmost)
    {
        IntPtr compAbi = MarshalInspectable<Compositor>.FromManaged(compositor);
        IntPtr desktopInterop = IntPtr.Zero;
        IntPtr targetAbi = IntPtr.Zero;
        try
        {
            Guid iidDesktop = IID_ICompositorDesktopInterop;
            int hrQi = Marshal.QueryInterface(compAbi, in iidDesktop, out desktopInterop);
            if (hrQi < 0 || desktopInterop == IntPtr.Zero)
                Marshal.ThrowExceptionForHR(hrQi);

            // ICompositorDesktopInterop::CreateDesktopWindowTarget is vtable slot 3
            IntPtr* vtbl = *(IntPtr**)desktopInterop;
            var createTarget = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, out IntPtr, int>)vtbl[3];
            int hrTarget = createTarget(desktopInterop, hwnd, isTopmost ? 1 : 0, out targetAbi);
            if (hrTarget < 0 || targetAbi == IntPtr.Zero)
                Marshal.ThrowExceptionForHR(hrTarget);

            return MarshalInspectable<DesktopWindowTarget>.FromAbi(targetAbi);
        }
        finally
        {
            if (targetAbi != IntPtr.Zero) Marshal.Release(targetAbi);
            if (desktopInterop != IntPtr.Zero) Marshal.Release(desktopInterop);
            if (compAbi != IntPtr.Zero) Marshal.Release(compAbi);
        }
    }

    private void CleanupInternal()
    {
        IsActive = false;
        try { if (_target is not null) _target.Root = null; } catch { }
        try { _blurVisual?.Dispose(); } catch { }
        try { _rootVisual?.Dispose(); } catch { }
        try { _effectBrush?.Dispose(); } catch { }
        try { _effectFactory?.Dispose(); } catch { }
        try { _hostBackdropBrush?.Dispose(); } catch { }
        try { _target?.Dispose(); } catch { }
        try { _compositor?.Dispose(); } catch { }
        _blurVisual = null;
        _rootVisual = null;
        _effectBrush = null;
        _effectFactory = null;
        _hostBackdropBrush = null;
        _target = null;
        _compositor = null;

        if (_dispatcherQueueController != IntPtr.Zero)
        {
            try { Marshal.Release(_dispatcherQueueController); } catch { }
            _dispatcherQueueController = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CleanupInternal();
    }

    /// <summary>
    /// Zero-dependency pure C# COM implementation of IGraphicsEffect + IGraphicsEffectSource +
    /// IGraphicsEffectD2D1Interop wrapping Direct2D's built-in CLSID_D2D1GaussianBlur.
    /// </summary>
    private static unsafe class NativeGaussianBlurEffect
    {
        private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
        private static readonly Guid IID_IInspectable = new("AF86E2E0-B12D-4c6a-9C5A-D7AA65101E90");
        private static readonly Guid IID_IGraphicsEffect = new("CB51C0CE-8FE6-4636-B202-861FAA07D8F3");
        private static readonly Guid IID_IGraphicsEffectSource = new("2D8F9DDC-4339-4EB9-9216-F9DEB75658A2");
        private static readonly Guid IID_IGraphicsEffectD2D1Interop = new("2FC57384-A068-44D7-A331-30982FCF7177");
        private static readonly Guid IID_IPropertyValue = new("4BD682DD-7554-40E9-9A9B-82654EDE7E62");
        private static readonly Guid CLSID_D2D1GaussianBlur = new("1FEB6D69-2FE6-4AC9-8C58-1D7F93E7A6A5");

        private const uint D2D1_GAUSSIANBLUR_PROP_STANDARD_DEVIATION = 0;
        private const uint D2D1_GAUSSIANBLUR_PROP_OPTIMIZATION = 1;
        private const uint D2D1_GAUSSIANBLUR_PROP_BORDER_MODE = 2;
        private const int GRAPHICS_EFFECT_PROPERTY_MAPPING_DIRECT = 1;

        [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CharSet = CharSet.Unicode)]
        private static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

        [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll")]
        private static extern int WindowsDeleteString(IntPtr hstring);

        [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

        [StructLayout(LayoutKind.Sequential)]
        private struct ComEffectObject
        {
            public IntPtr VtblInspectable;
            public IntPtr VtblD2D1Interop;
            public int RefCount;
            public float BlurAmount;
            public uint Optimization; // 0=Speed, 1=Balanced, 2=Quality
            public uint BorderMode;   // 0=Soft, 1=Hard (prevents edge halo bleed)
            public IntPtr NameHString;
            public IntPtr SourceAbiPtr;
        }

        private static readonly IntPtr s_vtblInspectable;
        private static readonly IntPtr s_vtblD2D1;

        static NativeGaussianBlurEffect()
        {
            var v1 = (IntPtr*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(NativeGaussianBlurEffect), sizeof(IntPtr) * 8);
            v1[0] = (IntPtr)(delegate* unmanaged[Stdcall]<ComEffectObject*, Guid*, IntPtr*, int>)&Primary_QI;
            v1[1] = (IntPtr)(delegate* unmanaged[Stdcall]<ComEffectObject*, uint>)&Primary_AddRef;
            v1[2] = (IntPtr)(delegate* unmanaged[Stdcall]<ComEffectObject*, uint>)&Primary_Release;
            v1[3] = (IntPtr)(delegate* unmanaged[Stdcall]<ComEffectObject*, uint*, Guid**, int>)&Primary_GetIids;
            v1[4] = (IntPtr)(delegate* unmanaged[Stdcall]<ComEffectObject*, IntPtr*, int>)&Primary_GetRuntimeClassName;
            v1[5] = (IntPtr)(delegate* unmanaged[Stdcall]<ComEffectObject*, int*, int>)&Primary_GetTrustLevel;
            v1[6] = (IntPtr)(delegate* unmanaged[Stdcall]<ComEffectObject*, IntPtr*, int>)&Primary_GetName;
            v1[7] = (IntPtr)(delegate* unmanaged[Stdcall]<ComEffectObject*, IntPtr, int>)&Primary_PutName;
            s_vtblInspectable = (IntPtr)v1;

            var v2 = (IntPtr*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(NativeGaussianBlurEffect), sizeof(IntPtr) * 9);
            v2[0] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)&D2D_QI;
            v2[1] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&D2D_AddRef;
            v2[2] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&D2D_Release;
            v2[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, Guid*, int>)&D2D_GetEffectId;
            v2[4] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint*, int*, int>)&D2D_GetNamedPropertyMapping;
            v2[5] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)&D2D_GetPropertyCount;
            v2[6] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)&D2D_GetProperty;
            v2[7] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)&D2D_GetSource;
            v2[8] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)&D2D_GetSourceCount;
            s_vtblD2D1 = (IntPtr)v2;
        }

        public static IGraphicsEffect Create(string name, IGraphicsEffectSource source, float initialBlurAmount = 0f)
        {
            var obj = (ComEffectObject*)Marshal.AllocHGlobal(sizeof(ComEffectObject));
            obj->VtblInspectable = s_vtblInspectable;
            obj->VtblD2D1Interop = s_vtblD2D1;
            obj->RefCount = 1;
            obj->BlurAmount = initialBlurAmount;
            obj->Optimization = 1; // Balanced
            obj->BorderMode = 1;   // Hard
            WindowsCreateString(name, name.Length, out obj->NameHString);
            obj->SourceAbiPtr = MarshalInterface<IGraphicsEffectSource>.FromManaged(source);

            var managed = MarshalInterface<IGraphicsEffect>.FromAbi((IntPtr)obj);
            ReleaseImpl(obj);
            return managed;
        }

        private static ComEffectObject* FromD2D(IntPtr d2dThis)
            => (ComEffectObject*)((byte*)d2dThis - sizeof(IntPtr));

        private static int QiImpl(ComEffectObject* self, Guid* riid, IntPtr* ppv)
        {
            *ppv = IntPtr.Zero;
            Guid id = *riid;
            if (id == IID_IUnknown || id == IID_IInspectable || id == IID_IGraphicsEffect || id == IID_IGraphicsEffectSource)
            {
                AddRefImpl(self);
                *ppv = (IntPtr)self;
                return 0;
            }
            if (id == IID_IGraphicsEffectD2D1Interop)
            {
                AddRefImpl(self);
                *ppv = (IntPtr)((byte*)self + sizeof(IntPtr));
                return 0;
            }
            return unchecked((int)0x80004002); // E_NOINTERFACE
        }

        private static uint AddRefImpl(ComEffectObject* self)
            => (uint)Interlocked.Increment(ref self->RefCount);

        private static uint ReleaseImpl(ComEffectObject* self)
        {
            int r = Interlocked.Decrement(ref self->RefCount);
            if (r == 0)
            {
                if (self->NameHString != IntPtr.Zero)
                {
                    WindowsDeleteString(self->NameHString);
                    self->NameHString = IntPtr.Zero;
                }
                if (self->SourceAbiPtr != IntPtr.Zero)
                {
                    Marshal.Release(self->SourceAbiPtr);
                    self->SourceAbiPtr = IntPtr.Zero;
                }
                Marshal.FreeHGlobal((IntPtr)self);
            }
            return (uint)r;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Primary_QI(ComEffectObject* self, Guid* riid, IntPtr* ppv) => QiImpl(self, riid, ppv);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint Primary_AddRef(ComEffectObject* self) => AddRefImpl(self);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint Primary_Release(ComEffectObject* self) => ReleaseImpl(self);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Primary_GetIids(ComEffectObject* self, uint* iidCount, Guid** iids)
        {
            *iidCount = 0;
            *iids = null;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Primary_GetRuntimeClassName(ComEffectObject* self, IntPtr* className)
        {
            const string n = "AppleMusicLyrics.NativeGaussianBlurEffect";
            return WindowsCreateString(n, n.Length, out *className);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Primary_GetTrustLevel(ComEffectObject* self, int* trustLevel)
        {
            *trustLevel = 0;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Primary_GetName(ComEffectObject* self, IntPtr* name)
        {
            string cur = self->NameHString != IntPtr.Zero
                ? Marshal.PtrToStringUni(WindowsGetStringRawBuffer(self->NameHString, out _)) ?? string.Empty
                : string.Empty;
            return WindowsCreateString(cur, cur.Length, out *name);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Primary_PutName(ComEffectObject* self, IntPtr name)
        {
            if (self->NameHString != IntPtr.Zero)
            {
                WindowsDeleteString(self->NameHString);
                self->NameHString = IntPtr.Zero;
            }
            string cur = name != IntPtr.Zero
                ? Marshal.PtrToStringUni(WindowsGetStringRawBuffer(name, out _)) ?? string.Empty
                : string.Empty;
            return WindowsCreateString(cur, cur.Length, out self->NameHString);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int D2D_QI(IntPtr d2dThis, Guid* riid, IntPtr* ppv) => QiImpl(FromD2D(d2dThis), riid, ppv);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint D2D_AddRef(IntPtr d2dThis) => AddRefImpl(FromD2D(d2dThis));

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint D2D_Release(IntPtr d2dThis) => ReleaseImpl(FromD2D(d2dThis));

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int D2D_GetEffectId(IntPtr d2dThis, Guid* id)
        {
            *id = CLSID_D2D1GaussianBlur;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int D2D_GetNamedPropertyMapping(IntPtr d2dThis, IntPtr nameLpcwstr, uint* index, int* mapping)
        {
            string propName = Marshal.PtrToStringUni(nameLpcwstr) ?? string.Empty;
            if (string.Equals(propName, "BlurAmount", StringComparison.OrdinalIgnoreCase))
            {
                *index = D2D1_GAUSSIANBLUR_PROP_STANDARD_DEVIATION;
                *mapping = GRAPHICS_EFFECT_PROPERTY_MAPPING_DIRECT;
                return 0;
            }
            if (string.Equals(propName, "Optimization", StringComparison.OrdinalIgnoreCase))
            {
                *index = D2D1_GAUSSIANBLUR_PROP_OPTIMIZATION;
                *mapping = GRAPHICS_EFFECT_PROPERTY_MAPPING_DIRECT;
                return 0;
            }
            if (string.Equals(propName, "BorderMode", StringComparison.OrdinalIgnoreCase))
            {
                *index = D2D1_GAUSSIANBLUR_PROP_BORDER_MODE;
                *mapping = GRAPHICS_EFFECT_PROPERTY_MAPPING_DIRECT;
                return 0;
            }
            return unchecked((int)0x80070057);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int D2D_GetPropertyCount(IntPtr d2dThis, uint* count)
        {
            *count = 3;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int D2D_GetProperty(IntPtr d2dThis, uint index, IntPtr* value)
        {
            var self = FromD2D(d2dThis);
            try
            {
                object propVal = index switch
                {
                    D2D1_GAUSSIANBLUR_PROP_STANDARD_DEVIATION => PropertyValue.CreateSingle(self->BlurAmount),
                    D2D1_GAUSSIANBLUR_PROP_OPTIMIZATION => PropertyValue.CreateUInt32(self->Optimization),
                    D2D1_GAUSSIANBLUR_PROP_BORDER_MODE => PropertyValue.CreateUInt32(self->BorderMode),
                    _ => throw new ArgumentOutOfRangeException(nameof(index))
                };
                IntPtr insp = MarshalInspectable<object>.FromManaged(propVal);
                Guid iidPv = IID_IPropertyValue;
                int hr = Marshal.QueryInterface(insp, in iidPv, out IntPtr pvPtr);
                Marshal.Release(insp);
                *value = pvPtr;
                return hr;
            }
            catch
            {
                *value = IntPtr.Zero;
                return unchecked((int)0x80070057);
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int D2D_GetSource(IntPtr d2dThis, uint index, IntPtr* source)
        {
            var self = FromD2D(d2dThis);
            if (index == 0 && self->SourceAbiPtr != IntPtr.Zero)
            {
                Marshal.AddRef(self->SourceAbiPtr);
                *source = self->SourceAbiPtr;
                return 0;
            }
            *source = IntPtr.Zero;
            return unchecked((int)0x80070057);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int D2D_GetSourceCount(IntPtr d2dThis, uint* count)
        {
            *count = 1;
            return 0;
        }
    }
}

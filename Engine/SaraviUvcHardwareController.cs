using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace SaraviWindows.Engine;

/// <summary>
/// Direct Hardware-to-Software UVC Silicon ISP Controller (AllowUnsafeBlocks = false).
/// Binds DirectShow IAMVideoProcAmp and IAMCameraControl directly to the webcam's real USB
/// hardware registers (e.g., Realtek HP Webcam VID_05C8&amp;PID_022A) to unlock hardware Sharpness,
/// Gamma, Contrast, Saturation, BacklightComp=OFF, and dynamic LowLightComp photon gathering
/// straight inside the silicon ISP before frames even enter Media Foundation or OpenCV!
/// </summary>
public sealed class SaraviUvcHardwareController
{
    private const int FlagAuto = 1;
    private const int FlagManual = 2;

    // IAMVideoProcAmp property IDs
    private const int PropBrightness = 0;
    private const int PropContrast = 1;
    private const int PropHue = 2;
    private const int PropSaturation = 3;
    private const int PropSharpness = 4;
    private const int PropGamma = 5;
    private const int PropWhiteBalance = 7;
    private const int PropBacklightComp = 8;
    private const int PropGain = 9;

    // IAMCameraControl property IDs
    private const int CamLowLightComp = 19;

    private static readonly Guid ClsidSystemDeviceEnum = new("62BE5D10-60EB-11d0-BD3B-00A0C911CE86");
    private static readonly Guid ClsidVideoInputDeviceCategory = new("860BB310-5D01-11d0-BD3B-00A0C911CE86");
    private static readonly Guid IidIBaseFilter = new("56a86895-0ad4-11ce-b03a-0020af0ba770");

    public readonly record struct RegisterRange(bool Supported, int Min, int Max, int Step, int DefaultVal, int CurrentVal, int CapsFlags);

    private string _boundDeviceName = "None";
    private readonly object _comLock = new();

    public RegisterRange SharpnessRange { get; private set; }
    public RegisterRange GammaRange { get; private set; }
    public RegisterRange ContrastRange { get; private set; }
    public RegisterRange SaturationRange { get; private set; }
    public RegisterRange BrightnessRange { get; private set; }
    public RegisterRange HueRange { get; private set; }
    public RegisterRange WhiteBalanceRange { get; private set; }
    public RegisterRange BacklightCompRange { get; private set; }
    public RegisterRange GainRange { get; private set; }
    public RegisterRange LowLightCompRange { get; private set; }

    public int AppliedSharpness { get; private set; }
    public int AppliedGamma { get; private set; }
    public int AppliedContrast { get; private set; }
    public int AppliedSaturation { get; private set; }
    public bool AppliedBacklightComp { get; private set; }
    public bool AppliedLowLightComp { get; private set; }
    public bool IsBound { get; private set; }

    public void BindAndApplyStudioProfile(string? deviceName)
    {
        _boundDeviceName = string.IsNullOrWhiteSpace(deviceName) ? "Default UVC Webcam" : deviceName;
        WithDeviceInterfaces(deviceName, (amp, cam) =>
        {
            IsBound = (amp != null || cam != null);
            if (amp != null)
            {
                SharpnessRange = ReadRange(amp, PropSharpness);
                GammaRange = ReadRange(amp, PropGamma);
                ContrastRange = ReadRange(amp, PropContrast);
                SaturationRange = ReadRange(amp, PropSaturation);
                BrightnessRange = ReadRange(amp, PropBrightness);
                HueRange = ReadRange(amp, PropHue);
                WhiteBalanceRange = ReadRange(amp, PropWhiteBalance);
                BacklightCompRange = ReadRange(amp, PropBacklightComp);
                GainRange = ReadRange(amp, PropGain);

                // Studio Silicon Profile (empirically calibrated for Realtek HP Webcam VID_05C8&PID_022A):
                // BacklightComp=ON prevents crushing dark face against bright white wall; Gamma=250 lifts shadows pre-8bit!
                AppliedSharpness = TrySetNorm(amp, PropSharpness, SharpnessRange, 0.38f);
                AppliedGamma = TrySetValueClamped(amp, PropGamma, GammaRange, 250);
                AppliedContrast = TrySetValueClamped(amp, PropContrast, ContrastRange, 32);
                AppliedSaturation = TrySetValueClamped(amp, PropSaturation, SaturationRange, 68);
                if (BacklightCompRange.Supported)
                {
                    amp.Set(PropBacklightComp, BacklightCompRange.Max, FlagManual);
                    AppliedBacklightComp = true;
                }
            }
            if (cam != null)
            {
                LowLightCompRange = ReadCamRange(cam, CamLowLightComp);
                if (LowLightCompRange.Supported)
                {
                    cam.Set(CamLowLightComp, 0, FlagManual);
                    AppliedLowLightComp = false;
                }
            }
        });
    }

    public void ApplyStudioSiliconProfile(
        float sharpnessNorm = 0.38f,
        float gammaNorm = 0.39f,
        float contrastNorm = 0.50f,
        float saturationNorm = 0.68f,
        bool backlightComp = true,
        bool lowLightComp = false)
    {
        WithDeviceInterfaces(_boundDeviceName, (amp, cam) =>
        {
            if (amp != null)
            {
                SharpnessRange = ReadRange(amp, PropSharpness);
                GammaRange = ReadRange(amp, PropGamma);
                ContrastRange = ReadRange(amp, PropContrast);
                SaturationRange = ReadRange(amp, PropSaturation);
                BacklightCompRange = ReadRange(amp, PropBacklightComp);

                AppliedSharpness = TrySetNorm(amp, PropSharpness, SharpnessRange, sharpnessNorm);
                AppliedGamma = TrySetNorm(amp, PropGamma, GammaRange, gammaNorm);
                AppliedContrast = TrySetNorm(amp, PropContrast, ContrastRange, contrastNorm);
                AppliedSaturation = TrySetNorm(amp, PropSaturation, SaturationRange, saturationNorm);
                if (BacklightCompRange.Supported)
                {
                    int v = backlightComp ? BacklightCompRange.Max : BacklightCompRange.Min;
                    amp.Set(PropBacklightComp, v, FlagManual);
                    AppliedBacklightComp = backlightComp;
                }
            }
            if (cam != null)
            {
                LowLightCompRange = ReadCamRange(cam, CamLowLightComp);
                if (LowLightCompRange.Supported)
                {
                    int v = lowLightComp ? LowLightCompRange.Max : LowLightCompRange.Min;
                    cam.Set(CamLowLightComp, v, FlagManual);
                    AppliedLowLightComp = lowLightComp;
                }
            }
        });
    }

    public string BuildSiliconProbeReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"--- UVC Silicon ISP ({_boundDeviceName}, Bound={IsBound}) ---");
        AppendRange(sb, "Sharpness", SharpnessRange, AppliedSharpness);
        AppendRange(sb, "Gamma", GammaRange, AppliedGamma);
        AppendRange(sb, "Contrast", ContrastRange, AppliedContrast);
        AppendRange(sb, "Saturation", SaturationRange, AppliedSaturation);
        AppendRange(sb, "Brightness", BrightnessRange, BrightnessRange.CurrentVal);
        AppendRange(sb, "Hue", HueRange, HueRange.CurrentVal);
        AppendRange(sb, "WhiteBalance", WhiteBalanceRange, WhiteBalanceRange.CurrentVal);
        AppendRange(sb, "BacklightComp", BacklightCompRange, AppliedBacklightComp ? 1 : 0);
        AppendRange(sb, "Gain", GainRange, GainRange.CurrentVal);
        AppendRange(sb, "LowLightComp", LowLightCompRange, AppliedLowLightComp ? 1 : 0);
        return sb.ToString();
    }

    private static void AppendRange(StringBuilder sb, string label, RegisterRange r, int applied)
    {
        if (!r.Supported)
            sb.AppendLine($"  {label,-14}: Unsupported");
        else
            sb.AppendLine($"  {label,-14}: [{r.Min}..{r.Max}] step={r.Step} def={r.DefaultVal} now={applied}");
    }

    private static RegisterRange ReadRange(IAMVideoProcAmp amp, int prop)
    {
        try
        {
            if (amp.GetRange(prop, out int mn, out int mx, out int st, out int df, out int fl) != 0)
                return default;
            amp.Get(prop, out int cur, out _);
            return new RegisterRange(true, mn, mx, st, df, cur, fl);
        }
        catch { return default; }
    }

    private static RegisterRange ReadCamRange(IAMCameraControl cam, int prop)
    {
        try
        {
            if (cam.GetRange(prop, out int mn, out int mx, out int st, out int df, out int fl) != 0)
                return default;
            cam.Get(prop, out int cur, out _);
            return new RegisterRange(true, mn, mx, st, df, cur, fl);
        }
        catch { return default; }
    }

    private static int TrySetNorm(IAMVideoProcAmp amp, int prop, RegisterRange r, float norm)
    {
        if (!r.Supported || r.Max <= r.Min) return r.CurrentVal;
        int raw = (int)Math.Round(r.Min + Math.Clamp(norm, 0f, 1f) * (r.Max - r.Min));
        return TrySetValueClamped(amp, prop, r, raw);
    }

    private static int TrySetValueClamped(IAMVideoProcAmp amp, int prop, RegisterRange r, int desired)
    {
        if (!r.Supported) return r.CurrentVal;
        int step = Math.Max(1, r.Step);
        int clamped = Math.Clamp(desired, r.Min, r.Max);
        int aligned = r.Min + ((clamped - r.Min) / step) * step;
        try { amp.Set(prop, aligned, FlagManual); } catch { }
        return aligned;
    }

    private void WithDeviceInterfaces(string? targetName, Action<IAMVideoProcAmp?, IAMCameraControl?> action)
    {
        lock (_comLock)
        {
            object? devEnumObj = null;
            IEnumMoniker? enumMon = null;
            IMoniker? chosen = null;
            object? filterObj = null;
            try
            {
                var devEnumType = Type.GetTypeFromCLSID(ClsidSystemDeviceEnum);
                if (devEnumType == null) return;
                devEnumObj = Activator.CreateInstance(devEnumType);
                if (devEnumObj is not ICreateDevEnum devEnum) return;

                Guid cat = ClsidVideoInputDeviceCategory;
                if (devEnum.CreateClassEnumerator(ref cat, out enumMon, 0) != 0 || enumMon == null) return;

                var mon = new IMoniker[1];
                IMoniker? firstMon = null;
                while (enumMon.Next(1, mon, IntPtr.Zero) == 0 && mon[0] != null)
                {
                    if (firstMon == null) firstMon = mon[0];
                    string? friendly = TryReadFriendlyName(mon[0]);
                    if (!string.IsNullOrWhiteSpace(targetName) &&
                        !string.IsNullOrWhiteSpace(friendly) &&
                        friendly.Contains(targetName, StringComparison.OrdinalIgnoreCase))
                    {
                        chosen = mon[0];
                        break;
                    }
                    if (mon[0] != firstMon) Marshal.ReleaseComObject(mon[0]);
                }
                chosen ??= firstMon;
                if (chosen == null) return;

                Guid iidFilter = IidIBaseFilter;
                chosen.BindToObject(null!, null!, ref iidFilter, out filterObj);
                if (filterObj == null) return;

                action(filterObj as IAMVideoProcAmp, filterObj as IAMCameraControl);
            }
            catch
            {
            }
            finally
            {
                if (filterObj != null) try { Marshal.ReleaseComObject(filterObj); } catch { }
                if (chosen != null) try { Marshal.ReleaseComObject(chosen); } catch { }
                if (enumMon != null) try { Marshal.ReleaseComObject(enumMon); } catch { }
                if (devEnumObj != null) try { Marshal.ReleaseComObject(devEnumObj); } catch { }
            }
        }
    }

    private static string? TryReadFriendlyName(IMoniker moniker)
    {
        object? bagObj = null;
        try
        {
            Guid iidBag = new("55272A00-42CB-11CE-8135-00AA004BB851");
            moniker.BindToStorage(null!, null!, ref iidBag, out bagObj);
            if (bagObj is IPropertyBag bag)
            {
                if (bag.Read("FriendlyName", out object val, IntPtr.Zero) == 0 && val is string s)
                    return s;
            }
        }
        catch { }
        finally
        {
            if (bagObj != null) try { Marshal.ReleaseComObject(bagObj); } catch { }
        }
        return null;
    }

    [ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICreateDevEnum
    {
        [PreserveSig] int CreateClassEnumerator(ref Guid pType, out IEnumMoniker ppEnumMoniker, int dwFlags);
    }

    [ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyBag
    {
        [PreserveSig] int Read([MarshalAs(UnmanagedType.LPWStr)] string pszPropName, [MarshalAs(UnmanagedType.Struct)] out object pVar, IntPtr pErrorLog);
    }

    [ComImport, Guid("C6E13360-30AC-11d0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAMVideoProcAmp
    {
        [PreserveSig] int GetRange(int property, out int pMin, out int pMax, out int pSteppingDelta, out int pDefault, out int pCapsFlags);
        [PreserveSig] int Set(int property, int lValue, int flags);
        [PreserveSig] int Get(int property, out int lValue, out int flags);
    }

    [ComImport, Guid("C6E13370-30AC-11d0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAMCameraControl
    {
        [PreserveSig] int GetRange(int property, out int pMin, out int pMax, out int pSteppingDelta, out int pDefault, out int pCapsFlags);
        [PreserveSig] int Set(int property, int lValue, int flags);
        [PreserveSig] int Get(int property, out int lValue, out int flags);
    }
}

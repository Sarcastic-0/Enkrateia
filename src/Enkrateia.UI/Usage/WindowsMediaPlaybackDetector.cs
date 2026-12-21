using System.Runtime.InteropServices;

namespace Enkrateia.UI.Usage;

/// <summary>
/// Lightweight, zero-dependency Windows WASAPI audio peak detector for the Smart Media / Lecture Guard.
/// Returns true when the default audio render endpoint is actively outputting audio (e.g., online lecture/video).
/// Never opens game processes or reads memory.
/// </summary>
public sealed class WindowsMediaPlaybackDetector
{
    private const int ERender = 0;
    private const int EMultimedia = 1;
    private const uint ClsCtxAll = 23;
    private const float ActiveAudioPeakThreshold = 0.001f;

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");

    public bool IsAudioPlaying()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioMeterInformation? meter = null;
        try
        {
            Type? enumType = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            if (enumType is null) return false;

            enumerator = Activator.CreateInstance(enumType) as IMMDeviceEnumerator;
            if (enumerator is null) return false;

            int hr = enumerator.GetDefaultAudioEndpoint(ERender, EMultimedia, out device);
            if (hr != 0 || device is null) return false;

            Guid iid = IidIAudioMeterInformation;
            hr = device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out object? activated);
            if (hr != 0 || activated is not IAudioMeterInformation m) return false;

            meter = m;
            hr = meter.GetPeakValue(out float peak);
            return hr == 0 && peak > ActiveAudioPeakThreshold;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (meter is not null) Marshal.ReleaseComObject(meter);
            if (device is not null) Marshal.ReleaseComObject(device);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
        }
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport]
    [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        int GetPeakValue(out float pfPeak);
    }
}

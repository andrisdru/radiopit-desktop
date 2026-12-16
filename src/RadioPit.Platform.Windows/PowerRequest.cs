using System.Runtime.InteropServices;

namespace RadioPit.Platform.Windows;

/// <summary>Keeps the display on while the full-screen visualizer is open (the web player asks for a screen wake lock too).</summary>
public static class PowerRequest
{
    const uint EsContinuous = 0x80000000, EsDisplayRequired = 0x00000002, EsSystemRequired = 0x00000001;

    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);

    /// <summary>Call from the same thread for on and off (the request belongs to the calling thread).</summary>
    public static void KeepDisplayOn(bool on)
    {
        try { SetThreadExecutionState(on ? EsContinuous | EsDisplayRequired | EsSystemRequired : EsContinuous); }
        catch { /* a screensaver kicking in is not worth a crash */ }
    }
}

using System.Runtime.InteropServices;

namespace CADSync.App;

/// <summary>Progress on CADSync's taskbar button, and flashing it when something needs you.</summary>
internal static class Taskbar
{
    public enum State { None = 0, Busy = 1, Normal = 2, Error = 4, Paused = 8 }

    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(IntPtr hwnd, ulong completed, ulong total);
        void SetProgressState(IntPtr hwnd, int state);
    }

    [ComImport, Guid("56fdf344-fd6d-11d0-958a-006097c9a090"), ClassInterface(ClassInterfaceType.None)]
    private class TaskbarList;

    private static ITaskbarList3? _list;
    private static bool _unavailable;

    private static void With(Action<ITaskbarList3> use)
    {
        if (_unavailable) return;
        try
        {
            if (_list is null)
            {
                _list = (ITaskbarList3)new TaskbarList();
                _list.HrInit();
            }
            use(_list);
        }
        catch (Exception) { _unavailable = true; }   // only decoration: never worth an error
    }

    public static void Set(Form f, State state)
    {
        if (f.IsHandleCreated) With(t => t.SetProgressState(f.Handle, (int)state));
    }

    public static void Progress(Form f, int value, int max)
    {
        if (f.IsHandleCreated) With(t => t.SetProgressValue(f.Handle, (ulong)value, (ulong)max));
    }

    /// <summary>Flash the taskbar button until the window is opened (does nothing if it's already in front).</summary>
    public static void Flash(Form f)
    {
        if (!f.IsHandleCreated || Form.ActiveForm is not null) return;
        var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = f.Handle, Flags = 2 | 12, Count = 3 };
        FlashWindowEx(ref info);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo { public uint Size; public IntPtr Window; public uint Flags, Count, Timeout; }

    [DllImport("user32.dll")] private static extern bool FlashWindowEx(ref FlashInfo info);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr w, IntPtr l);

    /// <summary>Yellow progress bar while paused, green otherwise.</summary>
    public static void SetBarPaused(ProgressBar bar, bool paused)
    {
        const int setState = 0x410;
        if (bar.IsHandleCreated) SendMessage(bar.Handle, setState, paused ? 3 : 1, 0);
    }
}

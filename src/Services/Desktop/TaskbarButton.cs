using System.Runtime.InteropServices;

namespace Syno.SyCo.Services.Desktop;

/// <summary>The progress that Windows draws on the window's taskbar button. Call it on the window's thread.</summary>
internal sealed class TaskbarButton(nint window)
{
    private const int NoProgress = 0;
    private const int Indeterminate = 1;
    private const int Normal = 2;
    private const ulong Scale = 1000;

    private ITaskbarList3? _taskbar;
    private bool _unavailable;

    /// <param name="fraction">The part done, from 0 to 1; null when the total is unknown.</param>
    internal void Show(bool hasWork, double? fraction)
    {
        if (_unavailable || (!hasWork && _taskbar is null))
            return;

        try
        {
            if (_taskbar is null)
            {
                var taskbar = (ITaskbarList3)new TaskbarList();
                taskbar.HrInit();
                _taskbar = taskbar;
            }
            if (!hasWork)
                _taskbar.SetProgressState(window, NoProgress);
            else if (fraction is { } known)
            {
                _taskbar.SetProgressState(window, Normal);
                _taskbar.SetProgressValue(window, (ulong)(Math.Clamp(known, 0, 1) * Scale), Scale);
            }
            else
                _taskbar.SetProgressState(window, Indeterminate);
        }
        catch (Exception error) when (error is COMException or InvalidCastException or NotSupportedException)
        {
            // Without a taskbar, such as while Explorer restarts, the status bar still shows the progress.
            _unavailable = true;
        }
    }

    [ComImport, Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        void HrInit();
        void AddTab(nint window);
        void DeleteTab(nint window);
        void ActivateTab(nint window);
        void SetActiveAlt(nint window);
        void MarkFullscreenWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(nint window, ulong completed, ulong total);
        void SetProgressState(nint window, int state);
    }

    [ComImport, Guid("56FDF344-FD6D-11D0-958A-006097C9A090"), ClassInterface(ClassInterfaceType.None)]
    private class TaskbarList;
}

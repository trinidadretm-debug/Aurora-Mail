using System.Runtime.InteropServices;

namespace AuroraMail.Helpers;

/// <summary>Contador de no leídos sobre el icono de la barra de tareas (ITaskbarList3.SetOverlayIcon).</summary>
public static class TaskbarBadge
{
    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eee6f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fFullscreen);
        void SetProgressValue(IntPtr hwnd, ulong ullCompleted, ulong ullTotal);
        void SetProgressState(IntPtr hwnd, int tbpFlags);
        void RegisterTab(IntPtr hwndTab, IntPtr hwndMDI);
        void UnregisterTab(IntPtr hwndTab);
        void SetTabOrder(IntPtr hwndTab, IntPtr hwndInsertBefore);
        void SetTabActive(IntPtr hwndTab, IntPtr hwndMDI, uint dwReserved);
        void ThumbBarAddButtons(IntPtr hwnd, uint cButtons, IntPtr pButton);
        void ThumbBarUpdateButtons(IntPtr hwnd, uint cButtons, IntPtr pButton);
        void ThumbBarSetImageList(IntPtr hwnd, IntPtr himl);
        void SetOverlayIcon(IntPtr hwnd, IntPtr hIcon, [MarshalAs(UnmanagedType.LPWStr)] string pszDescription);
    }

    [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090"), ClassInterface(ClassInterfaceType.None)]
    private class TaskbarList { }

    private static ITaskbarList3? _list;
    private static System.Drawing.Icon? _current;

    public static void Set(IntPtr hwnd, int unread)
    {
        try
        {
            if (_list == null)
            {
                _list = (ITaskbarList3)new TaskbarList();
                _list.HrInit();
            }
            var icon = AvatarHelper.RenderOverlayIcon(unread);
            _list.SetOverlayIcon(hwnd, icon?.Handle ?? IntPtr.Zero, unread > 0 ? L.F($"{unread} sin leer") : "");
            _current?.Dispose();
            _current = icon;
        }
        catch { /* el overlay es opcional */ }
    }
}

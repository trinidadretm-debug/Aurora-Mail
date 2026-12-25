using AuroraMail.Helpers;
using System.Runtime.InteropServices;
using System.Text;

namespace AuroraMail.Services;

/// <summary>
/// Identidad de la app en Windows (versión sin empaquetar):
/// AppUserModelID fijo + acceso directo en el menú Inicio con ese ID.
/// Windows solo muestra los banners de notificación de apps de escritorio que tienen ese acceso directo;
/// sin él, las notificaciones van directas (en silencio) al Centro de notificaciones.
/// </summary>
public static class ShellIntegration
{
    public const string AppId = "AuroraMail.App";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SetCurrentProcessExplicitAppUserModelID(string appId);

    /// <summary>Se llama al principio de Main, antes de registrar notificaciones o crear ventanas.</summary>
    public static void SetProcessAppId()
    {
        try { SetCurrentProcessExplicitAppUserModelID(AppId + Data.AppPaths.Suffix); } catch { }
    }

    public static string ShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Aurora Mail.lnk");

    /// <summary>Crea o actualiza el acceso directo del menú Inicio (si el ejecutable cambió de sitio).</summary>
    public static void EnsureStartMenuShortcut()
    {
        if (Data.AppPaths.Profile != null) return; // perfil de pruebas
        try
        {
            var exe = Environment.ProcessPath!;
            // Activador COM que el Windows App SDK registró para esta AUMID (clic en botones de notificaciones).
            Guid? activator = null;
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"Software\Classes\AppUserModelId\{AppId}"))
                if (k?.GetValue("CustomActivator") is string s && Guid.TryParse(s, out var g)) activator = g;

            var link = (IShellLinkW)new CShellLink();
            link.SetPath(exe);
            link.SetWorkingDirectory(Path.GetDirectoryName(exe)!);
            link.SetDescription(L.T("Aurora Mail · cliente de correo"));
            link.SetIconLocation(exe, 0);

            var store = (IPropertyStore)link;
            var key = new PropertyKey(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5); // System.AppUserModel.ID
            var pv = new PropVariant { vt = 31 /* VT_LPWSTR */, pointer = Marshal.StringToCoTaskMemUni(AppId) };
            IntPtr clsidPtr = IntPtr.Zero;
            try
            {
                store.SetValue(ref key, ref pv);
                if (activator is Guid clsid)
                {
                    // System.AppUserModel.ToastActivatorCLSID
                    var akey = new PropertyKey(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 26);
                    clsidPtr = Marshal.AllocCoTaskMem(16);
                    Marshal.Copy(clsid.ToByteArray(), 0, clsidPtr, 16);
                    var apv = new PropVariant { vt = 72 /* VT_CLSID */, pointer = clsidPtr };
                    store.SetValue(ref akey, ref apv);
                }
                store.Commit();
            }
            finally
            {
                Marshal.FreeCoTaskMem(pv.pointer);
                if (clsidPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(clsidPtr);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(ShortcutPath)!);
            ((IPersistFile)link).Save(ShortcutPath, true);
        }
        catch (Exception ex) { App.Trace("No se pudo crear el acceso directo: " + ex.Message); }
    }

    // ---------- Interop COM (IShellLinkW, IPropertyStore, IPersistFile) ----------

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class CShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    private interface IPropertyStore
    {
        void GetCount(out uint cProps);
        void GetAt(uint iProp, out PropertyKey pkey);
        void GetValue(ref PropertyKey key, out PropVariant pv);
        void SetValue(ref PropertyKey key, ref PropVariant pv);
        void Commit();
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
        public PropertyKey(Guid f, uint p) { fmtid = f; pid = p; }
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr pointer;
    }
}

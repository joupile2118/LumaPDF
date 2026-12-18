using System.Runtime.InteropServices;

namespace FeasibilityPoc.Services;

/// <summary>
/// Manages consistent Win32 Shell <c>AppUserModelID</c> (AUMID), window <c>IPropertyStore</c>
/// relaunch metadata, Win32 <c>WM_SETICON</c> handles, and foreground window activation so all
/// Luma PDF windows combine under a single Windows 11 taskbar button without duplicating pinned icons.
/// </summary>
internal static class TaskbarIdentity
{
    public const string AppUserModelId = "LumaPDF.Desktop.Reader";

    private const uint WM_SETICON = 0x0080;
    private const nint ICON_SMALL = 0;
    private const nint ICON_BIG = 1;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x0010;
    private const int SM_CXICON = 11;
    private const int SM_CYICON = 12;
    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;
    private const int SW_RESTORE = 9;

    private static readonly Guid IID_IPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly Guid AppUserModelFmtId = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    private static readonly PROPERTYKEY PKEY_AppUserModel_RelaunchCommand = new(AppUserModelFmtId, 2);
    private static readonly PROPERTYKEY PKEY_AppUserModel_RelaunchIconResource = new(AppUserModelFmtId, 3);
    private static readonly PROPERTYKEY PKEY_AppUserModel_RelaunchDisplayNameResource = new(AppUserModelFmtId, 4);
    private static readonly PROPERTYKEY PKEY_AppUserModel_ID = new(AppUserModelFmtId, 5);

    private static readonly object IconLock = new();
    private static nint _smallIconHandle;
    private static nint _bigIconHandle;

    public static bool HasPackageIdentity { get; } = DetectPackageIdentity();

    public static void InitializeProcessIdentity()
    {
        if (HasPackageIdentity)
            return;

        try
        {
            _ = SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
        }
        catch
        {
            // Never block startup if shell32 AUMID API fails in a restricted host.
        }
    }

    public static void ApplyWindowIdentity(nint hwnd, string? iconFilePath)
    {
        if (hwnd == 0)
            return;

        if (!HasPackageIdentity)
            StampWindowPropertyStore(hwnd, iconFilePath);

        ApplyWin32WindowIcons(hwnd, iconFilePath);
    }

    private static bool DetectPackageIdentity()
    {
        try
        {
            uint len = 0;
            int rc = GetCurrentPackageFullName(ref len, 0);
            const int ERROR_INSUFFICIENT_BUFFER = 122;
            return rc == 0 || rc == ERROR_INSUFFICIENT_BUFFER;
        }
        catch
        {
            return false;
        }
    }

    public static void BringWindowToFront(nint hwnd)
    {
        if (hwnd == 0)
            return;

        try
        {
            if (IsIconic(hwnd))
                _ = ShowWindow(hwnd, SW_RESTORE);

            _ = BringWindowToTop(hwnd);
            _ = SetForegroundWindow(hwnd);
        }
        catch
        {
            // Ignore transient window-activation denials.
        }
    }

    public static void GrantForegroundActivationToProcess(int targetProcessId)
    {
        if (targetProcessId <= 0)
            return;

        try
        {
            _ = AllowSetForegroundWindow((uint)targetProcessId);
        }
        catch
        {
            // Ignore if current process does not hold foreground rights.
        }
    }

    private static void StampWindowPropertyStore(nint hwnd, string? iconFilePath)
    {
        try
        {
            Guid iid = IID_IPropertyStore;
            int hr = SHGetPropertyStoreForWindow(hwnd, ref iid, out IPropertyStore? store);
            if (hr < 0 || store is null)
                return;

            string? processPath = Environment.ProcessPath;
            SetStringProperty(store, PKEY_AppUserModel_ID, AppUserModelId);

            if (!string.IsNullOrWhiteSpace(processPath) && File.Exists(processPath))
            {
                SetStringProperty(store, PKEY_AppUserModel_RelaunchCommand, $"\"{processPath}\"");
                SetStringProperty(store, PKEY_AppUserModel_RelaunchDisplayNameResource, "Luma PDF");

                string iconSpec = !string.IsNullOrWhiteSpace(iconFilePath) && File.Exists(iconFilePath)
                    ? $"{iconFilePath},0"
                    : $"{processPath},0";
                SetStringProperty(store, PKEY_AppUserModel_RelaunchIconResource, iconSpec);
            }

            _ = store.Commit();
        }
        catch
        {
            // Property store stamping is best-effort.
        }
    }

    private static void SetStringProperty(IPropertyStore store, PROPERTYKEY key, string value)
    {
        var prop = PROPVARIANT.FromString(value);
        try
        {
            _ = store.SetValue(ref key, ref prop);
        }
        finally
        {
            prop.Dispose();
        }
    }

    private static void ApplyWin32WindowIcons(nint hwnd, string? iconFilePath)
    {
        if (string.IsNullOrWhiteSpace(iconFilePath) || !File.Exists(iconFilePath))
            return;

        try
        {
            EnsureCachedIcons(iconFilePath);
            if (_smallIconHandle != 0)
                _ = SendMessageW(hwnd, WM_SETICON, ICON_SMALL, _smallIconHandle);
            if (_bigIconHandle != 0)
                _ = SendMessageW(hwnd, WM_SETICON, ICON_BIG, _bigIconHandle);
        }
        catch
        {
            // Never fail window creation on icon load error.
        }
    }

    private static void EnsureCachedIcons(string iconFilePath)
    {
        lock (IconLock)
        {
            if (_smallIconHandle == 0)
            {
                int smW = Math.Max(16, GetSystemMetrics(SM_CXSMICON));
                int smH = Math.Max(16, GetSystemMetrics(SM_CYSMICON));
                _smallIconHandle = LoadImageW(0, iconFilePath, IMAGE_ICON, smW, smH, LR_LOADFROMFILE);
            }

            if (_bigIconHandle == 0)
            {
                int bigW = Math.Max(32, GetSystemMetrics(SM_CXICON));
                int bigH = Math.Max(32, GetSystemMetrics(SM_CYICON));
                _bigIconHandle = LoadImageW(0, iconFilePath, IMAGE_ICON, bigW, bigH, LR_LOADFROMFILE);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;

        public PROPERTYKEY(Guid fmtid, uint pid)
        {
            this.fmtid = fmtid;
            this.pid = pid;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT : IDisposable
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public nint pointerValue;
        public nint extra;

        private const ushort VT_LPWSTR = 31;

        public static PROPVARIANT FromString(string value) => new()
        {
            vt = VT_LPWSTR,
            pointerValue = Marshal.StringToCoTaskMemUni(value)
        };

        public void Dispose()
        {
            _ = PropVariantClear(ref this);
        }
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig]
        int GetCount(out uint cProps);

        [PreserveSig]
        int GetAt(uint iProp, out PROPERTYKEY pkey);

        [PreserveSig]
        int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);

        [PreserveSig]
        int SetValue(ref PROPERTYKEY key, ref PROPVARIANT propvar);

        [PreserveSig]
        int Commit();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, nint packageFullName);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern int SHGetPropertyStoreForWindow(
        nint hwnd,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? ppv);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadImageW(
        nint hInst,
        string lpszName,
        uint uType,
        int cxDesired,
        int cyDesired,
        uint fuLoad);

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);
}

using System.Runtime.InteropServices;
using Microsoft.Win32;
using MultiLAN.Core.Net.Proxy.SystemProxy;

namespace MultiLAN.Desktop.SystemProxy;

/// <summary>
/// The real Windows, user-context <see cref="ISystemProxyStore"/> for VELO-54. It reads and
/// writes the per-user WinINET connection proxy configuration through
/// <c>InternetQueryOption</c> / <c>InternetSetOption</c> (<c>INTERNET_OPTION_PER_CONNECTION_OPTION</c>)
/// — the same settings normally-launched Chrome / Edge honour — and notifies running apps with
/// <c>INTERNET_OPTION_SETTINGS_CHANGED</c> + <c>INTERNET_OPTION_REFRESH</c> so new connections
/// pick the change up without a browser launch flag.
///
/// Scope (enforced here, not just documented): the only thing this type can change is the
/// WinINET proxy. It issues no <c>netsh</c>, route, DNS, adapter or firewall call. Writes are
/// per-user (HKCU, no administrator rights), which is why this lives in the interactive
/// desktop process rather than a LocalSystem service.
///
/// Honest boundary: the P/Invoke marshaling below compiles everywhere (reference assemblies),
/// but its runtime behaviour has NOT yet been verified on a Windows machine — that is the
/// remaining real-machine acceptance for VELO-54. The security-critical backup / restore /
/// conflict logic in <see cref="SystemProxyManager"/> is covered by cross-platform unit tests.
/// </summary>
public sealed class WinInetSystemProxyStore : ISystemProxyStore
{
    private const int INTERNET_OPTION_PER_CONNECTION_OPTION = 75;
    private const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
    private const int INTERNET_OPTION_REFRESH = 37;

    private const int INTERNET_PER_CONN_FLAGS = 1;
    private const int INTERNET_PER_CONN_PROXY_SERVER = 2;
    private const int INTERNET_PER_CONN_PROXY_BYPASS = 3;
    private const int INTERNET_PER_CONN_AUTOCONFIG_URL = 4;

    private const int PROXY_TYPE_DIRECT = 0x00000001;
    private const int PROXY_TYPE_PROXY = 0x00000002;
    private const int PROXY_TYPE_AUTO_PROXY_URL = 0x00000004;
    private const int PROXY_TYPE_AUTO_DETECT = 0x00000008;

    private const string PolicyKeyPath = @"Software\Policies\Microsoft\Windows\CurrentVersion\Internet Settings";

    public bool IsAvailable => OperatingSystem.IsWindows();

    public bool IsManagedByPolicy
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            return HasProxyPolicy(Registry.CurrentUser) || HasProxyPolicy(Registry.LocalMachine);
        }
    }

    public WinInetProxySettings Read()
    {
        EnsureWindows();

        int valueOffset = IntPtr.Size;      // union is pointer/FILETIME aligned after the DWORD dwOption
        int optionSize = valueOffset + 8;   // max union member (FILETIME) is 8 bytes
        // Read the configured flag even when WPAD discovery has temporarily failed.
        const int INTERNET_PER_CONN_FLAGS_UI = 10;
        int[] wanted = { INTERNET_PER_CONN_FLAGS_UI, INTERNET_PER_CONN_PROXY_SERVER, INTERNET_PER_CONN_PROXY_BYPASS, INTERNET_PER_CONN_AUTOCONFIG_URL };
        int count = wanted.Length;

        IntPtr optionsPtr = Marshal.AllocHGlobal(optionSize * count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                Marshal.WriteInt32(optionsPtr, i * optionSize, wanted[i]);
                Marshal.WriteInt64(optionsPtr, i * optionSize + valueOffset, 0); // clear the union
            }

            var list = new INTERNET_PER_CONN_OPTION_LIST
            {
                dwSize = Marshal.SizeOf<INTERNET_PER_CONN_OPTION_LIST>(),
                pszConnection = IntPtr.Zero, // LAN connection
                dwOptionCount = count,
                dwOptionError = 0,
                pOptions = optionsPtr,
            };

            int size = list.dwSize;
            IntPtr listPtr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(list, listPtr, false);
                if (!InternetQueryOptionW(IntPtr.Zero, INTERNET_OPTION_PER_CONNECTION_OPTION, listPtr, ref size))
                {
                    int err = Marshal.GetLastWin32Error();
                    // No per-connection settings configured yet is a normal "direct" baseline,
                    // not a failure.
                    const int ERROR_FILE_NOT_FOUND = 2;
                    if (err == ERROR_FILE_NOT_FOUND) return WinInetProxySettings.Direct;
                    throw new SystemProxyStoreException($"InternetQueryOption failed (Win32 {err}).");
                }

                // The call can return success while individual options fail (dwOptionError). A
                // partial read must not be captured as the "original" settings, so treat any
                // per-option error as a read failure rather than silently using a half-populated
                // snapshot.
                int queryOptionError = Marshal.PtrToStructure<INTERNET_PER_CONN_OPTION_LIST>(listPtr).dwOptionError;
                if (queryOptionError != 0)
                    throw new SystemProxyStoreException($"InternetQueryOption reported a per-option error (Win32 {queryOptionError}).");

                int flags = Marshal.ReadInt32(optionsPtr, 0 * optionSize + valueOffset);
                string proxyServer = ReadAndFreeString(optionsPtr, 1 * optionSize + valueOffset);
                string proxyBypass = ReadAndFreeString(optionsPtr, 2 * optionSize + valueOffset);
                string autoConfigUrl = ReadAndFreeString(optionsPtr, 3 * optionSize + valueOffset);

                return new WinInetProxySettings
                {
                    DirectConnection = (flags & PROXY_TYPE_DIRECT) != 0,
                    ProxyEnabled = (flags & PROXY_TYPE_PROXY) != 0,
                    AutoDetect = (flags & PROXY_TYPE_AUTO_DETECT) != 0,
                    AutoConfigUrl = (flags & PROXY_TYPE_AUTO_PROXY_URL) != 0 ? autoConfigUrl : string.Empty,
                    ProxyServer = proxyServer,
                    ProxyBypass = proxyBypass,
                };
            }
            finally
            {
                Marshal.FreeHGlobal(listPtr);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(optionsPtr);
        }
    }

    public void Write(WinInetProxySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        EnsureWindows();

        int flags = PROXY_TYPE_DIRECT;
        if (settings.ProxyEnabled) flags |= PROXY_TYPE_PROXY;
        if (settings.AutoConfigUrl.Length > 0) flags |= PROXY_TYPE_AUTO_PROXY_URL;
        if (settings.AutoDetect) flags |= PROXY_TYPE_AUTO_DETECT;

        int valueOffset = IntPtr.Size;
        int optionSize = valueOffset + 8;
        int count = 4;

        IntPtr optionsPtr = Marshal.AllocHGlobal(optionSize * count);
        IntPtr serverPtr = Marshal.StringToHGlobalUni(settings.ProxyServer);
        IntPtr bypassPtr = Marshal.StringToHGlobalUni(settings.ProxyBypass);
        IntPtr pacPtr = Marshal.StringToHGlobalUni(settings.AutoConfigUrl);
        try
        {
            WriteDwordOption(optionsPtr, 0, optionSize, valueOffset, INTERNET_PER_CONN_FLAGS, flags);
            WritePtrOption(optionsPtr, 1, optionSize, valueOffset, INTERNET_PER_CONN_PROXY_SERVER, serverPtr);
            WritePtrOption(optionsPtr, 2, optionSize, valueOffset, INTERNET_PER_CONN_PROXY_BYPASS, bypassPtr);
            WritePtrOption(optionsPtr, 3, optionSize, valueOffset, INTERNET_PER_CONN_AUTOCONFIG_URL, pacPtr);

            var list = new INTERNET_PER_CONN_OPTION_LIST
            {
                dwSize = Marshal.SizeOf<INTERNET_PER_CONN_OPTION_LIST>(),
                pszConnection = IntPtr.Zero,
                dwOptionCount = count,
                dwOptionError = 0,
                pOptions = optionsPtr,
            };

            int size = list.dwSize;
            IntPtr listPtr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(list, listPtr, false);
                if (!InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_PER_CONNECTION_OPTION, listPtr, size))
                    throw new SystemProxyStoreException($"InternetSetOption(PER_CONNECTION_OPTION) failed (Win32 {Marshal.GetLastWin32Error()}).");

                // A per-option write failure (dwOptionError) means the change only partially
                // landed; surface it so the manager reports a failure and keeps the backup for
                // restore rather than treating a half-applied write as success.
                int setOptionError = Marshal.PtrToStructure<INTERNET_PER_CONN_OPTION_LIST>(listPtr).dwOptionError;
                if (setOptionError != 0)
                    throw new SystemProxyStoreException($"InternetSetOption(PER_CONNECTION_OPTION) reported a per-option error (Win32 {setOptionError}).");

                // Notify running apps so new connections observe the change (no browser flag needed).
                InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
                InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
            }
            finally
            {
                Marshal.FreeHGlobal(listPtr);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(optionsPtr);
            Marshal.FreeHGlobal(serverPtr);
            Marshal.FreeHGlobal(bypassPtr);
            Marshal.FreeHGlobal(pacPtr);
        }
    }

    private static void WriteDwordOption(IntPtr basePtr, int index, int optionSize, int valueOffset, int option, int value)
    {
        Marshal.WriteInt32(basePtr, index * optionSize, option);
        Marshal.WriteInt64(basePtr, index * optionSize + valueOffset, 0);
        Marshal.WriteInt32(basePtr, index * optionSize + valueOffset, value);
    }

    private static void WritePtrOption(IntPtr basePtr, int index, int optionSize, int valueOffset, int option, IntPtr value)
    {
        Marshal.WriteInt32(basePtr, index * optionSize, option);
        Marshal.WriteInt64(basePtr, index * optionSize + valueOffset, 0);
        Marshal.WriteIntPtr(basePtr, index * optionSize + valueOffset, value);
    }

    private static string ReadAndFreeString(IntPtr basePtr, int offset)
    {
        IntPtr p = Marshal.ReadIntPtr(basePtr, offset);
        if (p == IntPtr.Zero) return string.Empty;
        string s = Marshal.PtrToStringUni(p) ?? string.Empty;
        GlobalFree(p); // WinINET allocates query result strings; the caller frees them.
        return s;
    }

    private static bool HasProxyPolicy(RegistryKey root)
    {
        if (!OperatingSystem.IsWindows()) return false;
        using RegistryKey? key = root.OpenSubKey(PolicyKeyPath);
        if (key is null) return false;
        return key.GetValue("ProxySettingsPerUser") is 0
            || key.GetValue("ProxyServer") is not null
            || key.GetValue("ProxyEnable") is not null
            || key.GetValue("AutoConfigURL") is not null;
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
            throw new SystemProxyStoreException("WinINET proxy settings are only available on Windows.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INTERNET_PER_CONN_OPTION_LIST
    {
        public int dwSize;
        public IntPtr pszConnection;
        public int dwOptionCount;
        public int dwOptionError;
        public IntPtr pOptions;
    }

    [DllImport("wininet.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "InternetQueryOptionW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InternetQueryOptionW(IntPtr hInternet, int dwOption, IntPtr lpBuffer, ref int lpdwBufferLength);

    [DllImport("wininet.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "InternetSetOptionW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InternetSetOptionW(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);
}

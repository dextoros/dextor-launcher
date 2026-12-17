using System.Runtime.InteropServices;

namespace DexTor.SessionHost;

/// <summary>The Windows keyboard state DexTor OS takes over at the VM start.</summary>
internal static partial class HostKeyboard
{
    private const int VkNumLock = 0x90;

    /// <summary>
    /// Whether Num Lock is on in Windows now; null when it cannot be read. The low bit of
    /// GetKeyState is the key's toggle state, read at every VM start.
    /// </summary>
    public static bool? NumLockOn()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            return (GetKeyState(VkNumLock) & 1) != 0;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [LibraryImport("user32.dll")]
    private static partial short GetKeyState(int virtualKey);
}

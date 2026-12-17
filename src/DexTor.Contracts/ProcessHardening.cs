using System.Runtime.InteropServices;

namespace DexTor.Contracts;

/// <summary>Start-up hardening for the copies of the launcher that run as administrator.</summary>
public static partial class ProcessHardening
{
    private const uint LoadLibrarySearchSystem32 = 0x00000800;

    /// <summary>
    /// From here on, a library asked for by name is looked for in System32 only.
    /// </summary>
    /// <remarks>
    /// By default Windows looks beside the program first, and the portable launcher lies
    /// wherever it was downloaded to. The program's own imports are already bound to System32
    /// by the .NET host (it is linked with that dependent-load flag) and DexTor's P/Invokes by
    /// <c>DefaultDllImportSearchPaths</c>; this covers libraries that Windows components load
    /// by name later, for the two modes that run elevated and show no window. A library given
    /// by its full path - the .NET runtime's own, in a folder build - loads as before.
    /// Best-effort: a refusal changes nothing else.
    /// </remarks>
    public static bool RestrictLibrarySearchToSystem32()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            return SetDefaultDllDirectories(LoadLibrarySearchSystem32);
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDefaultDllDirectories(uint directoryFlags);
}

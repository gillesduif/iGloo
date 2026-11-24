using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Igloo.Cli;

/// <summary>Keeps the machine stream to this process: a program it starts gets the null device, not the caller's pipes.</summary>
internal static partial class ProtocolHandles
{
    private const int StandardInput = -10;
    private const int StandardOutput = -11;
    private const int StandardError = -12;
    private const uint InheritFlag = 1;

    // Held for the life of the process: the standard handles point at it.
    private static SafeFileHandle? s_nullDevice;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetStdHandle(int nStdHandle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetStdHandle(int nStdHandle, nint hHandle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(nint hObject, uint dwMask, uint dwFlags);

    /// <summary>Returns the streams of the machine protocol and leaves the process's standard handles on the null device.</summary>
    internal static (TextReader Input, TextWriter Output, TextWriter Error) Detach()
    {
        // The console streams bind to the caller's pipes on first use and keep them.
        var streams = (Console.In, Console.Out, Console.Error);
        nint[] callers = [GetStdHandle(StandardInput), GetStdHandle(StandardOutput), GetStdHandle(StandardError)];
        s_nullDevice = File.OpenHandle("NUL", FileMode.Open, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Inheritable);
        var nullDevice = s_nullDevice.DangerousGetHandle();
        if (!SetStdHandle(StandardInput, nullDevice) || !SetStdHandle(StandardOutput, nullDevice) ||
            !SetStdHandle(StandardError, nullDevice))
            throw new IOException("The standard handles could not be detached from the machine stream.");
        // A started program must not hold the caller's pipes open either.
        foreach (var caller in callers)
            if (caller is not (0 or -1))
                _ = SetHandleInformation(caller, InheritFlag, 0);
        return streams;
    }
}

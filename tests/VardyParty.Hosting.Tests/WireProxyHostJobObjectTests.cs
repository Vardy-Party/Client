using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// The Windows JOBOBJECT_EXTENDED_LIMIT_INFORMATION layout must match the
/// Win32 definition exactly; a wrong size makes SetInformationJobObject fail
/// silently and the child outlives the app.
/// </summary>
public sealed class WireProxyHostJobObjectTests
{
    [Fact]
    public void ExtendedLimitInformation_HasWin32Size()
    {
        // Arrange
        var type = typeof(WireProxyHost).GetNestedType(
            "ExtendedLimitInformation",
            BindingFlags.NonPublic);
        Assert.NotNull(type);

        // Act
        var size = Marshal.SizeOf(type!);

        // Assert — BasicLimitInformation (64) + IO_COUNTERS (48) +
        // four SIZE_T memory values (32) = 144 bytes on x64 (112 on x86),
        // matching JOBOBJECT_EXTENDED_LIMIT_INFORMATION in winnt.h. (There is
        // no UiRestrictionsClass field; that is a separate info class.)
        Assert.Equal(IntPtr.Size == 8 ? 144 : 112, size);
    }

    [Fact]
    public void CreateKillOnCloseJob_AssignsTheProcess_AndClosingTheJobKillsIt()
    {
        // Arrange — Windows only; the Job Object API does not exist elsewhere.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var child = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c ping -n 60 127.0.0.1 >nul",
            UseShellExecute = false,
            CreateNoWindow = true
        })!;

        // Act
        var job = WireProxyHost.CreateKillOnCloseJob(child, NullLogger.Instance);
        var created = job != IntPtr.Zero;
        try
        {
            var inJob = IsProcessInJob(child.Handle, job, out var result) && result;
            var aliveBeforeClose = !child.HasExited;
            WireProxyHost.CloseJob(job);
            job = IntPtr.Zero;
            var exited = child.WaitForExit(TimeSpan.FromSeconds(10));

            // Assert
            Assert.True(created);
            Assert.True(inJob);
            Assert.True(aliveBeforeClose);
            Assert.True(exited);
        }
        finally
        {
            WireProxyHost.CloseJob(job);
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(
        IntPtr processHandle,
        IntPtr jobHandle,
        [MarshalAs(UnmanagedType.Bool)] out bool result);
}

using System.Reflection;
using System.Runtime.InteropServices;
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
        // four SIZE_T memory values (32) + UINT UiRestrictionsClass (4)
        // = 148 bytes of fields, rounded up to 152 by 8-byte alignment,
        // which is what C's sizeof yields and the driver expects.
        Assert.Equal(152u, (uint)size);
    }
}

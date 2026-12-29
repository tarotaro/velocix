using MultiLAN.Core.Detection;
using Xunit;

namespace MultiLAN.Core.Tests;

public sealed class InterfaceLuidResolverTests
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(-1, true)]
    [InlineData(12, false)]
    public void UnusableInputSkipsNativeLookup(int index, bool isWindows)
    {
        Assert.Null(InterfaceLuidResolver.Resolve(index, isWindows,
            (uint _, out ulong luid) => throw new InvalidOperationException()));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(87u)]
    public void OnlySuccessfulLookupReturnsTheFullNativeValue(uint status)
    {
        const ulong value = 0xfedcba9876543210;
        uint Convert(uint index, out ulong luid)
        {
            Assert.Equal(12u, index);
            luid = value;
            return status;
        }

        Assert.Equal(status == 0 ? value : (ulong?)null, InterfaceLuidResolver.Resolve(12, true, Convert));
    }
}

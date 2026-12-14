using AccessQr.SharedKernel.Domain;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class EntityTests
{
    [Fact]
    public void Keys_are_assigned_on_construction_and_GUID_v7_keys_sort_in_creation_order()
    {
        var previous = new TestEntity().Id;
        Assert.NotEqual(Guid.Empty, previous);
        Assert.Equal(7, previous.Version);
        Assert.Equal(0b10, previous.ToByteArray(bigEndian: true)[8] >> 6);

        for (var index = 0; index < 1000; index++)
        {
            var current = new TestEntity().Id;
            Assert.Equal(7, current.Version);
            Assert.Equal(0b10, current.ToByteArray(bigEndian: true)[8] >> 6);
            Assert.True(current.CompareTo(previous) > 0, $"{current} did not sort after {previous}.");
            previous = current;
        }
    }

    private sealed class TestEntity : Entity;
}

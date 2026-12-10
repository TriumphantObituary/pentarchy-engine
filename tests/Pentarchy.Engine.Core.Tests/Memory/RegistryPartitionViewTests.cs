using System;
using System.Threading.Tasks;
using Xunit;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Core.Primitives;

namespace Pentarchy.Engine.Core.Tests.Memory;

public class RegistryPartitionViewTests
{
    [Fact]
    public void ComputePartitions_Should_CoverAllPagesDisjointly()
    {
        using var registry = new WorldStateRegistry(pageCount: 10);
        var partitions = new RegistryPartitionView[3];

        int count = RegistryPartitionView.ComputePartitions(registry, partitions);

        Assert.Equal(3, count);
        Assert.Equal(0u, partitions[0].StartPageId);
        Assert.Equal(4, partitions[0].PageCount);
        Assert.Equal(4u, partitions[1].StartPageId);
        Assert.Equal(3, partitions[1].PageCount);
        Assert.Equal(7u, partitions[2].StartPageId);
        Assert.Equal(3, partitions[2].PageCount);
    }

    [Fact]
    public void PartitionView_Should_EnforceBoundaryIsolation()
    {
        using var registry = new WorldStateRegistry(pageCount: 4);
        var partition = new RegistryPartitionView(registry, startPageId: 1, pageCount: 2); // Pages 1, 2

        Assert.True(partition.Contains(1));
        Assert.True(partition.Contains(2));
        Assert.False(partition.Contains(0));
        Assert.False(partition.Contains(3));

        Assert.Throws<ArgumentOutOfRangeException>(() => partition.GetPage(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => partition.CommitAttribute(3, 0, new AttributeTuple("X", 1.0)));
        Assert.False(partition.TryFetchAttribute(0, 0, out _));

        partition.CommitAttribute(1, 0, new AttributeTuple("HP", 77.0));
        Assert.True(partition.TryFetchAttribute(1, 0, out AttributeTuple attr));
        Assert.Equal(77.0, attr.Value);
    }

    [Fact]
    public async Task ParallelFastBusPartitions_Should_MutateDisjointPagesLockFree()
    {
        const int pageCount = 64;
        using var registry = new WorldStateRegistry(pageCount);
        for (uint p = 0; p < pageCount; p++)
        {
            registry.AssignPageToEntity(p, entityId: p + 1, pageTypeMode: 0);
        }

        var partitions = new RegistryPartitionView[4];
        int count = RegistryPartitionView.ComputePartitions(registry, partitions);

        var tasks = new Task[count];
        for (int i = 0; i < count; i++)
        {
            RegistryPartitionView part = partitions[i];
            tasks[i] = Task.Run(() =>
            {
                for (uint p = part.StartPageId; p < part.EndPageIdExclusive; p++)
                {
                    part.CommitAttribute(p, 0, new AttributeTuple("Idx", p));
                }
            });
        }

        await Task.WhenAll(tasks);

        for (uint p = 0; p < pageCount; p++)
        {
            Assert.Equal((double)p, registry.FetchAttribute(p, 0).Value);
        }
    }
}

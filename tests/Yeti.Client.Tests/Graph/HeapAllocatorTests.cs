using Yeti.Backend;

namespace Yeti.Client.Tests.Graph;

/// <summary>
/// M23 A5 (D-077; docs/design/native-vulkan.md D4): the bindless heap's slot allocator, with no GPU: placeholders never
/// handed out, fresh slots in order, the free list last-in first-out, a freed slot held until the timeline passes the
/// value it was freed at, exhaustion without an exception.
/// </summary>
public class HeapAllocatorTests
{
    [Fact]
    public void Slot_zero_is_the_placeholder_and_fresh_slots_come_in_order()
    {
        var heap = new HeapAllocator(8);

        Assert.Equal([1u, 2u, 3u], new[] { heap.Allocate().Value, heap.Allocate().Value, heap.Allocate().Value });
        Assert.True(heap.IsLive(new HeapIndex(0)));
        Assert.False(heap.Free(new HeapIndex(0), 0)); // the placeholder can't be freed
        Assert.Equal(3, heap.LiveCount);
        Assert.Equal(4, heap.FreeCount);
    }

    [Fact]
    public void A_freed_slot_is_not_reused_until_the_timeline_reaches_its_value()
    {
        var heap = new HeapAllocator(16);
        var a = heap.Allocate();
        var b = heap.Allocate();

        Assert.True(heap.Free(a, releaseValue: 5));
        Assert.False(heap.IsLive(a));
        Assert.Equal(1, heap.PendingCount);
        Assert.Equal(3u, heap.Allocate().Value); // a is still pending: a fresh slot instead
        Assert.Equal(0, heap.Collect(4)); // the GPU is at 4: frame 5 may still read a
        Assert.NotEqual(a, heap.Allocate());

        Assert.Equal(1, heap.Collect(5));
        Assert.Equal(a, heap.Allocate());
        Assert.True(heap.IsLive(b));
    }

    [Fact]
    public void The_free_list_hands_back_the_most_recently_released_slot_first()
    {
        var heap = new HeapAllocator(16);
        var a = heap.Allocate();
        var b = heap.Allocate();
        var c = heap.Allocate();
        heap.Free(a, 1);
        heap.Free(c, 2);
        heap.Free(b, 3);

        Assert.Equal(2, heap.Collect(2)); // stops at b (value 3)
        Assert.Equal([c, a], new[] { heap.Allocate(), heap.Allocate() });
        Assert.Equal(1, heap.Collect(3));
        Assert.Equal(b, heap.Allocate());
    }

    [Fact]
    public void Freeing_twice_or_an_unknown_index_is_harmless()
    {
        var heap = new HeapAllocator(4);
        var a = heap.Allocate();

        Assert.True(heap.Free(a, 1));
        Assert.False(heap.Free(a, 1));
        Assert.False(heap.Free(HeapIndex.None, 1));
        Assert.False(heap.Free(new HeapIndex(99), 1));
        Assert.Equal(1, heap.PendingCount);
    }

    [Fact]
    public void An_exhausted_heap_returns_none_until_a_slot_is_collected()
    {
        var heap = new HeapAllocator(4);
        var slots = new[] { heap.Allocate(), heap.Allocate(), heap.Allocate() };

        Assert.Equal(HeapIndex.None, heap.Allocate());
        Assert.False(heap.Allocate().IsValid);
        heap.Free(slots[1], 7);
        Assert.Equal(HeapIndex.None, heap.Allocate()); // freed but pending: still full
        heap.Collect(7);
        Assert.Equal(slots[1], heap.Allocate());
        Assert.Equal(0, heap.FreeCount);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(4, 5)]
    [InlineData(4, -1)]
    public void Bad_sizes_are_refused(int capacity, int reserved) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new HeapAllocator(capacity, reserved));
}

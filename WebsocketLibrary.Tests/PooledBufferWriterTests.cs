using LucHeart.WebsocketLibrary.Utils;

namespace LucHeart.WebsocketLibrary.Tests;

public class PooledBufferWriterTests
{
    [Test]
    public async Task WrittenMemory_IsEmpty_BeforeAnythingIsWritten()
    {
        using var writer = new PooledBufferWriter();

        await Assert.That(writer.WrittenMemory.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Write_KeepsBytesInOrderAcrossSeveralAdvances()
    {
        using var writer = new PooledBufferWriter();

        foreach (var chunk in new[] { "abc"u8.ToArray(), "de"u8.ToArray(), "f"u8.ToArray() })
        {
            chunk.CopyTo(writer.GetSpan(chunk.Length));
            writer.Advance(chunk.Length);
        }

        await Assert.That(writer.WrittenMemory.ToArray()).IsEquivalentTo("abcdef"u8.ToArray());
    }

    /// <summary>
    /// The growth path copies into a freshly rented array. Getting that wrong silently truncates
    /// or corrupts every message past the initial capacity.
    /// </summary>
    [Test]
    public async Task Grows_WithoutLosingWhatWasAlreadyWritten()
    {
        using var writer = new PooledBufferWriter(initialCapacity: 16);

        var payload = Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray();

        // Written in small pieces so the writer has to grow repeatedly.
        for (var offset = 0; offset < payload.Length; offset += 100)
        {
            var length = Math.Min(100, payload.Length - offset);
            payload.AsSpan(offset, length).CopyTo(writer.GetSpan(length));
            writer.Advance(length);
        }

        await Assert.That(writer.WrittenMemory.ToArray()).IsEquivalentTo(payload);
    }

    [Test]
    public async Task GetSpan_HonoursTheRequestedSize()
    {
        using var writer = new PooledBufferWriter(initialCapacity: 16);

        await Assert.That(writer.GetSpan(9000).Length).IsGreaterThanOrEqualTo(9000);
    }

    [Test]
    public async Task GetMemory_HonoursTheRequestedSize()
    {
        using var writer = new PooledBufferWriter(initialCapacity: 16);

        await Assert.That(writer.GetMemory(9000).Length).IsGreaterThanOrEqualTo(9000);
    }

    [Test]
    public async Task Advance_PastTheEnd_Throws()
    {
        using var writer = new PooledBufferWriter(initialCapacity: 16);

        await Assert.That(() => writer.Advance(int.MaxValue)).ThrowsException();
    }

    [Test]
    public async Task Advance_Negative_Throws()
    {
        using var writer = new PooledBufferWriter();

        await Assert.That(() => writer.Advance(-1)).ThrowsException();
    }

    [Test]
    public async Task Dispose_IsSafeToCallTwice()
    {
        var writer = new PooledBufferWriter();
        writer.Dispose();

        // Returning the same pooled array twice would corrupt the pool for everyone else.
        await Assert.That(() => writer.Dispose()).ThrowsNothing();
    }
}

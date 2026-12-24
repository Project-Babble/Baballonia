using Baballonia.IPCameraCapture;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SerialCamera = Baballonia.SerialCameraCapture.SerialCameraCapture;

namespace Baballonia.Tests;

[TestClass]
public class CameraReadBufferTests
{
    [TestMethod]
    public void MjpegStorageGrowsWithIncompleteFramesAndRespectsFrameLimit()
    {
        var options = new IpCameraCaptureOptions { MaxFrameBufferSize = 70_000 };
        var buffer = new IpCameraCapture.FrameBuffer(options);
        Assert.AreEqual(0, buffer.Bytes.Length);
        var chunk = buffer.PrepareRead(0);
        Assert.AreEqual(options.ChunkBufferSize, chunk.Length);
        Assert.AreEqual(chunk.Length, buffer.Bytes.Length);
        chunk.Span.Fill(0x25);
        var second = buffer.PrepareRead(chunk.Length);
        Assert.AreEqual(options.ChunkBufferSize, second.Length);
        second.Span.Fill(0x57);
        var remainder = buffer.PrepareRead(2 * chunk.Length);
        Assert.AreEqual(options.MaxFrameBufferSize - 2 * chunk.Length, remainder.Length);
        Assert.AreEqual(options.MaxFrameBufferSize, buffer.Bytes.Length);
        Assert.IsTrue(chunk.Span.SequenceEqual(buffer.Bytes.AsSpan(0, chunk.Length)));
        Assert.IsTrue(second.Span.SequenceEqual(buffer.Bytes.AsSpan(chunk.Length, second.Length)));
        var grown = buffer.Bytes;
        buffer.PrepareRead(0);
        Assert.AreSame(grown, buffer.Bytes);
    }

    [TestMethod]
    public async Task SerialResyncPreservesEveryHeaderSplitAndLeavesPayloadUnread()
    {
        byte[] header = [0xff, 0xa0, 0xff, 0xa1, 0x34, 0x12, 0xff, 0xd8];
        for (var offset = 1; offset <= header.Length; offset++)
        {
            // Include a false FF candidate before the actual header.
            using var stream = new MemoryStream([.. new byte[offset], 0xff, 0x77, .. header, 0x93]);
            var buffer = new byte[2048];
            await stream.ReadExactlyAsync(buffer.AsMemory(0, header.Length));
            var actual = await SerialCamera.ResyncHeaderAsync(stream, buffer);
            Assert.AreEqual(0xd8ff1234a1ffa0ffUL, actual);
            Assert.AreEqual(0x93, stream.ReadByte());
        }
    }

    [TestMethod]
    public async Task SerialResyncReadsNoiseInBlocks()
    {
        using var stream = new CountingStream([.. new byte[1024], 0xff, 0xa0, 0xff, 0xa1, 4, 0, 0xff, 0xd8]);
        var header = await SerialCamera.ResyncHeaderAsync(stream, new byte[8]);
        Assert.AreEqual(0xd8ff0004a1ffa0ffUL, header);
        Assert.AreEqual(129, stream.Reads);
    }

    private sealed class CountingStream(byte[] data) : MemoryStream(data)
    {
        public int Reads { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}

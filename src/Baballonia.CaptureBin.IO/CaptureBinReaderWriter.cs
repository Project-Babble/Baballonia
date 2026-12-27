using System.Buffers;
using System.Runtime.InteropServices;

namespace Baballonia.CaptureBin.IO;

/// <summary>
/// Reader and writer for the custom Baballs capture .bin format.
/// Each record consists of a fixed-size <see cref="CaptureFrameHeader"/> followed by:
/// - Left JPEG payload (byte count = JpegDataLeftLength)
/// - Right JPEG payload (byte count = JpegDataRightLength)
/// </summary>
public static class CaptureBin
{
    private const int FileBufferSize = 256 * 1024;
    private const uint MaxJpegLength = 100 * 1024 * 1024u;
    private static readonly int HeaderSize = Marshal.SizeOf<CaptureFrameHeader>();

    public delegate void HeaderTransform(ref CaptureFrameHeader header);

    private static FileStream OpenSequentialRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileBufferSize, FileOptions.SequentialScan);

    private static FileStream OpenSequentialWrite(string path) =>
        new(path, FileMode.Create, FileAccess.Write, FileShare.None, FileBufferSize, FileOptions.SequentialScan);

    /// <summary>
    /// Enumerate frames from a .bin stream. Stops at EOF or first malformed record.
    /// The stream must be readable and positioned at the beginning of the file or record.
    /// </summary>
    private static IEnumerable<Frame> Read(Stream stream, bool requireComplete = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead) throw new ArgumentException(@"Stream not readable", nameof(stream));

        var headerBytes = new byte[HeaderSize];

        while (true)
        {
            var read = FillBuffer(stream, headerBytes);
            if (read == 0) yield break; // EOF cleanly at record boundary
            if (read < headerBytes.Length) break;

            var header = MemoryMarshal.Read<CaptureFrameHeader>(headerBytes);

            // Basic sanity checks
            if (header.JpegDataLeftLength > MaxJpegLength || header.JpegDataRightLength > MaxJpegLength)
                break;

            var left = ReadBytes(stream, (int)header.JpegDataLeftLength);
            if (left == null) break;
            var right = ReadBytes(stream, (int)header.JpegDataRightLength);
            if (right == null) break;

            yield return new Frame
            {
                Header = header,
                LeftJpeg = left,
                RightJpeg = right
            };
        }

        if (requireComplete) throw new InvalidDataException("Incomplete or invalid capture record.");
    }

    /// <summary>
    /// Write frames to a .bin stream. The stream must be writable.
    /// </summary>
    private static void Write(Stream stream, IEnumerable<Frame> frames)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(frames);
        if (!stream.CanWrite) throw new ArgumentException(@"Stream not writable", nameof(stream));

        foreach (var f in frames)
            WriteFrame(stream, f);
    }

    /// <summary>
    /// Append a single frame record to a writable stream without requiring a <see cref="Frame"/> wrapper.
    /// </summary>
    public static void WriteFrame(Stream stream, in CaptureFrameHeader header, ReadOnlySpan<byte> leftJpeg, ReadOnlySpan<byte> rightJpeg)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Span<byte> headerBytes = stackalloc byte[HeaderSize];

        var updatedHeader = header;
        updatedHeader.JpegDataLeftLength = (uint)leftJpeg.Length;
        updatedHeader.JpegDataRightLength = (uint)rightJpeg.Length;

        MemoryMarshal.Write(headerBytes, in updatedHeader);
        stream.Write(headerBytes);

        if (!leftJpeg.IsEmpty)
            stream.Write(leftJpeg);
        if (!rightJpeg.IsEmpty)
            stream.Write(rightJpeg);
    }

    /// <summary>
    /// Append a single frame record to a writable stream. Lets long captures stream to disk
    /// instead of holding every frame in memory.
    /// </summary>
    public static void WriteFrame(Stream stream, Frame f)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(f);
        WriteFrame(
            stream,
            in f.Header,
            f.LeftJpeg is not null ? f.LeftJpeg : ReadOnlySpan<byte>.Empty,
            f.RightJpeg is not null ? f.RightJpeg : ReadOnlySpan<byte>.Empty);
    }

    /// <summary>
    /// Convenience: read all frames from file path.
    /// </summary>
    public static List<Frame> ReadAll(string path)
    {
        using var fs = OpenSequentialRead(path);
        return Read(fs).ToList();
    }

    /// <summary>Stream a capture for training, rejecting incomplete records.</summary>
    public static IEnumerable<Frame> ReadCompleteFrames(string path)
    {
        using var fs = OpenSequentialRead(path);
        foreach (var frame in Read(fs, requireComplete: true))
            yield return frame;
    }

    /// <summary>
    /// Stream complete capture records directly from <paramref name="inputPath"/> into <paramref name="output"/>
    /// using a pooled transfer buffer without allocating per-frame objects or JPEG arrays.
    /// Throws <see cref="InvalidDataException"/> on any truncated or corrupt record.
    /// </summary>
    public static int CopyCompleteFrames(
        string inputPath,
        Stream output,
        HeaderTransform? transformHeader = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputPath);
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanWrite) throw new ArgumentException(@"Stream not writable", nameof(output));

        using var input = OpenSequentialRead(inputPath);
        return CopyCompleteFrames(input, output, transformHeader, cancellationToken);
    }

    /// <summary>
    /// Stream complete capture records directly from <paramref name="input"/> into <paramref name="output"/>
    /// using a pooled transfer buffer without allocating per-frame objects or JPEG arrays.
    /// Throws <see cref="InvalidDataException"/> on any truncated or corrupt record.
    /// </summary>
    public static int CopyCompleteFrames(
        Stream input,
        Stream output,
        HeaderTransform? transformHeader = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        if (!input.CanRead) throw new ArgumentException(@"Stream not readable", nameof(input));
        if (!output.CanWrite) throw new ArgumentException(@"Stream not writable", nameof(output));

        Span<byte> headerBytes = stackalloc byte[HeaderSize];
        var copyBuffer = ArrayPool<byte>.Shared.Rent(FileBufferSize);
        try
        {
            var frameCount = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var read = FillBuffer(input, headerBytes);
                if (read == 0)
                    return frameCount;
                if (read < HeaderSize)
                    throw new InvalidDataException("Incomplete or invalid capture record.");

                var header = MemoryMarshal.Read<CaptureFrameHeader>(headerBytes);
                if (header.JpegDataLeftLength > MaxJpegLength || header.JpegDataRightLength > MaxJpegLength)
                    throw new InvalidDataException("Incomplete or invalid capture record.");

                if (transformHeader != null)
                {
                    transformHeader(ref header);
                    MemoryMarshal.Write(headerBytes, in header);
                }

                output.Write(headerBytes);

                var payloadRemaining = (long)header.JpegDataLeftLength + header.JpegDataRightLength;
                while (payloadRemaining > 0)
                {
                    var toRead = (int)Math.Min(copyBuffer.Length, payloadRemaining);
                    var n = input.Read(copyBuffer, 0, toRead);
                    if (n <= 0)
                        throw new InvalidDataException("Incomplete or invalid capture record.");
                    output.Write(copyBuffer, 0, n);
                    payloadRemaining -= n;
                }

                frameCount++;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copyBuffer);
        }
    }

    /// <summary>
    /// Convenience: write all frames to file path (overwrites).
    /// </summary>
    public static void WriteAll(string path, IEnumerable<Frame> frames)
    {
        // this throws if for some reason there is no parent dir for "path"
        Directory.CreateDirectory(Directory.GetParent(path)!.ToString());
        using var fs = OpenSequentialWrite(path);
        Write(fs, frames);
    }

    /// <summary>
    /// Concatenate multiple .bin files into a single output file by appending raw bytes in order.
    /// </summary>
    public static void Concatenate(string outputPath, params string[] inputPaths)
    {
        ArgumentNullException.ThrowIfNull(outputPath);
        ArgumentNullException.ThrowIfNull(inputPaths);
        if (inputPaths.Length == 0) throw new ArgumentException(@"No input files provided", nameof(inputPaths));

        using var outStream = OpenSequentialWrite(outputPath);
        var buffer = ArrayPool<byte>.Shared.Rent(FileBufferSize);
        try
        {
            foreach (var inPath in inputPaths)
            {
                if (string.IsNullOrWhiteSpace(inPath)) continue;
                using var inStream = OpenSequentialRead(inPath);
                int read;
                while ((read = inStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    outStream.Write(buffer, 0, read);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int FillBuffer(Stream s, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = s.Read(buffer.Slice(total));
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static byte[]? ReadBytes(Stream s, int length)
    {
        if (length == 0) return [];
        var data = new byte[length];
        int total = 0;
        while (total < length)
        {
            int n = s.Read(data, total, length - total);
            if (n <= 0) return null;
            total += n;
        }
        return data;
    }
}

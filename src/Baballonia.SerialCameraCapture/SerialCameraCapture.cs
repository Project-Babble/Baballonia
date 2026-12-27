using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System.Buffers.Binary;
using System.IO.Ports;
using System.Numerics;
using Capture = Baballonia.SDK.Capture;

namespace Baballonia.SerialCameraCapture;

/// <summary>
/// Serial Camera capture class intended for use on Desktop platforms
/// Babble-board specific implementation, assumes a fixed camera size of 240x240
/// </summary>
public sealed class SerialCameraCapture(string source, ILogger<SerialCameraCapture> logger) : Capture(source, logger)
{
    private const int BaudRate = 3000000;
    private const int InitialBufferSize = 32 * 1024;
    private const int MaxPacketBufferSize = 6 + ushort.MaxValue;
    private const ulong EtvrHeader = 0xd8ff0000a1ffa0ff, EtvrHeaderMask = 0xffff0000ffffffff;
    private static readonly int JpegSizeShift = BitOperations.TrailingZeroCount(~EtvrHeaderMask);
    private readonly object _lifecycle = new();
    private Thread? _reader;
    private volatile bool _stopRequested;
    private int _isDisposed;

    private readonly SerialPort _serialPort = new()
    {
        PortName = source,
        BaudRate = BaudRate,
        ReadTimeout = SerialPort.InfiniteTimeout,
        ReadBufferSize = 65536,
    };

    public override Task<bool> StartCapture()
    {
        lock (_lifecycle)
        {
            if (IsDisposed) return Task.FromResult(false);
            if (_reader?.IsAlive == true) return Task.FromResult(IsReady);

            Logger.LogDebug("Starting serial camera capture on port {PortName}", Source);
            try
            {
                _stopRequested = false;
                if (!_serialPort.IsOpen)
                {
                    Logger.LogDebug("Opening serial port {PortName}", Source);
                    _serialPort.Open();
                    Logger.LogDebug("Serial port {PortName} opened successfully", Source);
                }

                IsReady = true;
                var stream = _serialPort.BaseStream;
                Logger.LogDebug("Starting data loop for serial camera on port {PortName}", Source);
                _reader = new Thread(() => DataLoop(stream))
                {
                    IsBackground = true,
                    Name = "Serial camera capture"
                };
                _reader.Start();

                Logger.LogDebug("Serial camera capture started on port {PortName}", Source);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Failed to start serial camera capture on port {PortName}", Source);
                IsReady = false;
            }

            return Task.FromResult(IsReady);
        }
    }

    private void DataLoop(Stream stream)
    {
        var buffer = GC.AllocateUninitializedArray<byte>(InitialBufferSize);
        var count = 0;
        try
        {
            while (!_stopRequested && _serialPort.IsOpen)
            {
                var read = stream.Read(buffer, count, buffer.Length - count);
                if (read <= 0 || _stopRequested) break;
                count += read;

                var data = buffer.AsSpan(0, count);
                var pos = 0;
                var latestJpegStart = -1;
                var latestJpegLength = 0;
                var requiredCapacity = 0;

                while (pos < count)
                {
                    var next = data[pos..].IndexOf((byte)0xff);
                    if (next < 0)
                    {
                        pos = count;
                        break;
                    }

                    pos += next;
                    if (count - pos < sizeof(ulong))
                    {
                        break;
                    }

                    var header = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(pos, sizeof(ulong)));
                    if ((header & EtvrHeaderMask) != EtvrHeader)
                    {
                        pos++;
                        continue;
                    }

                    var jpegSize = (ushort)(header >> JpegSizeShift);
                    if (jpegSize < 4)
                    {
                        pos++;
                        continue;
                    }

                    var packetLength = 6 + jpegSize;
                    if (count - pos < packetLength)
                    {
                        requiredCapacity = packetLength;
                        break;
                    }

                    var jpegStart = pos + 6;
                    if (BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(jpegStart + jpegSize - 2, 2)) == 0xd9ff)
                    {
                        latestJpegStart = jpegStart;
                        latestJpegLength = jpegSize;
                        pos += packetLength;
                    }
                    else
                    {
                        pos++;
                    }
                }

                if (latestJpegStart >= 0 && !_stopRequested)
                {
                    var mode = PreferGrayscale ? ImreadModes.Grayscale : ImreadModes.Color;
                    Mat? frame = null;
                    try
                    {
                        frame = Cv2.ImDecode(buffer.AsSpan(latestJpegStart, latestJpegLength), mode);
                        if (frame.Empty())
                        {
                            frame.Dispose();
                        }
                        else
                        {
                            SetRawMat(frame);
                        }
                    }
                    catch (OpenCVException ex)
                    {
                        frame?.Dispose();
                        Logger.LogDebug(ex, "Serial camera frame decode failed on port {PortName}", Source);
                    }
                }

                var remaining = count - pos;
                if (remaining > 0 && pos > 0)
                {
                    Buffer.BlockCopy(buffer, pos, buffer, 0, remaining);
                }
                count = remaining;

                if (requiredCapacity > buffer.Length)
                {
                    var capacity = Math.Min(MaxPacketBufferSize, Math.Max(requiredCapacity, buffer.Length * 2));
                    var nextBuffer = GC.AllocateUninitializedArray<byte>(capacity);
                    if (count > 0) Buffer.BlockCopy(buffer, 0, nextBuffer, 0, count);
                    buffer = nextBuffer;
                }
                else if (count >= buffer.Length)
                {
                    count = 0;
                }
            }
        }
        catch (Exception ex)
        {
            if (!_stopRequested && IsReady)
            {
                Logger.LogWarning(ex, "Serial camera read failed on port {PortName}", Source);
            }
        }
        finally
        {
            IsReady = false;
            ClearRawMat();
            if (!_stopRequested)
            {
                try
                {
                    if (_serialPort.IsOpen) _serialPort.Close();
                }
                catch (Exception ex)
                {
                    Logger.LogDebug(ex, "Failed to close serial port {PortName}", Source);
                }
            }
        }
    }

    internal static async ValueTask<ulong> ResyncHeaderAsync(Stream stream, Memory<byte> buffer)
    {
        // Keep the next possible FF-prefixed header. Only request enough bytes to complete
        // that header, as a larger blocking serial read could delay the next good frame.
        var window = buffer[..sizeof(ulong)];
        while (true)
        {
            var next = window.Span[1..].IndexOf((byte)0xff);
            var keep = next < 0 ? 0 : window.Length - (next + 1);
            if (keep != 0) window.Span[^keep..].CopyTo(window.Span);
            await stream.ReadExactlyAsync(window[keep..]).ConfigureAwait(false);
            var header = BinaryPrimitives.ReadUInt64LittleEndian(window.Span);
            if ((header & EtvrHeaderMask) == EtvrHeader) return header;
        }
    }

    public override Task<bool> StopCapture()
    {
        lock (_lifecycle)
        {
            _stopRequested = true;
            IsReady = false;
            bool closed;
            try
            {
                _serialPort.Close();
                closed = true;
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Failed to close serial port {PortName}", Source);
                closed = false;
            }

            if (_reader != null && _reader != Thread.CurrentThread)
            {
                _reader.Join(250);
            }

            ClearRawMat();
            return Task.FromResult(closed);
        }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0) return;
        _stopRequested = true;
        IsReady = false;
        try
        {
            _serialPort.Dispose();
        }
        catch (Exception ex)
        {
            // On unplug the driver can fail while draining an already closed device.
            Logger.LogDebug(ex, "Failed to dispose disconnected serial port {PortName}", Source);
        }
        finally
        {
            if (_reader != null && _reader != Thread.CurrentThread)
            {
                _reader.Join(250);
            }
            base.Dispose();
        }
    }
}

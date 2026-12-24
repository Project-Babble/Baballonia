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
    private const ulong EtvrHeader = 0xd8ff0000a1ffa0ff, EtvrHeaderMask = 0xffff0000ffffffff;
    private int _isDisposed;

    private readonly SerialPort _serialPort = new()
    {
        PortName = source,
        BaudRate = BaudRate,
        ReadTimeout = SerialPort.InfiniteTimeout,
    };

    public override Task<bool> StartCapture()
    {
        Logger.LogDebug("Starting serial camera capture...");
        Logger.LogDebug("Port Name: '" + source + "'");

        try
        {
            Logger.LogDebug("Opening serial port '" + source + "'");
            _serialPort.Open();
            Logger.LogDebug("Serial port opened successfully");

            IsReady = true;
            Logger.LogDebug("Starting data loop for serial camera");
            _ = DataLoop(_serialPort.BaseStream);

            Logger.LogDebug("Starting serial camera started!");
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to start serial camera capture on port '" + source + "'");
            IsReady = false;
        }

        return Task.FromResult(IsReady);
    }

    private async Task DataLoop(Stream stream)
    {
        var buffer = new byte[2048];
        try
        {
            while (_serialPort.IsOpen)
            {
                await stream.ReadExactlyAsync(buffer.AsMemory(0, sizeof(ulong))).ConfigureAwait(false);
                var header = BinaryPrimitives.ReadUInt64LittleEndian(buffer);
                while ((header & EtvrHeaderMask) != EtvrHeader)
                {
                    await stream.ReadExactlyAsync(buffer.AsMemory(0, 1)).ConfigureAwait(false);
                    header = header >> 8 | (ulong)buffer[0] << 56;
                }

                var jpegSize = (ushort)(header >> BitOperations.TrailingZeroCount(~EtvrHeaderMask));
                if (jpegSize < 4) continue;
                if (buffer.Length < jpegSize)
                    Array.Resize(ref buffer, jpegSize);

                BinaryPrimitives.WriteUInt16LittleEndian(buffer, 0xd8ff);
                await stream.ReadExactlyAsync(buffer.AsMemory(2, jpegSize - 2)).ConfigureAwait(false);
                if (BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(jpegSize - 2, 2)) != 0xd9ff)
                    continue;

                var frame = Mat.FromImageData(buffer.AsSpan(0, jpegSize), ImreadModes.Color);
                if (frame.Empty()) frame.Dispose();
                else SetRawMat(frame);
            }
        }
        catch (Exception ex)
        {
            if (IsReady)
            {
                Logger.LogWarning(ex, "Serial camera read failed");
                await StopCapture().ConfigureAwait(false);
            }
        }
    }

    public override Task<bool> StopCapture()
    {
        IsReady = false;
        try
        {
            _serialPort.Close();
            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to close serial port");
            return Task.FromResult(false);
        }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0) return;
        IsReady = false;
        try
        {
            _serialPort.Dispose();
        }
        catch (Exception ex)
        {
            // On unplug the driver can fail while draining an already closed device.
            Logger.LogDebug(ex, "Failed to dispose disconnected serial port");
        }
        finally
        {
            base.Dispose();
        }
    }
}

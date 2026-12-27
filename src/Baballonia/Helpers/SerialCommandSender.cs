using Baballonia.Contracts;
using System;
using System.IO;
using System.IO.Ports;
using System.Text;
using System.Threading;

namespace Baballonia.Helpers;

public class SerialCommandSender : ICommandSender
{
    private const int DefaultBaudRate = 115200; // esptool-rs: Setting baud rate higher than 115,200 can cause issues
    private const int MaxReadWaitMs = 50;
    private readonly SerialPort _serialPort;
    private readonly AutoResetEvent _dataReceivedEvent = new(false);
    private int _disposed;

    public SerialCommandSender(string port)
    {
        _serialPort = new SerialPort(port, DefaultBaudRate)
        {
            // Set serial port parameters
            DataBits = 8,
            StopBits = StopBits.One,
            Parity = Parity.None,
            Handshake = Handshake.None,

            // Set read/write timeouts
            ReadTimeout = 30000,
            WriteTimeout = 30000,
            Encoding = Encoding.UTF8
        };

        _serialPort.DataReceived += OnDataReceived;

        int maxRetries = 5;
        const int sleepTimeInMs = 50;
        while (maxRetries > 0)
        {
            try
            {
                _serialPort.Open();
                _serialPort.DiscardInBuffer();
                _serialPort.DiscardOutBuffer();
                break;
            }
            catch (Exception ex)
            {
                switch (ex)
                {
                    case FileNotFoundException:
                    case UnauthorizedAccessException:
                        maxRetries--;
                        Thread.Sleep(sleepTimeInMs);
                        break;

                    case IOException:
                    case InvalidOperationException:
                        maxRetries = 0;
                        break;

                    default:
                        Dispose();
                        throw;
                }
            }
        }
    }

    private void OnDataReceived(object sender, SerialDataReceivedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        try
        {
            _dataReceivedEvent.Set();
        }
        catch (ObjectDisposedException)
        {
            // Ignore events racing with disposal.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            _serialPort.DataReceived -= OnDataReceived;
            if (_serialPort.IsOpen)
                _serialPort.Close();

            _serialPort.Dispose();
        }
        catch (IOException) { }
        finally
        {
            try { _dataReceivedEvent.Set(); } catch (ObjectDisposedException) { }
            _dataReceivedEvent.Dispose();
        }
    }

    public string ReadLine(TimeSpan timeout)
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || !_serialPort.IsOpen)
                return "";

            if (_serialPort.BytesToRead == 0)
            {
                var waitMs = timeout <= TimeSpan.Zero
                    ? 0
                    : (int)Math.Min(timeout.TotalMilliseconds, MaxReadWaitMs);
                if (waitMs > 0)
                    _dataReceivedEvent.WaitOne(waitMs);
            }

            if (Volatile.Read(ref _disposed) != 0 || !_serialPort.IsOpen)
                return "";

            if (_serialPort.BytesToRead > 0)
            {
                return _serialPort.ReadExisting().Trim();
            }

            return "";
        }
        catch (Exception ex)
        {
            switch (ex)
            {
                case IOException:
                case InvalidOperationException:
                case OperationCanceledException:
                    return ""; // Port is closed or disposed

                default:
                    throw;
            }
        }
    }

    public void WriteLine(string payload)
    {
        _serialPort.DiscardInBuffer();

        // Convert the payload to bytes
        byte[] payloadBytes = Encoding.UTF8.GetBytes(payload);

        // Write the payload to the serial port
        const int chunkSize = 256;
        for (int i = 0; i < payloadBytes.Length; i += chunkSize)
        {
            int length = Math.Min(chunkSize, payloadBytes.Length - i);
            _serialPort.Write(payloadBytes, i, length);
            Thread.Sleep(50); // Small pause between chunks
        }
    }
}

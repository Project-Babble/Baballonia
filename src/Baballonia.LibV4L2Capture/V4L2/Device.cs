using System.Runtime.InteropServices;

namespace Baballonia.LibV4L2Capture.V4L2;


public class Device : IDisposable {
    public void Dispose()
    {
        if (_fileDescriptor < 0) return;
        StopCapture();

        for (var i = 0; i < _bufferStarts.Length; i++)
        {
            if (_bufferStarts[i] != IntPtr.Zero && _bufferStarts[i] != -1 && _bufferLengths[i] > 0)
                NativeMethods.munmap(_bufferStarts[i], _bufferLengths[i]);
        }

        Data.v4l2_requestbuffers req = default;
        req.count = 0;
        req.type = v4l2_buf_type.V4L2_BUF_TYPE_VIDEO_CAPTURE;
        req.memory = v4l2_memory.V4L2_MEMORY_MMAP;
        NativeMethods.v4l2_ioctl_safe(_fileDescriptor, Ioctl.VIDIOC_REQBUFS, ref req);

        _bufferCount = 0;

        if (_fileDescriptor >= 0)
        {
            NativeMethods.v4l2_close(_fileDescriptor);
            _fileDescriptor = -1;
        }


    }

    private static readonly v4l2_pix_fmt[] SupportedFormats = [v4l2_pix_fmt.V4L2_PIX_FMT_MJPEG, v4l2_pix_fmt.V4L2_PIX_FMT_YUYV];

    private const int O_RDWR = 2;
    private const int EINTR = 4;
    private const uint V4L2_FRMSIZE_TYPE_DISCRETE = 1;

    public string Address { get; private set; }
    public v4l2_pix_fmt PixelFormat => CurrentFormat.pix.pixelformat;
    public Data.v4l2_format CurrentFormat { get; private set; }

    private int _fileDescriptor = -1;

    private IntPtr[] _bufferStarts = [];
    private uint[] _bufferLengths = [];
    private uint _bufferCount;

    public static Device? Connect(string address)
    {
        var device = new Device
        {
            Address = address
        };

        if (!device.AttemptOpen())
            return null;
        try
        {
            return Configure(device);
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    private static Device Configure(Device device)
    {
        var caps = device.GetCapabilities();

        if (!caps.HasFlag(V4L2Capabilities.VIDEO_CAPTURE)) throw new Exception("Device cannot capture video");

        if (!caps.HasFlag(V4L2Capabilities.STREAMING)) throw new Exception("Device does not support streaming (required for mmap or userptr buffers)");

        var formats = device.GetFormats().Where(f => SupportedFormats.Contains(f.pixelformat)).ToList();

        if (formats.Count <= 0) throw new Exception($"Device does not support {string.Join(", ", SupportedFormats.Select(f => Enum.GetName(typeof(v4l2_pix_fmt), f)))}");

        formats.Sort((a, b) =>
        {
            var indexA = Array.IndexOf(SupportedFormats, a.pixelformat);
            var indexB = Array.IndexOf(SupportedFormats, b.pixelformat);
            return indexA.CompareTo(indexB);
        });

        var current = device.GetCurrentFormat().pix;
        Data.v4l2_frmivalenum best = default;
        var hasBest = false;
        double bestFps = -1;
        ulong bestResolution = 0;

        foreach (var fmt in formats)
        {
            var pixelFormat = fmt.pixelformat;
            var candidate = SelectFormat(pixelFormat, current,
                device.EnumerateFrameSizes(pixelFormat), device.EnumerateFrameIntervals);
            var fps = GetIntervalFps(candidate);
            var resolution = (ulong)candidate.width * candidate.height;

            if (!hasBest)
            {
                best = candidate;
                bestFps = fps;
                bestResolution = resolution;
                hasBest = true;
                continue;
            }

            if (fps > bestFps + 0.001)
            {
                best = candidate;
                bestFps = fps;
                bestResolution = resolution;
            }
            else if (Math.Abs(fps - bestFps) <= 0.001 && fps > 0)
            {
                const ulong modestResolutionLimit = 640UL * 480UL;
                var candidatePreferYuyv = pixelFormat == v4l2_pix_fmt.V4L2_PIX_FMT_YUYV && resolution <= modestResolutionLimit;
                var bestPreferYuyv = best.pixel_format == v4l2_pix_fmt.V4L2_PIX_FMT_YUYV && bestResolution <= modestResolutionLimit;
                if ((candidatePreferYuyv && !bestPreferYuyv) ||
                    (candidatePreferYuyv == bestPreferYuyv && resolution > bestResolution))
                {
                    best = candidate;
                    bestFps = fps;
                    bestResolution = resolution;
                }
            }
        }

        device.SetFormat(best);
        return device;
    }

    private static double GetIntervalFps(Data.v4l2_frmivalenum interval) => interval.type switch
    {
        v4l2_frmivaltypes.V4L2_FRMIVAL_TYPE_DISCRETE when interval.discrete.numerator > 0
            => (double)interval.discrete.denominator / interval.discrete.numerator,
        v4l2_frmivaltypes.V4L2_FRMIVAL_TYPE_CONTINUOUS or v4l2_frmivaltypes.V4L2_FRMIVAL_TYPE_STEPWISE
            when interval.stepwise.min.numerator > 0
            => (double)interval.stepwise.min.denominator / interval.stepwise.min.numerator,
        _ => 0
    };

    internal static Data.v4l2_frmivalenum SelectFormat(v4l2_pix_fmt pixelFormat, Data.v4l2_pix_format current,
        IEnumerable<Data.v4l2_frmsizeenum> sizes,
        Func<v4l2_pix_fmt, uint, uint, List<Data.v4l2_frmivalenum>> enumerateIntervals)
    {
        // Some drivers don't enumerate intervals. Let S_FMT adjust the current dimensions
        // to the requested pixel format instead of sending a zero-sized, unknown format.
        var bestInterval = new Data.v4l2_frmivalenum
        {
            pixel_format = pixelFormat,
            width = current.width,
            height = current.height
        };
        double maxFps = 0;
        uint maxResolution = 0;

        foreach (var size in sizes)
        {
            // Continuous and stepwise sizes store min/max width in the same union.
            if (size.type != V4L2_FRMSIZE_TYPE_DISCRETE) continue;
            var intervals = enumerateIntervals(pixelFormat, size.discrete.width, size.discrete.height);
            foreach (var interval in intervals)
            {
                double fps;
                switch (interval.type)
                {
                    case v4l2_frmivaltypes.V4L2_FRMIVAL_TYPE_DISCRETE:
                        fps = (double)interval.discrete.denominator / interval.discrete.numerator;
                        break;
                    case v4l2_frmivaltypes.V4L2_FRMIVAL_TYPE_CONTINUOUS:
                    case v4l2_frmivaltypes.V4L2_FRMIVAL_TYPE_STEPWISE:
                        fps = (double)interval.stepwise.min.denominator / interval.stepwise.min.numerator;
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }
                var resolution = size.discrete.width * size.discrete.height;

                if (fps > maxFps || (Math.Abs(fps - maxFps) < 0.001 && resolution > maxResolution))
                {
                    maxFps = fps;
                    maxResolution = resolution;
                    bestInterval = interval;
                }
            }
        }

        return bestInterval;
    }

    public Data.v4l2_capability GetCapabilities()
    {
        Data.v4l2_capability cap = default;
        var ret = NativeMethods.v4l2_ioctl_safe(_fileDescriptor, Ioctl.VIDIOC_QUERYCAP, ref cap);

        if (ret < 0) throw new Exception($"VIDIOC_QUERYCAP failed: errno={Marshal.GetLastWin32Error()}");
        return cap;
    }

    public List<Data.v4l2_fmtdesc> GetFormats()
    {
        var formats = new List<Data.v4l2_fmtdesc>();
        uint index = 0;
        var type = v4l2_buf_type.V4L2_BUF_TYPE_VIDEO_CAPTURE;

        while (true)
        {
            // declare fmt inside unsafe
            Data.v4l2_fmtdesc fmt = default;
            fmt.index = index;
            fmt.type = type;
            fmt.flags = 0;
            fmt.pixelformat = 0;

            var ret = NativeMethods.v4l2_ioctl_safe(_fileDescriptor, Ioctl.VIDIOC_ENUM_FMT, ref fmt);
            if (ret < 0) break; // no more formats

            formats.Add(fmt);
            index++;
        }

        return formats;
    }

    private Data.v4l2_format GetCurrentFormat()
    {
        Data.v4l2_format fmt = default;
        fmt.type = v4l2_buf_type.V4L2_BUF_TYPE_VIDEO_CAPTURE;

        var ret = NativeMethods.v4l2_ioctl_safe(_fileDescriptor, Ioctl.VIDIOC_G_FMT, ref fmt);
        if (ret < 0) throw new Exception($"VIDIOC_G_FMT failed: errno={Marshal.GetLastWin32Error()}");

        return fmt;
    }

    public void SetFormat(Data.v4l2_frmivalenum format)
    {
        Data.v4l2_format fmt = default;
        fmt.type = v4l2_buf_type.V4L2_BUF_TYPE_VIDEO_CAPTURE;
        fmt.pix.width = format.width;
        fmt.pix.height = format.height;
        fmt.pix.pixelformat = format.pixel_format;

        var ret = NativeMethods.v4l2_ioctl_safe(_fileDescriptor, Ioctl.VIDIOC_S_FMT, ref fmt);
        if (ret < 0) throw new Exception($"VIDIOC_S_FMT failed: errno={Marshal.GetLastWin32Error()}");
        if (!SupportedFormats.Contains(fmt.pix.pixelformat))
            throw new NotSupportedException($"Camera negotiated unsupported pixel format {fmt.pix.pixelformat}");

        CurrentFormat = fmt;

        if (format.type != 0)
        {
            var timePerFrame = format.type == v4l2_frmivaltypes.V4L2_FRMIVAL_TYPE_DISCRETE
                ? format.discrete
                : format.stepwise.min;
            if (timePerFrame.numerator > 0 && timePerFrame.denominator > 0)
            {
                Data.v4l2_streamparm parm = default;
                parm.type = v4l2_buf_type.V4L2_BUF_TYPE_VIDEO_CAPTURE;
                parm.capture.timeperframe = timePerFrame;
                // Best-effort: some drivers do not support VIDIOC_S_PARM.
                NativeMethods.v4l2_ioctl_safe(_fileDescriptor, Ioctl.VIDIOC_S_PARM, ref parm);
            }
        }
    }

    public List<Data.v4l2_frmsizeenum> EnumerateFrameSizes(v4l2_pix_fmt pixelformat)
    {
        var sizes = new List<Data.v4l2_frmsizeenum>();
        uint index = 0;

        while (true)
        {
            Data.v4l2_frmsizeenum fsize = default;
            fsize.index = index;
            fsize.pixel_format = pixelformat;

            var ret = NativeMethods.v4l2_ioctl_safe(_fileDescriptor, Ioctl.VIDIOC_ENUM_FRAMESIZES, ref fsize);

            if (ret < 0) break;
            sizes.Add(fsize);
            index++;
        }

        return sizes;
    }

    public List<Data.v4l2_frmivalenum> EnumerateFrameIntervals(v4l2_pix_fmt pixelformat, uint width, uint height)
    {
        var intervals = new List<Data.v4l2_frmivalenum>();
        uint index = 0;

        while (true)
        {
            Data.v4l2_frmivalenum fival = default;
            fival.index = index;
            fival.pixel_format = pixelformat;
            fival.width = width;
            fival.height = height;

            var ret = NativeMethods.v4l2_ioctl_safe(_fileDescriptor, Ioctl.VIDIOC_ENUM_FRAMEINTERVALS, ref fival);

            if (ret < 0) break;
            intervals.Add(fival);
            index++;
        }

        return intervals;
    }

    private Data.v4l2_requestbuffers GetBuffers()
    {
        Data.v4l2_requestbuffers req = default;
        req.count = 3;
        req.type = v4l2_buf_type.V4L2_BUF_TYPE_VIDEO_CAPTURE;
        req.memory = v4l2_memory.V4L2_MEMORY_MMAP;

        var ret = NativeMethods.v4l2_ioctl_safe(_fileDescriptor, Ioctl.VIDIOC_REQBUFS, ref req);
        if (ret < 0) throw new Exception($"VIDIOC_REQBUFS failed: errno={Marshal.GetLastWin32Error()}");

        return req;
    }

    public void InitMMapBuffers()
    {
        var req = GetBuffers();
        _bufferCount = req.count;

        _bufferStarts = new IntPtr[_bufferCount];
        _bufferLengths = new uint[_bufferCount];

        for (uint i = 0; i < _bufferCount; i++)
        {
            Data.v4l2_buffer buf = default;
            buf.type = v4l2_buf_type.V4L2_BUF_TYPE_VIDEO_CAPTURE;
            buf.memory = v4l2_memory.V4L2_MEMORY_MMAP;
            buf.index = i;

            var ret = NativeMethods.v4l2_ioctl_safe(_fileDescriptor, Ioctl.VIDIOC_QUERYBUF, ref buf);
            if (ret < 0) throw new Exception($"VIDIOC_QUERYBUF failed: errno={Marshal.GetLastWin32Error()}");

            _bufferLengths[i] = buf.length;
            _bufferStarts[i] = NativeMethods.mmap(
                IntPtr.Zero, buf.length,
                Prot.PROT_READ | Prot.PROT_WRITE,
                MapFlags.MAP_SHARED,
                _fileDescriptor, new IntPtr(buf.offset));

            if (_bufferStarts[i] == -1) throw new Exception($"mmap failed: errno={Marshal.GetLastWin32Error()}");
        }
    }

    public void QueueAllBuffers()
    {
        for (uint i = 0; i < _bufferCount; i++)
        {
            Data.v4l2_buffer buf = default;
            buf.type = v4l2_buf_type.V4L2_BUF_TYPE_VIDEO_CAPTURE;
            buf.memory = v4l2_memory.V4L2_MEMORY_MMAP;
            buf.index = i;

            var ret = NativeMethods.v4l2_ioctl_safe(_fileDescriptor, Ioctl.VIDIOC_QBUF, ref buf);
            if (ret < 0) throw new Exception($"VIDIOC_QBUF failed: errno={Marshal.GetLastWin32Error()}");
        }
    }

    public void StartStreaming()
    {
        var type = v4l2_buf_type.V4L2_BUF_TYPE_VIDEO_CAPTURE;
        var ret = NativeMethods.v4l2_ioctl_safe(_fileDescriptor, Ioctl.VIDIOC_STREAMON, ref type);
        if (ret < 0) throw new Exception($"VIDIOC_STREAMON failed: errno={Marshal.GetLastWin32Error()}");
    }

    public bool FrameReady(int timeoutMs = 0)
    {
        var descriptor = new Data.pollfd { fd = _fileDescriptor, events = Data.POLLIN };
        var ret = NativeMethods.poll(ref descriptor, 1, timeoutMs);
        if (ret < 0)
        {
            var error = Marshal.GetLastWin32Error();
            if (error == EINTR) return false;
            throw new Exception($"poll failed: errno={error}");
        }

        // An invalid descriptor makes every poll return immediately, even with a timeout.
        var revents = descriptor.revents;
        if ((revents & (Data.POLLERR | Data.POLLHUP | Data.POLLNVAL)) != 0)
            throw new Exception("Device disconnected or error on file descriptor");

        return (revents & Data.POLLIN) != 0;
    }

    // The mapped memory belongs to the driver again when the callback returns.
    internal void ReadLatestFrame(Action<IntPtr, int> process, int timeoutMs)
    {
        if (!FrameReady(timeoutMs)) return;

        // Avoid decoding stale frames after a stall. Bound the drain to one ring of buffers.
        for (var i = 0; i < _bufferCount; i++)
        {
            Data.v4l2_buffer buf = default;
            buf.type = v4l2_buf_type.V4L2_BUF_TYPE_VIDEO_CAPTURE;
            buf.memory = v4l2_memory.V4L2_MEMORY_MMAP;
            var ret = NativeMethods.v4l2_ioctl_safe(_fileDescriptor, Ioctl.VIDIOC_DQBUF, ref buf);
            if (ret != 0) throw new Exception($"VIDIOC_DQBUF failed: errno={Marshal.GetLastWin32Error()}");
            try
            {
                if (i + 1 < _bufferCount && FrameReady()) continue;
                if (buf.index < _bufferCount && buf.bytesused > 0 && buf.bytesused <= _bufferLengths[buf.index])
                    process(_bufferStarts[buf.index], checked((int)buf.bytesused));
                return;
            }
            finally
            {
                ret = NativeMethods.v4l2_ioctl_safe(_fileDescriptor, Ioctl.VIDIOC_QBUF, ref buf);
                if (ret < 0) throw new Exception($"VIDIOC_QBUF failed: errno={Marshal.GetLastWin32Error()}");
            }
        }
    }

    public void StopStreaming()
    {
        var type = v4l2_buf_type.V4L2_BUF_TYPE_VIDEO_CAPTURE;
        var ret = NativeMethods.v4l2_ioctl_safe(_fileDescriptor, Ioctl.VIDIOC_STREAMOFF, ref type);
        //if (ret < 0) throw new Exception($"VIDIOC_STREAMOFF failed: errno={Marshal.GetLastWin32Error()}");
    }

    public void StartCapture()
    {
        InitMMapBuffers();
        QueueAllBuffers();
        StartStreaming();
    }

    public void StopCapture()
    {
        StopStreaming();
    }

    private bool AttemptOpen()
    {
        _fileDescriptor = NativeMethods.v4l2_open(Address, O_RDWR);
        return _fileDescriptor >= 0;
    }
}

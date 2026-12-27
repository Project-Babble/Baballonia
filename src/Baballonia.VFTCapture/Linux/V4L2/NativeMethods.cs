using System.Runtime.InteropServices;

namespace Baballonia.VFTCapture.Linux.V4L2;

internal static class NativeMethods {
    [DllImport("libv4l2.so.0", SetLastError = true, CallingConvention = CallingConvention.Cdecl)]
    public static extern int v4l2_open(string file, int flags);

    [DllImport("libv4l2.so.0", SetLastError = true, CallingConvention = CallingConvention.Cdecl)]
    public static extern int v4l2_close(int fd);

    [DllImport("libv4l2.so.0", SetLastError = true, CallingConvention = CallingConvention.Cdecl)]
    public static extern int v4l2_ioctl(int fd, uint request, IntPtr arg);

    [DllImport("libv4l2.so.0", SetLastError = true, CallingConvention = CallingConvention.Cdecl)]
    public static extern int v4l2_read(int fd, byte[] buffer, int size);

    private const int EINTR = 4;

    public static int v4l2_ioctl_safe<T>(int fd, uint request, ref T arg)
        where T : unmanaged
    {
        unsafe
        {
            fixed (T* p = &arg)
            {
                int ret;
                do
                {
                    ret = v4l2_ioctl(fd, request, (IntPtr)p);
                } while (ret == -1 && Marshal.GetLastPInvokeError() == EINTR);
                return ret;
            }
        }
    }


    [DllImport("libc", SetLastError = true)]
    public static extern IntPtr mmap(
        IntPtr addr,
        uint length,
        Prot prot,
        MapFlags flags,
        int fd,
        IntPtr offset);

    [DllImport("libc", SetLastError = true)]
    public static extern int munmap(IntPtr addr, uint length);

    [DllImport("libc", SetLastError = true)]
    public static extern int poll(ref Data.pollfd descriptor, nuint nfds, int timeout);
}

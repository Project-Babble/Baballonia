using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;

namespace Baballonia;

public static class Utils
{
    public const int EyeRawExpressions = 6;
    public const int FaceRawExpressions = 45;
    public const int FramesForEyeInference = 4;

    public static readonly bool IsSupportedDesktopOS = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    public const int MobileWidth = 975;

    private const string k_chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    // Timer resolution helpers
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Interoperability", "CA1401:PInvokesShouldNotBeVisible"), System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Security", "CA2118:ReviewSuppressUnmanagedCodeSecurityUsage"), SuppressUnmanagedCodeSecurity]
    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod", SetLastError = true)]
    public static extern uint TimeBeginPeriod(uint uMilliseconds);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Interoperability", "CA1401:PInvokesShouldNotBeVisible"), System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Security", "CA2118:ReviewSuppressUnmanagedCodeSecurityUsage"), SuppressUnmanagedCodeSecurity]
    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod", SetLastError = true)]
    public static extern uint TimeEndPeriod(uint uMilliseconds);

    // Proc memory read helpers
    public const int ProcessVmRead = 0x0010;

    [DllImport("kernel32.dll")]
    public static extern IntPtr OpenProcess(int dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll")]
    public static extern bool ReadProcessMemory(int hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, int dwSize, ref int lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeleteFile(string lpFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    public static extern uint GetFileAttributes(string lpFileName);

    public static readonly bool HasAdmin = OperatingSystem.IsWindows() && new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    // A fresh Linux profile may not have ~/.config or Documents yet. Resolve the
    // intended paths before creating them so startup never writes into the install directory.
    private static readonly string AppDataDirectory = Environment.GetFolderPath(
        Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);

    public static readonly string UserAccessibleDataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify),
        "ProjectBabble");

    public static readonly string PersistentDataDirectory = IsSupportedDesktopOS
        ? Path.Combine(AppDataDirectory, "ProjectBabble")
        : AppContext.BaseDirectory;

    public static readonly string ModelsDirectory = IsSupportedDesktopOS
        ? Path.Combine(PersistentDataDirectory, "Models")
        : AppContext.BaseDirectory;

    public static readonly string ModelDataDirectory = IsSupportedDesktopOS
        ? Path.Combine(PersistentDataDirectory, "ModelData")
        : AppContext.BaseDirectory;

    public static readonly string ProfilesDirectory = IsSupportedDesktopOS
        ? Path.Combine(PersistentDataDirectory, "Profiles")
        : AppContext.BaseDirectory;

    public static readonly string VrcftLibsDirectory = Path.Combine(AppDataDirectory,
        "VRCFaceTracking",
        "CustomLibs");

    public static string GetAppVersion(Assembly? assembly = null)
    {
        var target = assembly ?? typeof(Utils).Assembly;
        var informational = target
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plusIndex = informational.IndexOf('+');
            if (plusIndex >= 0)
                informational = informational[..plusIndex];
            informational = informational.Trim().TrimStart('v', 'V');
            if (!string.IsNullOrEmpty(informational))
                return informational;
        }

        return target.GetName().Version?.ToString() ?? "unknown";
    }

    public static void ExtractEmbeddedResource(Assembly assembly, string resourceName, string file, bool overwrite = false)
    {
        // Extract the embedded model if it isn't already present
        if (File.Exists(file) && !overwrite) return;

        using var stm = assembly
            .GetManifestResourceStream(resourceName);

        using Stream outFile = File.Create(file);

        const int sz = 4096;
        var buf = new byte[sz];
        while (true)
        {
            if (stm == null) throw new FileNotFoundException(file);
            var nRead = stm.Read(buf, 0, sz);
            if (nRead < 1)
                break;
            outFile.Write(buf, 0, nRead);
        }
    }

    public static void OpenUrl(string url) => OpenUrl(url, Process.Start);

    internal static void OpenUrl(string url, Func<ProcessStartInfo, Process?> start)
    {
        if (!IsSupportedDesktopOS) return;

        try
        {
            start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception ex)
        {
            // A missing log directory or desktop opener must not take down the UI.
            Trace.TraceWarning("Could not open {0}: {1}", url, ex.Message);
        }
    }

    public static string RandomString(int length = 6)
    {
        return new string(Enumerable.Repeat(k_chars, length).Select(s => s[Random.Shared.Next(s.Length)]).ToArray());
    }

    public static string GenerateMD5(string filepath)
    {
        // Credit to delta for this method https://github.com/XDelta/
        using var stream = File.OpenRead(filepath);
        using var md5 = MD5.Create();
        var hash = md5.ComputeHash(stream);
        return BitConverter.ToString(hash).Replace("-", "");
    }
}

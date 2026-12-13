using System.Runtime.InteropServices;

namespace OpenAiChat;

/// <summary>One sample of local machine metrics. GPU fields are null when no NVIDIA GPU / driver is present.</summary>
public sealed record SystemSample(
    ulong RamUsed, ulong RamTotal,
    ulong? VramUsed, ulong? VramTotal,
    int? GpuTempC, int? GpuUtilPct, string? GpuName);

/// <summary>
/// Samples local system metrics: physical RAM (GlobalMemoryStatusEx) and,
/// when an NVIDIA driver is installed, VRAM / temperature / utilization via
/// NVML (nvml.dll ships with the driver in System32). Multiple GPUs are
/// summed for memory and use the hottest / busiest value for temp and load.
/// NOTE: these are metrics of THIS machine — they describe the model server
/// only when it runs locally.
/// </summary>
public static class SystemMetrics
{
    private static readonly object Sync = new();
    private static bool _nvmlTried;
    private static bool _nvmlOk;
    private static IntPtr[] _gpus = Array.Empty<IntPtr>();
    private static string? _gpuName;

    /// <summary>Take a sample. Safe to call from any thread; never throws.</summary>
    public static SystemSample Sample()
    {
        ulong ramUsed = 0, ramTotal = 0;
        try
        {
            var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref ms))
            {
                ramTotal = ms.ullTotalPhys;
                ramUsed = ms.ullTotalPhys - ms.ullAvailPhys;
            }
        }
        catch { /* leave zeros */ }

        ulong? vramUsed = null, vramTotal = null;
        int? temp = null, util = null;
        lock (Sync)
        {
            EnsureNvml();
            if (_nvmlOk)
            {
                try
                {
                    ulong used = 0, total = 0;
                    int maxTemp = -1, maxUtil = -1;
                    foreach (var dev in _gpus)
                    {
                        if (nvmlDeviceGetMemoryInfo(dev, out var mem) == 0)
                        {
                            used += mem.used;
                            total += mem.total;
                        }
                        if (nvmlDeviceGetTemperature(dev, 0 /* GPU sensor */, out var t) == 0)
                            maxTemp = Math.Max(maxTemp, (int)t);
                        if (nvmlDeviceGetUtilizationRates(dev, out var u) == 0)
                            maxUtil = Math.Max(maxUtil, (int)u.gpu);
                    }
                    if (total > 0) { vramUsed = used; vramTotal = total; }
                    if (maxTemp >= 0) temp = maxTemp;
                    if (maxUtil >= 0) util = maxUtil;
                }
                catch { _nvmlOk = false; }
            }
        }

        return new SystemSample(ramUsed, ramTotal, vramUsed, vramTotal, temp, util, _gpuName);
    }

    private static void EnsureNvml()
    {
        if (_nvmlTried) return;
        _nvmlTried = true;
        try
        {
            if (nvmlInit_v2() != 0) return;
            if (nvmlDeviceGetCount_v2(out var count) != 0 || count == 0) return;
            var list = new List<IntPtr>();
            for (uint i = 0; i < count; i++)
                if (nvmlDeviceGetHandleByIndex_v2(i, out var h) == 0) list.Add(h);
            _gpus = list.ToArray();
            _nvmlOk = _gpus.Length > 0;

            if (_nvmlOk)
            {
                var buf = new byte[96];
                if (nvmlDeviceGetName(_gpus[0], buf, (uint)buf.Length) == 0)
                {
                    var name = System.Text.Encoding.ASCII.GetString(buf).TrimEnd('\0');
                    _gpuName = _gpus.Length > 1 ? $"{name} (+{_gpus.Length - 1})" : name;
                }
            }
        }
        catch
        {
            // DllNotFoundException / EntryPointNotFoundException: no NVIDIA driver
            _nvmlOk = false;
        }
    }

    // ---------- Win32 ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    // ---------- NVML ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory { public ulong total; public ulong free; public ulong used; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization { public uint gpu; public uint memory; }

    [DllImport("nvml.dll")] private static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetCount_v2(out uint count);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint temp);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization util);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetName(IntPtr device, byte[] name, uint length);
}

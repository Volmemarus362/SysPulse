using System.Runtime.InteropServices;
using System.Text;

namespace SysPulse.Services;

public sealed class GpuReading
{
    public string Name = "";
    public double Load, TempC, MemUsedMb, MemTotalMb, PowerW, FanPercent, ClockMhz;
}

/// <summary>Прямое чтение телеметрии NVIDIA через NVML (nvml.dll из драйвера). Без прав администратора.</summary>
public sealed class NvmlSensor : IDisposable
{
    private const int NVML_SUCCESS = 0;
    private const int NVML_TEMPERATURE_GPU = 0;
    private const int NVML_CLOCK_SM = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization { public uint Gpu; public uint Memory; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfo { public ulong Total; public ulong Free; public ulong Used; }

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlInit_v2();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlShutdown();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetCount_v2(out uint deviceCount);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetName(IntPtr device, [Out] byte[] name, uint length);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint temp);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out Utilization utilization);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out MemoryInfo memory);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint power);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetFanSpeed(IntPtr device, out uint speed);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetClockInfo(IntPtr device, int type, out uint clock);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nvmlErrorString(int result);

    private IntPtr _device;
    private bool _initialized;
    private bool _disposed;

    public bool Available { get; private set; }
    public string Status { get; private set; } = "";
    public string Name { get; private set; } = "";

    public NvmlSensor()
    {
        try
        {
            int r = nvmlInit_v2();
            if (r != NVML_SUCCESS)
            {
                Status = "NVML init: " + Error(r);
                return;
            }
            _initialized = true;
            r = nvmlDeviceGetCount_v2(out uint count);
            if (r != NVML_SUCCESS || count == 0)
            {
                Status = "nvmlDeviceGetCount: " + Error(r);
                return;
            }
            r = nvmlDeviceGetHandleByIndex_v2(0, out _device);
            if (r != NVML_SUCCESS)
            {
                Status = "handle: " + Error(r);
                return;
            }
            var buf = new byte[128];
            if (nvmlDeviceGetName(_device, buf, (uint)buf.Length) == NVML_SUCCESS)
            {
                int len = Array.IndexOf(buf, (byte)0);
                if (len < 0) len = buf.Length;
                Name = Encoding.UTF8.GetString(buf, 0, len).Trim();
            }
            Available = true;
            Status = "ok";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Status = "nvml.dll недоступна: " + ex.Message;
            Available = false;
        }
        catch (Exception ex)
        {
            Status = ex.Message;
            Available = false;
        }
    }

    public bool TryRead(out GpuReading reading)
    {
        reading = new GpuReading { Name = Name };
        if (!Available || _disposed) return false;
        try
        {
            uint temp;
            int r = nvmlDeviceGetTemperature(_device, NVML_TEMPERATURE_GPU, out temp);
            if (r != NVML_SUCCESS) { Status = "temperature: " + Error(r); return false; }
            var util = new Utilization();
            r = nvmlDeviceGetUtilizationRates(_device, out util);
            if (r != NVML_SUCCESS) { Status = "utilization: " + Error(r); return false; }

            reading.TempC = temp;
            reading.Load = util.Gpu;

            if (nvmlDeviceGetMemoryInfo(_device, out var mem) == NVML_SUCCESS)
            {
                reading.MemTotalMb = mem.Total / 1048576.0;
                reading.MemUsedMb = mem.Used / 1048576.0;
            }
            if (nvmlDeviceGetPowerUsage(_device, out uint mw) == NVML_SUCCESS) reading.PowerW = mw / 1000.0;
            if (nvmlDeviceGetFanSpeed(_device, out uint fan) == NVML_SUCCESS) reading.FanPercent = fan;
            if (nvmlDeviceGetClockInfo(_device, NVML_CLOCK_SM, out uint clk) == NVML_SUCCESS) reading.ClockMhz = clk;
            Status = "ok";
            return true;
        }
        catch (Exception ex)
        {
            Status = ex.Message;
            Available = false;
            return false;
        }
    }

    private static string Error(int result)
    {
        try
        {
            IntPtr p = nvmlErrorString(result);
            return p == IntPtr.Zero ? result.ToString() : Marshal.PtrToStringAnsi(p) ?? result.ToString();
        }
        catch { return result.ToString(); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_initialized)
        {
            try { nvmlShutdown(); } catch { }
            _initialized = false;
        }
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PulseEye.Services;

/// <summary>
/// Загрузка процессора (общая и по логическим потокам) по циклам простоя, как в Диспетчере задач.
/// Счётчики времени Windows пополняются по тикам таймера и на части систем теряют большую часть нагрузки,
/// поэтому NtQuerySystemInformation — запасной способ на случай, когда циклы недоступны.
/// </summary>
public sealed class CpuSensor
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPerformanceInformation
    {
        public long IdleTime;
        public long KernelTime;
        public long UserTime;
        public long DpcTime;
        public long InterruptTime;
        public uint InterruptCount;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int systemInformationClass, IntPtr systemInformation, int systemInformationLength, out int returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool QueryIdleProcessorCycleTime(ref int bufferLength, [Out] ulong[] idleCycles);

    private readonly double _cyclesPerSecond = ReadNominalFrequency();
    private ulong[]? _prevIdleCycles;
    private long _prevTimestamp;
    private readonly int _count = Environment.ProcessorCount;
    private readonly long[] _prevIdle;
    private readonly long[] _prevKernel;
    private readonly long[] _prevUser;
    private bool _primed;
    private IntPtr _buffer;
    private int _structSize;

    public double Total { get; private set; }
    public double[] Cores { get; }

    public CpuSensor()
    {
        _prevIdle = new long[_count];
        _prevKernel = new long[_count];
        _prevUser = new long[_count];
        Cores = new double[_count];
        _structSize = Marshal.SizeOf<ProcessorPerformanceInformation>();
        _buffer = Marshal.AllocHGlobal(_structSize * _count);
    }

    public bool Sample() => SampleCycles() || SampleTimes();

    private static double ReadNominalFrequency()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return Convert.ToDouble(key?.GetValue("~MHz") ?? 0) * 1e6;
        }
        catch { return 0; }
    }

    private bool SampleCycles()
    {
        var idle = new ulong[_count];
        int length = _count * sizeof(ulong);
        if (_cyclesPerSecond <= 0 || !QueryIdleProcessorCycleTime(ref length, idle) || length != _count * sizeof(ulong))
        {
            _prevIdleCycles = null;
            return false;
        }
        long now = Stopwatch.GetTimestamp();
        if (_prevIdleCycles is { } prev && now > _prevTimestamp)
        {
            double cycles = Stopwatch.GetElapsedTime(_prevTimestamp, now).TotalSeconds * _cyclesPerSecond;
            for (int i = 0; i < _count; i++)
                Cores[i] = idle[i] >= prev[i] ? Math.Clamp((1 - (idle[i] - prev[i]) / cycles) * 100, 0, 100) : 0;
            Total = Cores.Average();
        }
        _prevIdleCycles = idle;
        _prevTimestamp = now;
        _primed = false;
        return true;
    }

    private bool SampleTimes()
    {
        if (_buffer == IntPtr.Zero) return false;
        int status = NtQuerySystemInformation(8, _buffer, _structSize * _count, out _);
        if (status != 0) return false;

        double sum = 0;
        for (int i = 0; i < _count; i++)
        {
            var info = Marshal.PtrToStructure<ProcessorPerformanceInformation>(_buffer + i * _structSize);
            if (!_primed)
            {
                _prevIdle[i] = info.IdleTime;
                _prevKernel[i] = info.KernelTime;
                _prevUser[i] = info.UserTime;
                Cores[i] = 0;
                continue;
            }
            long idle = info.IdleTime - _prevIdle[i];
            long kernel = info.KernelTime - _prevKernel[i];
            long user = info.UserTime - _prevUser[i];
            long total = kernel + user;
            double usage = total > 0 ? Fmt.Clamp((total - idle) * 100.0 / total, 0, 100) : 0;
            Cores[i] = usage;
            sum += usage;
            _prevIdle[i] = info.IdleTime;
            _prevKernel[i] = info.KernelTime;
            _prevUser[i] = info.UserTime;
        }
        if (_primed) Total = sum / _count;
        _primed = true;
        return true;
    }

    ~CpuSensor()
    {
        if (_buffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_buffer);
            _buffer = IntPtr.Zero;
        }
    }
}

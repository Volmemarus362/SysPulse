using System.Runtime.InteropServices;

namespace SysPulse.Services;

/// <summary>Загрузка процессора (общая и по логическим потокам) через NtQuerySystemInformation.</summary>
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

    public bool Sample()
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

using System;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;

namespace OmenFans
{
    public interface ISensors : IDisposable
    {
        int? ReadCpu();
        int? ReadGpu();
        bool GpuAsleep { get; }
    }

    /// <summary>CPU temperature from the AMD driver, GPU temperature from the NVIDIA driver.</summary>
    public sealed class Sensors : ISensors
    {
        readonly AmdCpu cpu = new AmdCpu();
        readonly NvidiaGpu gpu = new NvidiaGpu();

        public int? ReadCpu() { return cpu.Read(); }
        public int? ReadGpu() { return gpu.Read(); }
        public bool GpuAsleep { get { return gpu.Asleep; } }
        public void Dispose() { cpu.Dispose(); gpu.Dispose(); }
    }

    /// <summary>Reads the APU's CPU sensor through AMD's ADL library.</summary>
    sealed class AmdCpu : IDisposable
    {
        const int SensorCpu = 32, SensorCount = 256;
        const int DataSize = 4 + SensorCount * 8;

        delegate IntPtr AllocCallback(int size);
        // Kept in a static field: ADL holds on to the pointer, the GC must not collect it.
        static readonly AllocCallback Alloc = size => Marshal.AllocCoTaskMem(size);

        IntPtr context, buffer = Marshal.AllocHGlobal(DataSize);
        int adapter = -1;

        public int? Read()
        {
            try
            {
                if (context == IntPtr.Zero && ADL2_Main_Control_Create(Alloc, 1, out context) != 0)
                {
                    context = IntPtr.Zero;
                    return null;
                }
                if (adapter >= 0)
                {
                    int? value = Query(adapter);
                    if (value == null) Reset();   // driver restarted: reconnect on next read
                    return value;
                }
                int count;
                if (ADL2_Adapter_NumberOfAdapters_Get(context, out count) == 0)
                    for (int i = 0; i < count; i++)
                    {
                        int? value = Query(i);
                        if (value != null) { adapter = i; return value; }
                    }
                Reset();
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            return null;
        }

        int? Query(int index)
        {
            for (int i = 0; i < DataSize; i += 4) Marshal.WriteInt32(buffer, i, 0);
            Marshal.WriteInt32(buffer, DataSize);
            if (ADL2_New_QueryPMLogData_Get(context, index, buffer) != 0) return null;
            if (Marshal.ReadInt32(buffer, 4 + SensorCpu * 8) == 0) return null;
            int value = Marshal.ReadInt32(buffer, 8 + SensorCpu * 8);
            return value > 0 && value < 130 ? value : (int?)null;
        }

        void Reset()
        {
            if (context != IntPtr.Zero) ADL2_Main_Control_Destroy(context);
            context = IntPtr.Zero;
            adapter = -1;
        }

        public void Dispose()
        {
            Reset();
            Marshal.FreeHGlobal(buffer);
        }

        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int ADL2_Main_Control_Create(AllocCallback callback, int connectedOnly, out IntPtr context);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int ADL2_Main_Control_Destroy(IntPtr context);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr context, out int count);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int ADL2_New_QueryPMLogData_Get(IntPtr context, int adapter, IntPtr data);
    }

    /// <summary>Reads the GPU temperature through NVML, leaving a sleeping GPU asleep.</summary>
    sealed class NvidiaGpu : IDisposable
    {
        const int BatteryIntervalMs = 20000;

        readonly Stopwatch sinceRead = new Stopwatch();
        IntPtr device;
        bool ready, located;
        uint devNode;
        int? last;

        public bool Asleep { get; private set; }

        public int? Read()
        {
            try
            {
                Asleep = IsAsleep();
                if (Asleep) return last = null;
                // On battery, frequent queries could keep the GPU from going to sleep.
                if (last != null && OnBattery() && sinceRead.ElapsedMilliseconds < BatteryIntervalMs) return last;

                if (!ready)
                {
                    if (nvmlInit_v2() != 0) return last = null;
                    ready = true;
                    if (nvmlDeviceGetHandleByIndex_v2(0, out device) != 0) { Reset(); return last = null; }
                }
                uint value;
                if (nvmlDeviceGetTemperature(device, 0, out value) != 0) { Reset(); return last = null; }
                sinceRead.Restart();
                return last = (int)value;
            }
            catch (DllNotFoundException) { return last = null; }
            catch (EntryPointNotFoundException) { return last = null; }
        }

        bool IsAsleep()
        {
            if (!located)
            {
                located = true;
                using (var searcher = new ManagementObjectSearcher("SELECT Name, PNPDeviceID FROM Win32_VideoController"))
                {
                    var gpu = searcher.Get().Cast<ManagementObject>()
                        .FirstOrDefault(o => ((string)o["Name"] ?? "").Contains("NVIDIA"));
                    if (gpu == null || CM_Locate_DevNodeW(out devNode, (string)gpu["PNPDeviceID"], 0) != 0) devNode = 0;
                }
            }
            if (devNode == 0) return false;
            var key = new PropertyKey { Id = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Pid = 32 };   // DEVPKEY_Device_PowerData
            var data = new byte[256];
            uint type, size = (uint)data.Length;
            if (CM_Get_DevNode_PropertyW(devNode, ref key, out type, data, ref size, 0) != 0) return false;
            return BitConverter.ToInt32(data, 4) == 4;   // PowerDeviceD3
        }

        static bool OnBattery()
        {
            var status = new byte[12];
            return GetSystemPowerStatus(status) && status[0] == 0;
        }

        void Reset()
        {
            if (ready) nvmlShutdown();
            ready = false;
        }

        public void Dispose() { Reset(); }

        [StructLayout(LayoutKind.Sequential)]
        struct PropertyKey { public Guid Id; public uint Pid; }

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlInit_v2();
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlShutdown();
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint value);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint devNode, string id, uint flags);
        [DllImport("cfgmgr32.dll")] static extern int CM_Get_DevNode_PropertyW(uint devNode, ref PropertyKey key, out uint type, byte[] data, ref uint size, uint flags);
        [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(byte[] status);
    }
}

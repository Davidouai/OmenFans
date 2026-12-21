using System;
using System.Linq;
using System.Management;

namespace OmenFans
{
    /// <summary>Fan speeds are expressed in "levels": 1 level = 100 rpm.</summary>
    public sealed class FanLimits
    {
        /// <summary>
        /// Slowest steady speed, measured on board 88D1: at level 4 both fans stall and restart in a loop.
        /// Level 0 stops the fan.
        /// </summary>
        public const int Slowest = 8;

        public int CpuMax = 55, GpuMax = 55;
    }

    public interface IFanBios : IDisposable
    {
        FanLimits GetLimits();
        byte[] GetLevels();
        void SetLevels(byte cpu, byte gpu);
        void BeginManual();
        void SetAuto();
    }

    public sealed class BiosException : Exception
    {
        public BiosException(string message) : base(message) { }
    }

    /// <summary>
    /// Talks to the HP BIOS through its WMI interface (root\wmi, hpqBIntM).
    /// No kernel driver involved; requires administrator rights.
    /// </summary>
    public sealed class HpBios : IFanBios
    {
        /// <summary>Sent instead of a speed, leaves that fan to the firmware while the other one stays fixed.</summary>
        public const byte AutoLevel = 0xFF;

        const uint Command = 0x20008;
        const uint GetFanLevel = 0x2D, SetFanLevel = 0x2E, GetFanTable = 0x2F;
        const uint SetMaxFan = 0x27, SetThermalMode = 0x1A, GetSystemData = 0x28;
        static readonly byte[] Sign = { 0x53, 0x45, 0x43, 0x55 };

        readonly ManagementClass dataClass;
        readonly ManagementObject methods;
        readonly byte defaultMode;

        public HpBios()
        {
            var scope = new ManagementScope(@"\\.\root\wmi");
            scope.Connect();
            dataClass = new ManagementClass(scope, new ManagementPath("hpqBDataIn"), null);
            using (var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM hpqBIntM")))
                methods = searcher.Get().Cast<ManagementObject>().FirstOrDefault();
            if (methods == null)
                throw new BiosException("HP BIOS interface not found.");
            // Byte 3 is the thermal policy version: 0 = older models, 1 = current ones.
            defaultMode = Call(GetSystemData, new byte[4], 128)[3] == 0 ? (byte)0x00 : (byte)0x30;
        }

        /// <summary>Reads the top speeds from the BIOS's own fan curve.</summary>
        public FanLimits GetLimits()
        {
            var table = Call(GetFanTable, new byte[4], 128);
            var limits = new FanLimits();
            int count = Math.Min((int)table[1], (table.Length - 2) / 3);
            if (count == 0) return limits;
            int cpu = Enumerable.Range(0, count).Max(i => (int)table[2 + i * 3]);
            int gpu = Enumerable.Range(0, count).Max(i => (int)table[3 + i * 3]);
            if (cpu >= 30 && cpu <= 80) limits.CpuMax = cpu;
            if (gpu >= 30 && gpu <= 80) limits.GpuMax = gpu;
            return limits;
        }

        public byte[] GetLevels()
        {
            var d = Call(GetFanLevel, new byte[4], 128);
            return new[] { d[0], d[1] };
        }

        public void SetLevels(byte cpu, byte gpu)
        {
            Call(SetFanLevel, new byte[] { cpu, gpu, 0, 0 }, 0);
        }

        /// <summary>
        /// Opens a 120 s window in which the BIOS accepts fan speeds; outside it they are ignored.
        /// Both fans are automatic until speeds are sent.
        /// </summary>
        public void BeginManual()
        {
            SetAuto();
            Call(SetThermalMode, new byte[] { 0xFF, defaultMode, 0, 0 }, 0);
        }

        /// <summary>
        /// Hands both fans back to the firmware, also ending a "max fan" mode left on by another tool.
        /// Sends no thermal mode, so the laptop finds its own behaviour again when the window closes.
        /// </summary>
        public void SetAuto()
        {
            Call(SetMaxFan, new byte[4], 0);
            SetLevels(AutoLevel, AutoLevel);
        }

        byte[] Call(uint type, byte[] data, int outSize)
        {
            string method = "hpqBIOSInt" + outSize;
            using (var input = dataClass.CreateInstance())
            using (var args = methods.GetMethodParameters(method))
            {
                input["Command"] = Command;
                input["CommandType"] = type;
                input["Sign"] = Sign;
                input["hpqBData"] = data;
                input["Size"] = (uint)data.Length;
                args["InData"] = input;
                using (var result = methods.InvokeMethod(method, args, null))
                using (var output = (ManagementBaseObject)result["OutData"])
                {
                    uint code = Convert.ToUInt32(output["rwReturnCode"]);
                    if (code != 0)
                        throw new BiosException(string.Format("The BIOS rejected command 0x{0:X2} (code {1}).", type, code));
                    return outSize == 0 ? new byte[0] : (byte[])output["Data"];
                }
            }
        }

        public void Dispose()
        {
            methods.Dispose();
            dataClass.Dispose();
        }
    }
}

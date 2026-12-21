using System;
using System.Linq;
using System.Management;

namespace OmenFans
{
    /// <summary>Fan speeds are expressed in "levels": 1 level = 100 rpm.</summary>
    public sealed class FanLimits
    {
        public int CpuMin = 20, CpuMax = 55, GpuMin = 27, GpuMax = 55;
    }

    public interface IFanBios : IDisposable
    {
        FanLimits GetLimits();
        byte[] GetLevels();
        void SetLevels(byte cpu, byte gpu);
        void SetMax(bool on);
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
                throw new BiosException("Interface BIOS HP introuvable.");
            // Byte 3 is the thermal policy version: 0 = older models, 1 = current ones.
            defaultMode = Call(GetSystemData, new byte[4], 128)[3] == 0 ? (byte)0x00 : (byte)0x30;
        }

        /// <summary>Reads the usable speed range from the BIOS's own fan curve.</summary>
        public FanLimits GetLimits()
        {
            var table = Call(GetFanTable, new byte[4], 128);
            var limits = new FanLimits();
            int count = Math.Min((int)table[1], (table.Length - 2) / 3);
            var cpu = Enumerable.Range(0, count).Select(i => (int)table[2 + i * 3]).Where(v => v > 0).ToArray();
            var gpu = Enumerable.Range(0, count).Select(i => (int)table[3 + i * 3]).Where(v => v > 0).ToArray();
            if (cpu.Length > 1 && cpu.Max() <= 80) { limits.CpuMin = cpu.Min(); limits.CpuMax = cpu.Max(); }
            if (gpu.Length > 1 && gpu.Max() <= 80) { limits.GpuMin = gpu.Min(); limits.GpuMax = gpu.Max(); }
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

        public void SetMax(bool on)
        {
            Call(SetMaxFan, new byte[] { on ? (byte)1 : (byte)0, 0, 0, 0 }, 0);
        }

        /// <summary>Hands fan control back to the firmware.</summary>
        public void SetAuto()
        {
            SetLevels(0xFF, 0xFF);
            Call(SetThermalMode, new byte[] { 0xFF, defaultMode, 0, 0 }, 0);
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
                        throw new BiosException(string.Format("Le BIOS a refusé la commande 0x{0:X2} (code {1}).", type, code));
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

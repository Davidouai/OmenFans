using System;
using System.Diagnostics;
using System.Threading;

namespace OmenFans
{
    public enum FanMode { Auto, Manual, Max }

    /// <summary>What the window displays. Null means "not available".</summary>
    public sealed class Snapshot
    {
        public int? CpuTemp, GpuTemp, CpuLevel, GpuLevel;
        public bool GpuAsleep, Overheating;
        public FanLimits Limits;
        public string Error;
    }

    /// <summary>
    /// Overheating guard for manual mode. A temperature that cannot be read counts as too hot:
    /// a fixed fan speed must never be kept blindly.
    /// </summary>
    public sealed class HeatGuard
    {
        const int CpuHot = 95, CpuCool = 80, GpuHot = 87, GpuCool = 77, Confirmations = 3;
        int hotReadings;

        public bool Active { get; private set; }

        public bool Update(int? cpu, int? gpu)
        {
            if (Active)
            {
                if (cpu < CpuCool && (gpu == null || gpu < GpuCool)) Reset();
            }
            else
            {
                hotReadings = cpu == null || cpu >= CpuHot || gpu >= GpuHot ? hotReadings + 1 : 0;
                if (hotReadings >= Confirmations) Active = true;
            }
            return Active;
        }

        public void Reset() { Active = false; hotReadings = 0; }
    }

    /// <summary>Owns the BIOS and the sensors on one background thread, so the window never freezes.</summary>
    public sealed class FanController
    {
        // The firmware may drop a manual setting after a while, so it is sent again regularly.
        const int DefaultRefreshMs = 30000;
        const int ReconnectMs = 5000;

        readonly Func<IFanBios> openBios;
        readonly ISensors sensors;
        readonly int pollMs, refreshMs;
        readonly Thread worker;
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly object gate = new object();
        readonly HeatGuard guard = new HeatGuard();
        readonly Stopwatch sinceApply = new Stopwatch(), sinceConnect = new Stopwatch();

        volatile bool stopping;
        FanMode wantedMode = FanMode.Auto;
        int wantedCpu, wantedGpu;

        IFanBios bios;
        FanLimits limits;
        string error;
        FanMode? appliedMode;
        int appliedCpu, appliedGpu;

        /// <summary>Raised on the background thread after every cycle.</summary>
        public event Action<Snapshot> Updated;

        public FanController(Func<IFanBios> openBios, ISensors sensors, int pollMs = 1500, int refreshMs = DefaultRefreshMs)
        {
            this.openBios = openBios;
            this.sensors = sensors;
            this.pollMs = pollMs;
            this.refreshMs = refreshMs;
            worker = new Thread(Run) { IsBackground = true, Name = "Fans" };
        }

        public void Start() { worker.Start(); }

        public void Request(FanMode mode, int cpuLevel, int gpuLevel)
        {
            lock (gate) { wantedMode = mode; wantedCpu = cpuLevel; wantedGpu = gpuLevel; }
            wake.Set();
        }

        /// <summary>Gives control back to the firmware, then stops. Safe to call more than once.</summary>
        public void Stop()
        {
            stopping = true;
            wake.Set();
            if (Thread.CurrentThread == worker) RestoreAuto();   // crash on the worker itself
            else if (worker.IsAlive) worker.Join(5000);
        }

        void Run()
        {
            try
            {
                while (!stopping)
                {
                    Cycle();
                    wake.WaitOne(pollMs);
                }
            }
            finally
            {
                RestoreAuto();
                if (bios != null) bios.Dispose();
                sensors.Dispose();
            }
        }

        void Cycle()
        {
            var s = new Snapshot();
            s.CpuTemp = ReadOrNull(sensors.ReadCpu);
            s.GpuTemp = ReadOrNull(sensors.ReadGpu);
            s.GpuAsleep = sensors.GpuAsleep;
            try
            {
                if (Connect())
                {
                    Apply(s);
                    var levels = bios.GetLevels();
                    s.CpuLevel = levels[0];
                    s.GpuLevel = levels[1];
                    error = null;
                }
            }
            catch (Exception e)
            {
                error = e.Message;
                appliedMode = null;   // state unknown: send the setting again on the next cycle
            }
            s.Overheating = guard.Active;
            s.Limits = limits;
            s.Error = error;
            var handler = Updated;
            if (handler != null && !stopping) handler(s);
        }

        static int? ReadOrNull(Func<int?> read)
        {
            try { return read(); }
            catch (Exception) { return null; }   // shown as unavailable; the heat guard handles it
        }

        bool Connect()
        {
            if (bios != null) return true;
            if (sinceConnect.IsRunning && sinceConnect.ElapsedMilliseconds < ReconnectMs) return false;
            sinceConnect.Restart();
            var opened = openBios();
            limits = opened.GetLimits();
            bios = opened;
            return true;
        }

        void Apply(Snapshot s)
        {
            FanMode mode;
            int cpu, gpu;
            lock (gate) { mode = wantedMode; cpu = wantedCpu; gpu = wantedGpu; }

            if (mode != FanMode.Manual) guard.Reset();
            else if (guard.Update(s.CpuTemp, s.GpuTemp)) mode = FanMode.Max;

            cpu = Math.Max(limits.CpuMin, Math.Min(limits.CpuMax, cpu));
            gpu = Math.Max(limits.GpuMin, Math.Min(limits.GpuMax, gpu));

            bool changed = mode != appliedMode || (mode == FanMode.Manual && (cpu != appliedCpu || gpu != appliedGpu));
            bool expired = mode != FanMode.Auto && sinceApply.ElapsedMilliseconds >= refreshMs;
            if (!changed && !expired) return;

            if (mode == FanMode.Max) bios.SetMax(true);
            else
            {
                if (appliedMode != mode) bios.SetMax(false);
                if (mode == FanMode.Auto) bios.SetAuto();
                else bios.SetLevels((byte)cpu, (byte)gpu);
            }
            appliedMode = mode;
            appliedCpu = cpu;
            appliedGpu = gpu;
            sinceApply.Restart();
        }

        void RestoreAuto()
        {
            if (bios == null || appliedMode == FanMode.Auto) return;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    bios.SetMax(false);
                    bios.SetAuto();
                    appliedMode = FanMode.Auto;
                    return;
                }
                catch (Exception) { Thread.Sleep(200); }
            }
        }
    }
}

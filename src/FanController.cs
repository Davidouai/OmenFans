using System;
using System.Diagnostics;
using System.Threading;

namespace OmenFans
{
    /// <summary>What the window displays. Null means "not available".</summary>
    public sealed class Snapshot
    {
        public int? CpuTemp, GpuTemp, CpuLevel, GpuLevel;
        public bool GpuAsleep, Overheating;
        public FanLimits Limits;
        public string Error;
    }

    /// <summary>
    /// Overheating guard, used as soon as one fan is set by hand. A temperature that cannot be read counts as too hot:
    /// a fixed fan speed must never be kept blindly.
    /// </summary>
    public sealed class HeatGuard
    {
        const int CpuHot = 95, CpuCool = 80, GpuHot = 87, GpuCool = 77, Confirmations = 3;
        int hotReadings;

        public bool Active { get; private set; }

        public bool Update(int? cpu, int? gpu, bool gpuAsleep)
        {
            if (Active)
            {
                if (cpu < CpuCool && (gpuAsleep || gpu < GpuCool)) Reset();
            }
            else
            {
                bool unreadable = cpu == null || (gpu == null && !gpuAsleep);
                hotReadings = unreadable || cpu >= CpuHot || gpu >= GpuHot ? hotReadings + 1 : 0;
                if (hotReadings >= Confirmations) Active = true;
            }
            return Active;
        }

        public void Reset() { Active = false; hotReadings = 0; }
    }

    /// <summary>Owns the BIOS and the sensors on one background thread, so the window never freezes.</summary>
    public sealed class FanController
    {
        // The BIOS drops a manual setting 120 s after it began. Sending it again does not extend that;
        // going through automatic first does, so this is done well before the deadline.
        const int DefaultRefreshMs = 60000;
        const int ReconnectMs = 5000;

        readonly Func<IFanBios> openBios;
        readonly ISensors sensors;
        readonly int pollMs, refreshMs;
        readonly Thread worker;
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly object gate = new object();
        readonly HeatGuard guard = new HeatGuard();
        readonly Stopwatch sinceRenewal = new Stopwatch(), sinceConnect = new Stopwatch();

        volatile bool stopping;
        int? wantedCpu, wantedGpu;   // null = automatic

        IFanBios bios;
        FanLimits limits;
        string error;
        // What the BIOS was last told; Unknown forces the next cycle to send the setting again.
        enum State { Unknown, Auto, Manual, Max }
        State applied = State.Unknown;
        int? appliedCpu, appliedGpu;

        // Distance between real and requested speeds at the previous reading, to notice a BIOS takeover.
        const int Tolerance = 3;
        int? cpuGap, gpuGap;
        bool resend;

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

        /// <summary>Sets each fan independently: a level, 0 to stop it, or null to leave it to the firmware.</summary>
        public void Request(int? cpuLevel, int? gpuLevel)
        {
            lock (gate) { wantedCpu = cpuLevel; wantedGpu = gpuLevel; }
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
                    CheckFollowed(levels[0], levels[1]);
                }
            }
            catch (Exception e)
            {
                error = e.Message;
                applied = State.Unknown;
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
            int? cpu, gpu;
            lock (gate) { cpu = wantedCpu; gpu = wantedGpu; }
            cpu = Clamp(cpu, limits.CpuMax);
            gpu = Clamp(gpu, limits.GpuMax);

            State state = cpu == null && gpu == null ? State.Auto : State.Manual;
            if (state == State.Auto) guard.Reset();
            else if (guard.Update(s.CpuTemp, s.GpuTemp, s.GpuAsleep)) state = State.Max;

            bool changed = state != applied || (state == State.Manual && (cpu != appliedCpu || gpu != appliedGpu));
            bool due = state != State.Auto && sinceRenewal.ElapsedMilliseconds >= refreshMs;
            if (!changed && !due && !resend) return;

            if (state == State.Max)
            {
                bios.SetMax(true);
                sinceRenewal.Restart();
            }
            else
            {
                if (applied == State.Max || applied == State.Unknown) bios.SetMax(false);
                // Moving a slider only needs the new speeds. In every other case, start from automatic:
                // after full speed the BIOS ignores manual speeds until then, and it restarts the 120 s.
                bool adjusting = state == State.Manual && applied == State.Manual && !due && !resend;
                if (!adjusting)
                {
                    bios.SetAuto();
                    sinceRenewal.Restart();
                }
                if (state == State.Manual) bios.SetLevels((byte)(cpu ?? HpBios.AutoLevel), (byte)(gpu ?? HpBios.AutoLevel));
            }
            applied = state;
            appliedCpu = cpu;
            appliedGpu = gpu;
            resend = false;
            cpuGap = gpuGap = null;
        }

        /// <summary>
        /// The BIOS can take the fans back without notice. If a fan is away from its setting and
        /// not getting closer, the setting is sent again on the next cycle.
        /// </summary>
        void CheckFollowed(int cpuLevel, int gpuLevel)
        {
            if (applied != State.Manual && applied != State.Max) return;
            bool max = applied == State.Max;
            resend = Strayed(cpuLevel, max ? limits.CpuMax : appliedCpu, ref cpuGap)
                   | Strayed(gpuLevel, max ? limits.GpuMax : appliedGpu, ref gpuGap);
        }

        static bool Strayed(int level, int? target, ref int? gap)
        {
            if (target == null) return false;
            int? previous = gap;
            gap = Math.Abs(level - target.Value);
            return previous != null && gap > Tolerance && gap >= previous;
        }

        static int? Clamp(int? level, int max)
        {
            if (level == null || level <= 0) return level == null ? level : 0;
            return Math.Max(FanLimits.Slowest, Math.Min(max, level.Value));
        }

        void RestoreAuto()
        {
            if (bios == null || applied == State.Auto) return;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    bios.SetMax(false);
                    bios.SetAuto();
                    applied = State.Auto;
                    return;
                }
                catch (Exception) { Thread.Sleep(200); }
            }
        }
    }
}

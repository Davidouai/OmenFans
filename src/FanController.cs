using System;
using System.Diagnostics;
using System.Threading;

namespace OmenFans
{
    /// <summary>What the window displays. Null means "not available".</summary>
    public sealed class Snapshot
    {
        public int? CpuTemp, GpuTemp, CpuLevel, GpuLevel;
        public int CpuBoost, GpuBoost;   // levels added to the setting because of the heat
        public bool GpuAsleep, Critical;
        public FanLimits Limits;
        public string Error;
    }

    /// <summary>
    /// Overheating guard, used as soon as one fan is set by hand. It adds just enough speed on top of
    /// the user's setting: up in small steps while too hot (bigger ones the hotter it gets), steady just below,
    /// then slowly back down, or straight back once it has clearly cooled.
    /// Full speed is kept for critical heat, or for a temperature that cannot be read.
    /// </summary>
    public sealed class HeatGuard
    {
        const int CpuHot = 95, CpuCritical = 100, GpuHot = 87, GpuCritical = 91;
        const int Cooler = 5, Cooled = 12;  // degrees under "hot": slow down gradually, or drop the boost
        const int Rise = 3, Fall = 2;       // levels per reading
        const int ConfirmHot = 2, ConfirmCritical = 3;  // readings, to ignore brief spikes
        int hotReadings, criticalReadings, lastExcess;

        /// <summary>Levels to add to the user's setting.</summary>
        public int Boost { get; private set; }

        /// <summary>Everything at full speed, automatic fans included.</summary>
        public bool Critical { get; private set; }

        /// <param name="room">The largest boost that still makes a difference.</param>
        public void Update(int? cpu, int? gpu, bool gpuAsleep, int room)
        {
            bool unreadable = cpu == null || (gpu == null && !gpuAsleep);
            // Degrees above the "hot" threshold, for the worst of the two.
            int excess = unreadable ? 0 : Math.Max(cpu.Value - CpuHot, gpuAsleep ? int.MinValue : gpu.Value - GpuHot);
            bool hot = excess >= 0, cooler = excess < -Cooler;

            hotReadings = hot ? hotReadings + 1 : 0;
            criticalReadings = unreadable || cpu >= CpuCritical || gpu >= GpuCritical ? criticalReadings + 1 : 0;

            if (criticalReadings >= ConfirmCritical) Critical = true;
            else if (cooler) Critical = false;

            if (Critical) Boost = room;
            else if (excess < -Cooled) Boost = 0;
            else if (cooler) Boost -= Fall;
            else if (hot && hotReadings >= ConfirmHot && excess >= lastExcess) Boost += Rise + excess;   // not if already falling
            lastExcess = excess;
            Boost = Math.Max(0, Math.Min(room, Boost));
        }

        public void Reset() { Boost = hotReadings = criticalReadings = lastExcess = 0; Critical = false; }
    }

    /// <summary>Owns the BIOS and the sensors on one background thread, so the window never freezes.</summary>
    public sealed class FanController
    {
        // The BIOS only follows speeds for 120 s after BeginManual. Sending the speeds again does not
        // extend that, so the window is reopened well before it closes.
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
        enum State { Unknown, Auto, Manual }
        // Starts as Auto: until the user sets a fan, OmenFans only reads and sends nothing at all, because
        // the laptop's own automatic behaviour is best left alone.
        State applied = State.Auto;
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
                if (applied == State.Manual) applied = State.Unknown;
            }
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
            int? cpuSetting, gpuSetting;
            lock (gate) { cpuSetting = wantedCpu; gpuSetting = wantedGpu; }
            cpuSetting = Clamp(cpuSetting, limits.CpuMax);
            gpuSetting = Clamp(gpuSetting, limits.GpuMax);

            State state = cpuSetting == null && gpuSetting == null ? State.Auto : State.Manual;
            if (state == State.Auto) guard.Reset();
            else guard.Update(s.CpuTemp, s.GpuTemp, s.GpuAsleep,
                Math.Max(limits.CpuMax - (cpuSetting ?? limits.CpuMax), limits.GpuMax - (gpuSetting ?? limits.GpuMax)));

            int? cpu = guard.Critical ? limits.CpuMax : Clamp(cpuSetting + guard.Boost, limits.CpuMax);
            int? gpu = guard.Critical ? limits.GpuMax : Clamp(gpuSetting + guard.Boost, limits.GpuMax);
            s.CpuBoost = cpu - cpuSetting ?? 0;
            s.GpuBoost = gpu - gpuSetting ?? 0;
            s.Critical = guard.Critical;

            bool changed = state != applied || cpu != appliedCpu || gpu != appliedGpu;
            bool due = state == State.Manual && sinceRenewal.ElapsedMilliseconds >= refreshMs;
            if (!changed && !due && !resend) return;

            // Within an open window, changing speeds only needs the new speeds. In every other case
            // (first setting, window about to close, BIOS no longer following), open a new window.
            bool adjusting = state == State.Manual && applied == State.Manual && !due && !resend;
            applied = State.Unknown;   // stays so if a command fails halfway
            if (!adjusting)
            {
                if (state == State.Manual) bios.BeginManual();
                else bios.SetAuto();
                sinceRenewal.Restart();
            }
            if (state == State.Manual) bios.SetLevels((byte)(cpu ?? HpBios.AutoLevel), (byte)(gpu ?? HpBios.AutoLevel));

            // After a small step the fans are still expected to be close: keep watching them.
            if (!adjusting || Far(cpu, appliedCpu)) cpuGap = null;
            if (!adjusting || Far(gpu, appliedGpu)) gpuGap = null;
            applied = state;
            appliedCpu = cpu;
            appliedGpu = gpu;
            resend = false;
        }

        static bool Far(int? now, int? before)
        {
            return now == null || before == null || Math.Abs(now.Value - before.Value) > Tolerance;
        }

        /// <summary>
        /// The BIOS can take the fans back without notice. If a fan is away from its setting and
        /// not getting closer, the setting is sent again on the next cycle.
        /// </summary>
        void CheckFollowed(int cpuLevel, int gpuLevel)
        {
            if (applied != State.Manual) return;
            resend = Strayed(cpuLevel, appliedCpu, ref cpuGap) | Strayed(gpuLevel, appliedGpu, ref gpuGap);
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
                    bios.SetAuto();
                    applied = State.Auto;
                    return;
                }
                catch (Exception) { Thread.Sleep(200); }
            }
        }
    }
}

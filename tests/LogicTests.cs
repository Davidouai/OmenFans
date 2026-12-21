// Controller logic against fake hardware: no admin rights, touches no fan.
using System;
using System.Collections.Generic;
using System.Threading;
using OmenFans;

static class LogicTests
{
    sealed class FakeBios : IFanBios
    {
        public readonly List<string> Calls = new List<string>();
        public volatile bool Fail;
        void Add(string c) { if (Fail) throw new BiosException("failure"); lock (Calls) Calls.Add(c); }
        public FanLimits GetLimits() { return new FanLimits { CpuMax = 59, GpuMax = 57 }; }
        // Behaves like the real BIOS, as measured: fans move gradually, and a manual setting expires
        // unless a new window is opened. "Deaf" is what it does once the window has closed.
        int cpu = 24, gpu, cpuGoal = 24, gpuGoal, age;
        public volatile bool Deaf;
        public int ExpiresAfter = int.MaxValue;   // in readings
        static int Step(int v, int goal) { return v + Math.Max(-4, Math.Min(4, goal - v)); }
        public void TakeOver() { cpuGoal = 42; gpuGoal = 40; }
        public int Highest;
        public byte[] GetLevels()
        {
            if (Fail) throw new BiosException("failure");
            if (++age == ExpiresAfter) TakeOver();
            Highest = Math.Max(Highest, cpu);
            cpu = Step(cpu, cpuGoal); gpu = Step(gpu, gpuGoal);
            return new[] { (byte)cpu, (byte)gpu };
        }
        public void SetLevels(byte c, byte g)
        {
            Add("set " + c + "/" + g);
            if (Deaf) return;
            cpuGoal = c == 255 ? 42 : c; gpuGoal = g == 255 ? 40 : g;
        }
        public void BeginManual() { Add("begin"); Deaf = false; age = 0; TakeOver(); }
        public void SetAuto() { Add("auto"); TakeOver(); }
        public void Dispose() { }
        public string Last { get { lock (Calls) return Calls.Count == 0 ? "" : Calls[Calls.Count - 1]; } }
        public int Count(string c) { lock (Calls) return Calls.FindAll(x => x == c).Count; }
    }
    sealed class FakeSensors : ISensors
    {
        public int? Cpu = 50, Gpu = 45; public bool Throw, GpuFault;
        public int? ReadCpu() { if (Throw) throw new InvalidOperationException(); return Cpu; }
        public int? ReadGpu() { return GpuFault ? null : Gpu; }
        public bool GpuAsleep { get { return Gpu == null; } }
        public void Dispose() { }
    }

    static int failures;
    static void Check(string name, bool ok) { Console.WriteLine((ok ? "ok    " : "FAIL  ") + name); if (!ok) failures++; }
    static bool Until(Func<bool> test) { for (int i = 0; i < 200; i++) { if (test()) return true; Thread.Sleep(10); } return false; }

    static void With(Action<FanController, FakeBios, FakeSensors, Func<Snapshot>> body, int refreshMs = 60000)
    {
        var bios = new FakeBios(); var sensors = new FakeSensors(); Snapshot last = null;
        var c = new FanController(() => bios, sensors, 10, refreshMs);
        c.Updated += s => last = s;
        c.Start(); Until(() => last != null);
        try { body(c, bios, sensors, () => last); } finally { c.Stop(); }
    }

    static int Main()
    {
        With((c, b, s, last) =>
        {
            Thread.Sleep(60); Check("only reads until a fan is set", b.Calls.Count == 0 && last().CpuLevel != null);
            c.Request(35, 30); Check("each fan gets its own speed", Until(() => b.Last == "set 35/30"));
            Thread.Sleep(100); Check("unchanged setting is not resent every cycle", b.Count("set 35/30") == 1);
            c.Request(45, null); Check("CPU fixed, GPU automatic", Until(() => b.Last == "set 45/255"));
            c.Request(null, 33); Check("CPU automatic, GPU fixed", Until(() => b.Last == "set 255/33"));
            c.Request(3, 1); Check("unstable low speeds are raised to the slowest steady one", Until(() => b.Last == "set 8/8"));
            c.Request(0, null); Check("a fan can be stopped", Until(() => b.Last == "set 0/255"));
            c.Request(99, 99); Check("speeds are clamped to maximum", Until(() => b.Last == "set 59/57"));
            c.Request(null, null); Check("both automatic", Until(() => b.Last == "auto"));
            c.Request(null, 40); Until(() => b.Last == "set 255/40");
            c.Stop(); Check("closing restores automatic mode", b.Last == "auto");
            int n = b.Calls.Count; c.Stop(); Check("second stop is harmless", b.Calls.Count == n);
        });
        With((c, b, s, last) =>
        {
            s.Cpu = 99; Thread.Sleep(100); Check("no interference while both fans are automatic", b.Calls.Count == 0 && last().CpuBoost == 0);
            s.Cpu = 50; c.Request(25, null); Until(() => b.Last == "set 25/255");
            s.Cpu = 96; Check("heat raises the speed in small steps", Until(() => b.Count("set 29/255") == 1) && Until(() => b.Count("set 33/255") == 1));
            s.Cpu = 92; Thread.Sleep(60); string held = b.Last; Thread.Sleep(100); Check("holds once no longer too hot", b.Last == held && last().CpuBoost > 0 && !last().Critical);
            int before = b.Calls.Count; s.Cpu = 88; Check("slows down gradually when a little cooler", Until(() => b.Last == "set 25/255") && b.Calls.Count - before >= 4);
            s.Cpu = 95; Until(() => last().CpuBoost > 12); s.Cpu = 80; before = b.Calls.Count; Until(() => b.Last == "set 25/255");
            Check("returns at once when clearly cooler", b.Calls.Count - before <= 2 && b.Last == "set 25/255");
            s.Cpu = 96; Check("reaches the top only if the heat lasts", Until(() => b.Last == "set 59/255") && !last().Critical);
            s.Cpu = 101; Check("critical heat: both at full speed", Until(() => b.Last == "set 59/57" && last().Critical));
            s.Cpu = 88; Check("the automatic fan is released first", Until(() => b.Last.EndsWith("/255")) && b.Last != "set 25/255" && Until(() => b.Last == "set 25/255"));
            int steps = b.Count("set 29/255"); s.Gpu = 88; Check("GPU heat counts too", Until(() => b.Count("set 29/255") > steps)); s.Gpu = 92; Check("critical GPU heat", Until(() => b.Last == "set 59/57"));
            s.Gpu = null; Check("sleeping GPU is not a fault", Until(() => b.Last == "set 25/255"));
            s.Gpu = 45; s.GpuFault = true; Check("unreadable GPU temperature: full speed", Until(() => b.Last == "set 59/57"));
            s.GpuFault = false; Check("returns once the GPU is readable", Until(() => b.Last == "set 25/255"));
            s.Throw = true; Check("unreadable CPU temperature: full speed", Until(() => b.Last == "set 59/57" && last().CpuTemp == null));
            c.Request(null, null); Check("auto wins over the guard", Until(() => b.Last == "auto" && !last().Critical));
            s.Throw = false; s.Cpu = 50; c.Request(0, 40); Until(() => b.Last == "set 0/40"); s.Cpu = 96;
            Check("a stopped fan restarts at a steady speed", Until(() => b.Count("set 8/44") == 1));
        });
        With((c, b, s, last) =>
        {
            c.Request(30, 30); Until(() => b.Last == "set 30/30");
            b.Fail = true; Check("BIOS error is reported", Until(() => last().Error == "failure"));
            int n = b.Count("set 30/30");
            b.Fail = false; Check("setting is resent after an error", Until(() => b.Count("set 30/30") > n && last().Error == null));
        });
        With((c, b, s, last) =>
        {
            c.Request(30, null); Check("manual setting is refreshed", Until(() => b.Count("set 30/255") >= 3));
        }, 50);
        With((c, b, s, last) =>
        {
            c.Request(8, 8); Until(() => last().CpuLevel == 8 && last().GpuLevel == 8);
            Thread.Sleep(150); Check("a followed setting is sent once", b.Count("set 8/8") == 1);
            b.TakeOver(); Check("a BIOS takeover is corrected", Until(() => b.Count("set 8/8") == 2));
            Check("fans return to the setting", Until(() => last().CpuLevel == 8 && last().GpuLevel == 8));
            Thread.Sleep(150); Check("no further resend once followed", b.Count("set 8/8") == 2);
            s.Cpu = 101; Until(() => last().CpuLevel == 59); s.Cpu = 77;
            Check("setting really returns after overheating", Until(() => last().CpuLevel == 8 && last().GpuLevel == 8));
            int autos = b.Count("begin"); b.Deaf = true; b.TakeOver();
            Check("a BIOS that stopped listening is recovered", Until(() => b.Count("begin") == autos + 1) && Until(() => last().CpuLevel == 8 && last().GpuLevel == 8));
            s.Cpu = 96; Until(() => last().CpuBoost >= 9); s.Cpu = 92; Until(() => last().CpuLevel == 8 + last().CpuBoost); autos = b.Count("begin"); b.TakeOver();
            Check("takeover corrected during a boost", Until(() => b.Count("begin") == autos + 1) && Until(() => last().CpuLevel == 8 + last().CpuBoost));
            s.Cpu = 77; Until(() => last().CpuBoost == 0 && last().CpuLevel == 8);
            c.Request(8, null); Until(() => last().GpuLevel == 40); int n = b.Calls.Count;
            Thread.Sleep(150); Check("the automatic fan is left alone", b.Calls.Count == n);
        });
        With((c, b, s, last) =>
        {
            b.ExpiresAfter = 25; c.Request(8, 8); Until(() => last().CpuLevel == 8 && last().GpuLevel == 8);
            b.Highest = 0;
            for (int i = 0; i < 20; i++) { Thread.Sleep(50); c.Request(8 + i % 2, 8); }   // moving a slider must not postpone the renewal
            Check("a long manual setting never expires", b.Highest <= 13);
        }, 100);
        With((c, b, s, last) =>
        {
            b.Fail = true; Until(() => last().Error != null); b.Fail = false; Until(() => last().Error == null);
            Thread.Sleep(60); c.Stop(); Check("closing without having set anything sends nothing", b.Calls.Count == 0);
        });
        var g = new HeatGuard();
        foreach (int t in new[] { 96, 70, 96, 80, 101, 80 }) g.Update(t, 40, false, 51);
        Check("brief spikes do not trigger the guard", g.Boost == 0 && !g.Critical);

        // Simple thermal model: the CPU settles at 115 degrees minus 0.6 per fan level, with some inertia.
        g = new HeatGuard(); double temp = 80; int top = 0, late = 0; double hottest = 0;
        for (int i = 0; i < 300; i++)
        {
            temp += (115 - 0.6 * (8 + g.Boost) - temp) * 0.08;
            g.Update((int)temp, 40, false, 51);
            top = Math.Max(top, g.Boost); hottest = Math.Max(hottest, temp);
            if (i > 150) late = Math.Max(late, g.Boost);
        }
        Check("finds a balance without full speed (peak +" + top + ", settled +" + late + ", max " + (int)hottest + " degrees)", !g.Critical && top < 51 && g.Boost > 10 && temp < 96);
        Console.WriteLine(failures == 0 ? "ALL OK" : failures + " FAILURE(S)");
        return failures;
    }
}

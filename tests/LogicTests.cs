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
        public byte[] GetLevels() { if (Fail) throw new BiosException("failure"); return new byte[] { 24, 0 }; }
        public void SetLevels(byte c, byte g) { Add("set " + c + "/" + g); }
        public void SetMax(bool on) { Add("max " + on); }
        public void SetAuto() { Add("auto"); }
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
            Check("starts by handing control to the firmware", b.Last == "auto");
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
            s.Cpu = 99; Thread.Sleep(100); Check("no interference while both fans are automatic", b.Last == "auto" && !last().Overheating);
            s.Cpu = 50; c.Request(25, null); Until(() => b.Last == "set 25/255");
            s.Cpu = 96; Check("overheating forces max", Until(() => b.Last == "max True" && last().Overheating));
            s.Cpu = 88; Thread.Sleep(100); Check("stays at max until really cooler", b.Last == "max True");
            s.Cpu = 70; Check("returns to the user's setting", Until(() => b.Last == "set 25/255" && !last().Overheating));
            Check("max is switched off before returning", b.Calls[b.Calls.Count - 2] == "max False");
            s.Gpu = 90; Check("GPU overheating forces max", Until(() => b.Last == "max True"));
            s.Gpu = null; Check("sleeping GPU is not a fault", Until(() => b.Last == "set 25/255"));
            s.Gpu = 45; s.GpuFault = true; Check("unreadable GPU temperature forces max", Until(() => b.Last == "max True"));
            s.GpuFault = false; Check("returns once the GPU is readable", Until(() => b.Last == "set 25/255"));
            s.Throw = true; Check("unreadable CPU temperature forces max", Until(() => b.Last == "max True" && last().CpuTemp == null));
            c.Request(null, null); Check("auto wins over the guard", Until(() => b.Last == "auto" && !last().Overheating));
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
        var g = new HeatGuard(); g.Update(96, 40, false); g.Update(96, 40, false); g.Update(70, 40, false); g.Update(96, 40, false);
        Check("brief spikes do not trigger the guard", !g.Active);
        Console.WriteLine(failures == 0 ? "ALL OK" : failures + " FAILURE(S)");
        return failures;
    }
}

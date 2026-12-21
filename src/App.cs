using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

[assembly: AssemblyTitle("OmenFans")]
[assembly: AssemblyProduct("OmenFans")]
[assembly: AssemblyVersion("1.5.0.0")]

namespace OmenFans
{
    public static class App
    {
        [STAThread]
        public static void Main()
        {
            bool first;
            using (new Mutex(true, "OmenFans.SingleInstance", out first))
            {
                if (!first) return;
                var controller = new FanController(() => new HpBios(), new Sensors());
                AppDomain.CurrentDomain.UnhandledException += (s, e) => controller.Stop();
                var app = new Application();
                app.SessionEnding += (s, e) => controller.Stop();
                var view = new MainView(controller);
                controller.Start();
                try { app.Run(view.Window); }
                finally { controller.Stop(); }
            }
        }
    }

    /// <summary>
    /// One card for a single fan. Top: what is happening (temperature, real speed).
    /// Bottom: what is asked (slider, setting).
    /// </summary>
    sealed class FanCard
    {
        // Whatever is in control is in colour: the switch in Auto, the slider otherwise.
        static readonly Brush Idle = Theme.Brush("#6B7280"), Active = Theme.Brush("#6FB7FF");

        readonly TextBlock temp, fan, setting;
        readonly Slider slider;
        readonly ToggleButton auto;
        readonly RepeatButton slower, faster;
        readonly int warm, hot;
        int? level;
        int boost;
        bool syncing;

        /// <summary>Raised when the user changes the speed or flips the Auto switch.</summary>
        public event Action Changed;

        public FanCard(Window window, string name, int warm, int hot)
        {
            this.warm = warm;
            this.hot = hot;
            temp = (TextBlock)window.FindName(name + "Temp");
            fan = (TextBlock)window.FindName(name + "Fan");
            setting = (TextBlock)window.FindName(name + "Setting");
            slider = (Slider)window.FindName(name + "Slider");
            auto = (ToggleButton)window.FindName(name + "Auto");
            slower = (RepeatButton)window.FindName(name + "Slower");
            faster = (RepeatButton)window.FindName(name + "Faster");
            ShowOwner();
            slider.ValueChanged += (s, e) =>
            {
                if (syncing) return;
                if (IsAuto) auto.IsChecked = false;   // moving the slider takes over from Auto
                else Notify();
            };
            slower.Click += (s, e) => slider.Value -= 1;   // one notch = 100 rpm
            faster.Click += (s, e) => slider.Value += 1;
            auto.Checked += (s, e) => Notify();
            auto.Unchecked += (s, e) => Notify();
        }

        public bool IsAuto { get { return auto.IsChecked == true; } }

        /// <summary>Speed chosen by the user (0 = stopped), or null when the fan is automatic.</summary>
        public int? Target
        {
            get { return IsAuto ? (int?)null : slider.Value < FanLimits.Slowest ? 0 : (int)slider.Value; }
        }

        /// <summary>The fan is still on its way to the user's setting: the BIOS changes speed by about 300 rpm per second.</summary>
        public bool Moving { get { return Target != null && level != null && Math.Abs(Target.Value - level.Value) > 3; } }

        public string TempText { get { return temp.Text; } }

        public void SetRange(int max)
        {
            syncing = true;
            slider.Maximum = max;
            slider.Minimum = FanLimits.Slowest - 1;   // the leftmost notch stops the fan
            syncing = false;
            slider.IsEnabled = auto.IsEnabled = slower.IsEnabled = faster.IsEnabled = true;
        }

        /// <param name="heatBoost">Levels the heat guard adds to the setting.</param>
        public void Show(int? temperature, bool asleep, int? currentLevel, int heatBoost)
        {
            boost = heatBoost;
            level = currentLevel;
            temp.Text = asleep ? "Asleep" : temperature == null ? "–" : temperature + "°";
            temp.Foreground = temperature >= hot ? Theme.Hot : temperature >= warm ? Theme.Warm : Theme.Normal;
            if (IsAuto && level != null)
            {
                // In Auto the slider follows the real speed, so taking over starts from there.
                syncing = true;
                slider.Value = level.Value;
                syncing = false;
            }
            ShowFan();
        }

        void Notify()
        {
            ShowOwner();
            ShowFan();
            if (Changed != null) Changed();
        }

        void ShowOwner()
        {
            slider.Foreground = IsAuto ? Idle : Active;        // filled part
            slider.Background = IsAuto ? Idle : Theme.Normal;  // knob
            setting.Foreground = IsAuto ? Theme.Muted : Active;
        }

        void ShowFan()
        {
            fan.Text = level == null ? "–" : Rpm(level.Value);
            setting.Text = level == null ? " "
                : IsAuto ? "Setting: automatic"
                : "Setting: " + (Target == 0 ? "stopped" : Rpm(Target.Value)) + (boost > 0 ? " (+" + boost * 100 + ")" : "");
        }

        static string Rpm(int level) { return level * 100 + " rpm"; }
    }

    static class Theme
    {
        public static readonly Brush Normal = Brush("#ECEEF2"), Muted = Brush("#A3A9B5"), Warm = Brush("#F2B34C"), Hot = Brush("#FF7A70");

        public static Brush Brush(string color)
        {
            var brush = (Brush)new BrushConverter().ConvertFromString(color);
            brush.Freeze();
            return brush;
        }
    }

    public sealed class MainView
    {
        public readonly Window Window;
        readonly FanController controller;
        readonly FanCard cpu, gpu;
        readonly TextBlock status;
        // Groups the many events of a slider drag into one request.
        readonly DispatcherTimer sendDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        Snapshot last;
        bool ready;

        public MainView(FanController controller)
        {
            this.controller = controller;
            using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("MainWindow.xaml"))
                Window = (Window)XamlReader.Load(xaml);
            using (var icon = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
                Window.Icon = BitmapFrame.Create(icon, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);

            status = (TextBlock)Window.FindName("Status");
            cpu = new FanCard(Window, "Cpu", 85, 95);
            gpu = new FanCard(Window, "Gpu", 78, 87);
            cpu.Changed += FanChanged;
            gpu.Changed += FanChanged;
            sendDelay.Tick += (s, e) => { sendDelay.Stop(); controller.Request(cpu.Target, gpu.Target); };

            Window.SourceInitialized += (s, e) =>
            {
                int on = 1;
                DwmSetWindowAttribute(new WindowInteropHelper(Window).Handle, 20, ref on, 4);   // dark title bar
            };
            controller.Updated += s => Window.Dispatcher.BeginInvoke(new Action(() => Show(s)));
        }

        void FanChanged()
        {
            ShowStatus();
            sendDelay.Stop();
            sendDelay.Start();
        }

        void Show(Snapshot s)
        {
            last = s;
            if (s.Limits != null && !ready)
            {
                ready = true;
                cpu.SetRange(s.Limits.CpuMax);
                gpu.SetRange(s.Limits.GpuMax);
            }
            cpu.Show(s.CpuTemp, false, s.CpuLevel, s.CpuBoost);
            gpu.Show(s.GpuTemp, s.GpuAsleep, s.GpuLevel, s.GpuBoost);
            // Visible in the taskbar when the window is minimized.
            Window.Title = "CPU " + cpu.TempText + "  GPU " + gpu.TempText;
            ShowStatus();
        }

        void ShowStatus()
        {
            bool manual = !cpu.IsAuto || !gpu.IsAuto;
            status.Foreground = Theme.Muted;
            if (last != null && last.Error != null)
            {
                status.Foreground = Theme.Hot;
                status.Text = "Cannot reach the fans: " + last.Error;
            }
            else if (last != null && last.Critical && manual)
            {
                status.Foreground = Theme.Warm;
                status.Text = last.CpuTemp == null || (last.GpuTemp == null && !last.GpuAsleep)
                    ? "Temperature unavailable: fans at full speed for safety."
                    : "Too hot: fans at full speed until it cools down.";
            }
            else if (last != null && last.CpuBoost + last.GpuBoost > 0 && manual)
            {
                status.Foreground = Theme.Warm;
                status.Text = "Running hot: fans sped up just enough. Your setting comes back as it cools down.";
            }
            else if (!ready) status.Text = "Connecting to the BIOS…";
            else if (cpu.Moving || gpu.Moving) status.Text = "Fans are moving to your setting…";
            else if (cpu.Target == 0 || gpu.Target == 0) status.Text = "A stopped fan restarts by itself if it gets too hot.";
            else if (manual) status.Text = "Closing the window puts both fans back in Auto.";
            else status.Text = "Move a slider to set a fan yourself.";
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    }
}

using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

[assembly: AssemblyTitle("OmenFans")]
[assembly: AssemblyProduct("OmenFans")]
[assembly: AssemblyVersion("1.0.0.0")]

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

    public sealed class MainView
    {
        static readonly Brush Normal = Frozen("#ECEEF2"), Warm = Frozen("#F2B34C"), Hot = Frozen("#FF7A70"), Muted = Frozen("#A3A9B5");

        public readonly Window Window;
        readonly FanController controller;
        readonly TextBlock cpuTemp, gpuTemp, cpuFan, gpuFan, cpuTarget, gpuTarget, status;
        readonly Slider cpuSlider, gpuSlider;
        readonly RadioButton auto, manual, max;
        readonly UIElement modes;
        readonly DispatcherTimer sliderDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        Snapshot last;
        bool limitsSet;

        public MainView(FanController controller)
        {
            this.controller = controller;
            using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("MainWindow.xaml"))
                Window = (Window)XamlReader.Load(xaml);
            using (var icon = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
                Window.Icon = BitmapFrame.Create(icon, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);

            cpuTemp = Find<TextBlock>("CpuTemp"); gpuTemp = Find<TextBlock>("GpuTemp");
            cpuFan = Find<TextBlock>("CpuFan"); gpuFan = Find<TextBlock>("GpuFan");
            cpuTarget = Find<TextBlock>("CpuTarget"); gpuTarget = Find<TextBlock>("GpuTarget");
            cpuSlider = Find<Slider>("CpuSlider"); gpuSlider = Find<Slider>("GpuSlider");
            auto = Find<RadioButton>("Auto"); manual = Find<RadioButton>("Manual"); max = Find<RadioButton>("Max");
            modes = Find<UIElement>("Modes");
            status = Find<TextBlock>("Status");

            auto.Checked += (s, e) => ModeChanged();
            max.Checked += (s, e) => ModeChanged();
            manual.Checked += (s, e) =>
            {
                // Start from the current speeds, so switching to manual changes nothing by itself.
                if (last != null && last.CpuLevel != null) cpuSlider.Value = last.CpuLevel.Value;
                if (last != null && last.GpuLevel != null) gpuSlider.Value = last.GpuLevel.Value;
                ModeChanged();
            };
            cpuSlider.ValueChanged += (s, e) => SliderMoved();
            gpuSlider.ValueChanged += (s, e) => SliderMoved();
            sliderDelay.Tick += (s, e) => { sliderDelay.Stop(); Send(); };

            Window.SourceInitialized += (s, e) =>
            {
                int on = 1;
                DwmSetWindowAttribute(new WindowInteropHelper(Window).Handle, 20, ref on, 4);   // dark title bar
            };
            controller.Updated += s => Window.Dispatcher.BeginInvoke(new Action(() => Show(s)));
        }

        FanMode Mode
        {
            get { return manual.IsChecked == true ? FanMode.Manual : max.IsChecked == true ? FanMode.Max : FanMode.Auto; }
        }

        void ModeChanged()
        {
            cpuSlider.IsEnabled = gpuSlider.IsEnabled = Mode == FanMode.Manual;
            ShowTargets();
            ShowStatus();
            sliderDelay.Stop();
            Send();
        }

        void SliderMoved()
        {
            ShowTargets();
            if (Mode != FanMode.Manual) return;
            sliderDelay.Stop();
            sliderDelay.Start();
        }

        void Send() { controller.Request(Mode, (int)cpuSlider.Value, (int)gpuSlider.Value); }

        void Show(Snapshot s)
        {
            last = s;
            if (s.Limits != null && !limitsSet)
            {
                limitsSet = true;
                cpuSlider.Maximum = s.Limits.CpuMax; cpuSlider.Minimum = s.Limits.CpuMin;
                gpuSlider.Maximum = s.Limits.GpuMax; gpuSlider.Minimum = s.Limits.GpuMin;
                modes.IsEnabled = true;
            }
            ShowTemp(cpuTemp, s.CpuTemp, 85, 95);
            ShowTemp(gpuTemp, s.GpuTemp, 78, 87);
            if (s.GpuAsleep) gpuTemp.Text = "Veille";
            cpuFan.Text = FanText(s.CpuLevel);
            gpuFan.Text = FanText(s.GpuLevel);
            // Visible in the taskbar when the window is minimized.
            Window.Title = string.Format("CPU {0}  GPU {1}", cpuTemp.Text, gpuTemp.Text);
            ShowStatus();
        }

        void ShowTargets()
        {
            bool on = Mode == FanMode.Manual;
            cpuTarget.Text = on ? "Réglé sur " + Rpm((int)cpuSlider.Value) : " ";
            gpuTarget.Text = on ? "Réglé sur " + Rpm((int)gpuSlider.Value) : " ";
        }

        void ShowStatus()
        {
            status.Foreground = Muted;
            if (last != null && last.Error != null)
            {
                status.Foreground = Hot;
                status.Text = "Ventilos inaccessibles : " + last.Error;
            }
            else if (last != null && last.Overheating && Mode == FanMode.Manual)
            {
                status.Foreground = Warm;
                status.Text = last.CpuTemp == null
                    ? "Température illisible : ventilos à fond par sécurité."
                    : "Trop chaud : ventilos à fond le temps que ça redescende, puis retour à ton réglage.";
            }
            else if (last == null || last.Limits == null) status.Text = "Connexion au BIOS…";
            else if (Mode == FanMode.Auto) status.Text = "Le PC gère les ventilos tout seul.";
            else if (Mode == FanMode.Max) status.Text = "Ventilos à fond. Fermer la fenêtre remet le mode Auto.";
            else status.Text = "Vitesse fixe. Fermer la fenêtre remet le mode Auto.";
        }

        static void ShowTemp(TextBlock text, int? value, int warm, int hot)
        {
            text.Text = value == null ? "–" : value + "°";
            text.Foreground = value >= hot ? Hot : value >= warm ? Warm : Normal;
        }

        static string FanText(int? level)
        {
            return level == null ? "Ventilo : –" : level == 0 ? "Ventilo à l'arrêt" : "Ventilo : " + Rpm(level.Value);
        }

        static string Rpm(int level) { return level * 100 + " tr/min"; }

        T Find<T>(string name) where T : class { return (T)Window.FindName(name); }

        static Brush Frozen(string color)
        {
            var brush = (Brush)new BrushConverter().ConvertFromString(color);
            brush.Freeze();
            return brush;
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    }
}

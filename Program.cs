using System.Security.Cryptography;
using System.Text;
using System.Windows;
using Velopack;

namespace EnglishPlayer;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Must run first: handles Velopack install/update/uninstall hooks and exits early for them.
        VelopackApp.Build().Run();

        // One window per data folder: a second launch just brings the running window to the front.
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Util.LocalData.ToLowerInvariant())))[..16];
        using var mutex = new Mutex(true, @"Local\EnglishPlayer." + id, out bool first);
        using var activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\EnglishPlayer.Activate." + id);
        if (!first)
        {
            activate.Set();
            return;
        }

        var app = new App();
        app.InitializeComponent();
        var listener = new Thread(() =>
        {
            while (activate.WaitOne())
                app.Dispatcher.BeginInvoke(() => BringToFront(app.MainWindow));
        }) { IsBackground = true, Name = "single-instance" };
        listener.Start();
        app.Run();
    }

    static void BringToFront(Window? w)
    {
        if (w == null) return;
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Show();
        w.Activate();
        // Windows blocks focus stealing from background processes; a brief Topmost flip still raises the window.
        w.Topmost = true;
        w.Topmost = false;
        w.Focus();
    }
}

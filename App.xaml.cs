using System.IO;
using System.Windows;

namespace EnglishPlayer;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            Report(e.Exception);
            e.Handled = true;
            if (MainWindow == null || !MainWindow.IsLoaded) Shutdown(1);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) Report(ex); };
        // a forgotten background task: written to crash.log only (a box from the finalizer thread would pop up at a random time)
        TaskScheduler.UnobservedTaskException += (_, e) => { Report(e.Exception, show: false); e.SetObserved(); };
    }

    static void Report(Exception ex, bool show = true)
    {
        string path = "";
        try
        {
            path = Path.Combine(Util.LocalData, "crash.log");
            File.AppendAllText(path, $"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} v{UpdateCheck.CurrentVersion}\n{ex}\n\n");
        }
        catch { }
        if (!show) return;
        try
        {
            MessageBox.Show($"예상하지 못한 오류가 났어요.\n\n{ex.GetBaseException().Message}\n\n자세한 내용: {path}",
                "영어 듣기 플레이어", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch { }
    }
}

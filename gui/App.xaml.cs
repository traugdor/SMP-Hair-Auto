using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace SmpHairAuto;

/// <summary>
/// Any error the window does not handle is written to a crash log (the logs folder of the data folder) and shown in a dialog
/// that says where the log is, instead of the window silently disappearing.
/// </summary>
public partial class App : Application
{
    public static string LogsDir => DataLocation.Logs;

    /// <summary>A brush of the theme (App.xaml).</summary>
    public static Brush Res(string key) => (Brush)Current.FindResource(key);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>Dark title bar (Windows 10 20H1+), and on Windows 11 a title bar and border in the theme's colours. Older Windows ignores it.</summary>
    private static void DarkTitleBar(object sender, RoutedEventArgs e)
    {
        if (sender is not Window w) return;
        try
        {
            IntPtr h = new WindowInteropHelper(w).Handle;
            int on = 1; DwmSetWindowAttribute(h, 20, ref on, sizeof(int));
            int caption = 0x110B07; DwmSetWindowAttribute(h, 35, ref caption, sizeof(int));   // COLORREF is 0x00BBGGRR: #070B11
            int border = 0x68605A; DwmSetWindowAttribute(h, 34, ref border, sizeof(int));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, ev) => { Report(ev.Exception, fatal: false); ev.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, ev) => { if (ev.ExceptionObject is Exception ex) Report(ex, fatal: true); };
        TaskScheduler.UnobservedTaskException += (_, ev) => { Report(ev.Exception, fatal: false); ev.SetObserved(); };
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(DarkTitleBar));
        base.OnStartup(e);
    }

    /// <summary>Writes the crash log; returns its path (or why it could not be written).</summary>
    public static string WriteLog(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(LogsDir);
            string p = Path.Combine(LogsDir, $"crash-SMPHairAuto-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(p, $"SMP Hair Auto {SmpHairAuto.MainWindow.Version}{Environment.NewLine}{DateTime.Now:O}{Environment.NewLine}" +
                                 $"Started as: {Environment.CommandLine}{Environment.NewLine}{Environment.NewLine}{ex}");
            return p;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "(the log could not be written: " + e.Message + ")"; }
    }

    private static void Report(Exception ex, bool fatal)
    {
        string log = WriteLog(ex);
        string msg = $"SMP Hair Auto hit an error{(fatal ? " and has to close" : "")}:{Environment.NewLine}{Environment.NewLine}" +
                     $"{ex.GetType().Name}: {ex.Message}{Environment.NewLine}{Environment.NewLine}Details: {log}{Environment.NewLine}" +
                     "Please include that file when reporting the problem.";
        try { MessageBox.Show(msg, "SMP Hair Auto - error", MessageBoxButton.OK, MessageBoxImage.Error); }
        catch (InvalidOperationException) { }
    }
}

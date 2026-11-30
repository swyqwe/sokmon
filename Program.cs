using System.Diagnostics;

namespace MonitorProfileSwitcher;

internal static class Program
{
    private const string MutexName = @"Local\MonitorProfileSwitcher_SingleInstance_7C1E5B2A";

    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "A Monitor profilkezelő már fut. Keresse az ikonját a tálca értesítési területén.",
                MessageHelper.Caption,
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ReportUnhandled(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                ReportUnhandled(ex);
            }
        };

        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());

        try
        {
            Application.Run(new TrayApplicationContext());
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static void ReportUnhandled(Exception ex)
    {
        Debug.WriteLine(ex);
        try
        {
            MessageHelper.Error(null, $"Váratlan hiba történt:\n\n{ex.Message}\n\n{ex.GetType().FullName}");
        }
        catch
        {
            // A hibajelzés közbeni hibát már nem tudjuk megjeleníteni.
        }
    }
}

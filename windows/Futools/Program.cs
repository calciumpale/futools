using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace Futools;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (Array.Exists(args, argument => argument == "--smoke-test"))
        {
            return RunSmokeTest();
        }

        using var instance = new Mutex(false, @"Local\futools.Windows.Tray");
        try
        {
            if (!instance.WaitOne(0))
            {
                return 0;
            }
        }
        catch (AbandonedMutexException)
        {
            // The previous process ended without releasing the instance mutex.
        }

        try
        {
            using var application = new TrayApplication(new SettingsStore());
            Application.Run(application);
            return 0;
        }
        catch (Exception)
        {
            MessageBox.Show("futools 无法启动，请重新打开应用。", "futools", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        finally
        {
            instance.ReleaseMutex();
        }
    }

    private static int RunSmokeTest()
    {
        var directory = Directory.CreateTempSubdirectory("futools-smoke-");
        try
        {
            using var application = new TrayApplication(new SettingsStore(directory.FullName), smokeTest: true);
            application.VerifyStartup();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"futools startup: {error.GetType().Name}: {error.Message}");
            return 1;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}

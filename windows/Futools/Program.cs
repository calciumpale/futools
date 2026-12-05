using System;
using System.IO;
using System.Text;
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
            var store = new SettingsStore(directory.FullName);
            var sample = new Prompt(Guid.NewGuid(), "测试提示词", "合成正文\n第二行", "测试");
            var shortcut = new Hotkey(3, Keys.U);
            const string syntheticKey = "futools-smoke-synthetic-credential-61e39bc2";
            store.Settings.Prompts = [sample];
            store.Settings.SelectionHotkey = shortcut;
            store.Save();
            store.SaveApiKey(syntheticKey);

            var roundTrip = new SettingsStore(directory.FullName);
            var prompt = roundTrip.Settings.Prompts.Count == 1 ? roundTrip.Settings.Prompts[0] : null;
            if (prompt is null || prompt.Id != sample.Id || prompt.Title != sample.Title || prompt.Body != sample.Body ||
                prompt.Category != sample.Category || roundTrip.Settings.SelectionHotkey != shortcut ||
                !roundTrip.HasApiKey || roundTrip.LoadApiKey() != syntheticKey)
            {
                throw new InvalidOperationException("Settings or protected credentials failed to round-trip.");
            }
            var plaintext = Encoding.UTF8.GetBytes(syntheticKey);
            var widePlaintext = Encoding.Unicode.GetBytes(syntheticKey);
            foreach (var file in directory.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                var persisted = File.ReadAllBytes(file.FullName).AsSpan();
                if (persisted.IndexOf(plaintext) >= 0 || persisted.IndexOf(widePlaintext) >= 0)
                {
                    throw new InvalidOperationException("A protected synthetic credential was written in plaintext.");
                }
            }

            using var application = new TrayApplication(roundTrip, smokeTest: true);
            application.VerifyStartup();
            roundTrip.RemoveApiKey();
            if (roundTrip.HasApiKey) { throw new InvalidOperationException("Protected synthetic credential could not be removed."); }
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

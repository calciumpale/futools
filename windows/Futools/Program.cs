using System;
using System.Drawing;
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
            File.WriteAllText(Path.Combine(directory.FullName, "settings.json"), "{\"Prompts\":[]}");
            var store = new SettingsStore(directory.FullName);
            if (store.Settings.CompactHotkey != new Hotkey(7, Keys.Space) || store.Settings.CopilotHotkey != new Hotkey(3, Keys.K))
                throw new InvalidOperationException("Existing Windows settings did not receive the new shortcut defaults.");
            var sample = new Prompt(Guid.NewGuid(), "测试提示词", "合成正文\n第二行", "测试");
            var shortcut = new Hotkey(3, Keys.U);
            var compactShortcut = new Hotkey(7, Keys.U);
            const string syntheticKey = "futools-smoke-synthetic-credential-61e39bc2";
            store.Settings.Prompts = [sample];
            store.Settings.SelectionHotkey = shortcut;
            store.Settings.CompactHotkey = compactShortcut;
            store.Save();
            store.SaveApiKey(syntheticKey);

            var roundTrip = new SettingsStore(directory.FullName);
            var prompt = roundTrip.Settings.Prompts.Count == 1 ? roundTrip.Settings.Prompts[0] : null;
            if (prompt is null || prompt.Id != sample.Id || prompt.Title != sample.Title || prompt.Body != sample.Body ||
                prompt.Category != sample.Category || roundTrip.Settings.SelectionHotkey != shortcut ||
                roundTrip.Settings.CompactHotkey != compactShortcut ||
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
            VerifyCompactLayout();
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

    private static void VerifyCompactLayout()
    {
        var area = new Rectangle(-1280, 0, 1280, 850);
        var window = new Rectangle(-1240, 20, 1120, 780);
        var editor = new Rectangle(-1050, 580, 735, 130);
        var above = CompactForm.CalculateBounds(window, editor, area, new Size(740, 82), 14);
        if (!area.Contains(above) || above.Bottom != editor.Top - 14 || above.IntersectsWith(editor))
            throw new InvalidOperationException("Compact panel overlaps the target input or leaves the work area.");
        editor.Y = area.Top + 5;
        var below = CompactForm.CalculateBounds(window, editor, area, new Size(740, 82), 14);
        if (!area.Contains(below) || below.Top != editor.Bottom + 14 || below.IntersectsWith(editor))
            throw new InvalidOperationException("Compact panel could not use the space below a high target input.");
    }
}

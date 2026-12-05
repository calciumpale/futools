using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Speech.AudioFormat;
using System.Speech.Recognition;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Futools;

internal sealed class WindowsVoice : IDisposable
{
    internal enum Phase { Idle, Recording, Finishing }

    private readonly Button microphone;
    private readonly Action<string> insert;
    private readonly Action<Phase, string?> report;
    private readonly System.Windows.Forms.Timer recordingLimit = new() { Interval = WindowsVoiceCapture.DurationSeconds * 1000 };
    private WindowsVoiceCapture? capture;
    private byte[]? bufferedAudio;
    private Recognizer? recognizer;
    private CancellationTokenSource? recognition;
    private bool pointerHeld;
    private bool spaceHeld;
    private bool disposed;

    internal WindowsVoice(Button microphone, Action<string> insert, Action<Phase, string?> setStatus)
    {
        this.microphone = microphone;
        this.insert = insert;
        report = setStatus;
        recordingLimit.Tick += (_, _) => StopAtRecordingLimit();
        microphone.MouseDown += OnMouseDown;
        microphone.MouseUp += OnMouseUp;
        microphone.MouseCaptureChanged += OnMouseCaptureChanged;
        microphone.KeyDown += OnKeyDown;
        microphone.KeyUp += OnKeyUp;
        microphone.LostFocus += OnLostFocus;
        microphone.VisibleChanged += OnVisibleChanged;
    }

    internal Phase State { get; private set; }

    internal void Begin()
    {
        if (disposed || State != Phase.Idle || !microphone.Enabled || !microphone.Visible) return;
        try
        {
            recognizer = FindRecognizer();
            if (recognizer is null)
            {
                ChangeState(Phase.Idle, "请先在 Windows 设置中安装语音识别语言包。");
                return;
            }
            capture = new WindowsVoiceCapture();
            recordingLimit.Start();
            ChangeState(Phase.Recording, $"正在录音（{recognizer.Culture.NativeName}）…");
        }
        catch (WindowsVoiceCapture.CaptureFailure)
        {
            ChangeState(Phase.Idle, "无法使用默认麦克风。请检查输入设备和 Windows 麦克风权限。");
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            ChangeState(Phase.Idle, "暂时无法启用 Windows 语音识别。请检查麦克风和语音语言包。");
        }
    }

    internal void Finish()
    {
        if (State != Phase.Recording || recognizer is not { } localRecognizer) return;
        byte[]? data;
        try
        {
            data = bufferedAudio ?? EndCapture();
            bufferedAudio = null;
        }
        catch (WindowsVoiceCapture.CaptureFailure)
        {
            ChangeState(Phase.Idle, "录音未能完成，请检查麦克风后重试。");
            return;
        }
        if (data is null || data.Length < WindowsVoiceCapture.BytesPerSecond / 6)
        {
            if (data is not null) Array.Clear(data);
            ChangeState(Phase.Idle, null);
            return;
        }

        var current = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        recognition = current;
        ChangeState(Phase.Finishing, "正在转写…");
        _ = FinishAsync(data, localRecognizer, current);
    }

    private void StopAtRecordingLimit()
    {
        if (State != Phase.Recording || capture is null) return;
        try
        {
            bufferedAudio = EndCapture();
            report(Phase.Recording, "已录满 30 秒，松开后转写。");
        }
        catch (WindowsVoiceCapture.CaptureFailure)
        {
            ChangeState(Phase.Idle, "录音未能完成，请检查麦克风后重试。");
        }
    }

    private byte[]? EndCapture()
    {
        var recording = capture;
        capture = null;
        recordingLimit.Stop();
        return recording?.Finish();
    }

    internal void Cancel()
    {
        pointerHeld = spaceHeld = false;
        var active = recognition;
        recognition = null;
        active?.Cancel();
        recordingLimit.Stop();
        capture?.Dispose();
        capture = null;
        if (bufferedAudio is { } buffered) Array.Clear(buffered);
        bufferedAudio = null;
        if (State != Phase.Idle) ChangeState(Phase.Idle, null);
    }

    private async Task FinishAsync(byte[] audio, Recognizer localRecognizer, CancellationTokenSource current)
    {
        string? text = null;
        string? message = null;
        try
        {
            text = await Task.Run(() => TranscribeAsync(audio, localRecognizer, current.Token), current.Token);
            if (string.IsNullOrEmpty(text)) message = "未识别到语音，可以再试一次。";
        }
        catch (OperationCanceledException)
        {
            message = "语音转写超时，请重新录制。";
        }
        catch (Exception)
        {
            message = "语音转写失败，请检查 Windows 语音识别语言包后重试。";
        }
        finally
        {
            Array.Clear(audio);
            current.Dispose();
        }
        if (!ReferenceEquals(recognition, current) || disposed) return;
        recognition = null;
        ChangeState(Phase.Idle, message);
        if (!string.IsNullOrEmpty(text)) insert(text);
    }

    private static async Task<string> TranscribeAsync(byte[] audio, Recognizer localRecognizer, CancellationToken token)
    {
        using var stream = new MemoryStream(audio, writable: false);
        using var engine = new SpeechRecognitionEngine(localRecognizer.Id);
        engine.LoadGrammar(new DictationGrammar());
        engine.SetInputToAudioStream(stream, new SpeechAudioFormatInfo(WindowsVoiceCapture.SampleRate, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
        var result = new TaskCompletionSource<RecognizeCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fragments = new List<string>();
        engine.SpeechRecognized += (_, args) =>
        {
            var phrase = args.Result.Text.Trim();
            if (phrase.Length > 0)
            {
                lock (fragments) fragments.Add(phrase);
            }
        };
        engine.RecognizeCompleted += (_, args) => result.TrySetResult(args);

        token.ThrowIfCancellationRequested();
        engine.RecognizeAsync(RecognizeMode.Multiple);
        try
        {
            var completed = await result.Task.WaitAsync(token).ConfigureAwait(false);
            if (completed.Error is { } error) throw error;
            var language = localRecognizer.Culture.TwoLetterISOLanguageName;
            lock (fragments) return string.Join(language is "zh" or "ja" ? "" : " ", fragments);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            try { engine.RecognizeAsyncCancel(); }
            catch (InvalidOperationException) { }
            throw;
        }
    }

    private static Recognizer? FindRecognizer()
    {
        var installed = SpeechRecognitionEngine.InstalledRecognizers();
        try
        {
            // An installed third-party SAPI engine can apply a different privacy policy.
            var local = installed.Where(item => item.AdditionalInfo.Any(pair =>
                pair.Key.Equals("Vendor", StringComparison.OrdinalIgnoreCase)
                && (pair.Value.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)
                    || pair.Value.Equals("Microsoft Corporation", StringComparison.OrdinalIgnoreCase)))).ToArray();
            var index = WindowsVoiceLanguage.Choose(local.Select(item => item.Culture).ToArray(), CultureInfo.CurrentUICulture, CultureInfo.CurrentCulture);
            if (index < 0) return null;
            var selected = local[index];
            return new Recognizer(selected.Id, selected.Culture);
        }
        finally
        {
            foreach (var item in installed) item.Dispose();
        }
    }

    private void ChangeState(Phase state, string? message)
    {
        State = state;
        report(state, message);
    }

    private void OnMouseDown(object? sender, MouseEventArgs args)
    {
        if (args.Button != MouseButtons.Left || pointerHeld || spaceHeld || State != Phase.Idle) return;
        pointerHeld = true;
        Begin();
    }

    private void OnMouseUp(object? sender, MouseEventArgs args)
    {
        if (args.Button != MouseButtons.Left || !pointerHeld) return;
        pointerHeld = false;
        Finish();
    }

    private void OnMouseCaptureChanged(object? sender, EventArgs args)
    {
        if (!pointerHeld || microphone.Capture) return;
        pointerHeld = false;
        Finish();
    }

    private void OnKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.KeyData != Keys.Space) return;
        args.Handled = true;
        if (spaceHeld || pointerHeld || State != Phase.Idle) return;
        spaceHeld = true;
        Begin();
    }

    private void OnKeyUp(object? sender, KeyEventArgs args)
    {
        if (args.KeyCode != Keys.Space || !spaceHeld) return;
        spaceHeld = false;
        args.Handled = true;
        Finish();
    }

    private void OnLostFocus(object? sender, EventArgs args)
    {
        if (spaceHeld) Cancel();
    }

    private void OnVisibleChanged(object? sender, EventArgs args)
    {
        if (!microphone.Visible) Cancel();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Cancel();
        recordingLimit.Dispose();
        microphone.MouseDown -= OnMouseDown;
        microphone.MouseUp -= OnMouseUp;
        microphone.MouseCaptureChanged -= OnMouseCaptureChanged;
        microphone.KeyDown -= OnKeyDown;
        microphone.KeyUp -= OnKeyUp;
        microphone.LostFocus -= OnLostFocus;
        microphone.VisibleChanged -= OnVisibleChanged;
    }

    private sealed record Recognizer(string Id, CultureInfo Culture);
}

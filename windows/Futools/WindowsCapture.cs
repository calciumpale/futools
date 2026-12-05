using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Futools;

internal sealed class WindowsCapture : IDisposable
{
    private const long PixelLimit = 24_000_000;
    private const int OCRByteLimit = 20 * 1024 * 1024;
    private readonly Control dispatcher;
    private readonly Func<byte[], CancellationToken, Task<string>> recognize;
    private readonly System.Windows.Forms.Timer redraw = new() { Interval = 16 };
    private readonly List<Selector> overlays = [];
    private WindowsSelectionObserver? observer;
    private WindowsSelectionPopup? toolbar;
    private CancellationTokenSource? lifetime;
    private CaptureImage? image;
    private Rectangle captureLimit;
    private Rectangle[] displays = [];
    private Rectangle lastDrawn;
    private Point? start;
    private long clipboardGraceUntil;
    private bool disposed;
    private TaskCompletionSource<byte[]?>? regionResult;
    private Func<bool>? validateArea;

    internal WindowsCapture(Control dispatcher, Func<byte[], CancellationToken, Task<string>> recognize)
    {
        this.dispatcher = dispatcher;
        this.recognize = recognize;
        redraw.Tick += (_, _) => Redraw();
    }

    internal bool IsActive => lifetime is not null;
    internal bool ProtectsClipboard => IsActive || Environment.TickCount64 < clipboardGraceUntil;

    internal void Start()
    {
        if (disposed) return;
        if (IsActive && toolbar is null)
        {
            Stop();
            return;
        }
        Stop();
        StartSelector(Rectangle.Empty);
    }

    internal async Task<byte[]?> SelectRegionAsync(Rectangle area, Func<bool> validate, CancellationToken cancellationToken)
    {
        if (disposed || cancellationToken.IsCancellationRequested || area.Width < 3 || area.Height < 3) return null;
        Stop();
        var result = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        regionResult = result;
        validateArea = validate;
        using var cancellation = cancellationToken.Register(() => WindowsSelectionObserver.Post(dispatcher, () =>
        {
            if (regionResult == result) Stop();
        }));
        StartSelector(area);
        return await result.Task;
    }

    private void StartSelector(Rectangle area)
    {
        lifetime = new CancellationTokenSource();
        var desktop = SystemInformation.VirtualScreen;
        captureLimit = area.IsEmpty ? desktop : Rectangle.Intersect(desktop, area);
        if (captureLimit.Width < 3 || captureLimit.Height < 3) { Stop(); return; }
        displays = DisplayBounds();
        observer = new WindowsSelectionObserver(
            (point, left) => WindowsSelectionObserver.Post(dispatcher, () => PointerDown(point, left)),
            point => WindowsSelectionObserver.Post(dispatcher, () => _ = FinishAsync(point)),
            key =>
            {
                if (key == Keys.Escape || (key == Keys.V && toolbar is not null && WindowsSelectionObserver.IsPasteModifierDown))
                {
                    WindowsSelectionObserver.Post(dispatcher, Stop);
                    // A drag selector owns Escape. A toolbar leaves normal target input untouched.
                    return key == Keys.Escape && overlays.Count != 0;
                }
                return false;
            });
        if (!observer.HasMouse || !observer.HasKeyboard || displays.Length == 0)
        {
            var hasRegionRequest = regionResult is not null;
            Stop();
            if (hasRegionRequest) throw new InvalidOperationException("无法打开聊天截图选区，请重试。");
            MessageBox.Show(dispatcher, "无法打开截图选区，请重试。", "futools", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var position = Cursor.Position;
        foreach (var display in displays)
        {
            var overlay = new Selector(display, display.Contains(position));
            overlays.Add(overlay);
            overlay.Show();
            // Keep per-monitor HWND bounds aligned with desktop physical coordinates.
            overlay.Bounds = display;
        }
    }

    internal void Stop()
    {
        var result = regionResult;
        regionResult = null;
        validateArea = null;
        var previous = lifetime;
        lifetime = null;
        previous?.Cancel();
        previous?.Dispose();
        observer?.Dispose();
        observer = null;
        CloseOverlays();
        var previousToolbar = toolbar;
        toolbar = null;
        previousToolbar?.Dispose();
        if (image is not null)
        {
            clipboardGraceUntil = Environment.TickCount64 + 1000;
            image.Dispose();
        }
        image = null;
        result?.TrySetResult(null);
    }

    private void PointerDown(Point point, bool left)
    {
        if (!IsActive) return;
        if (toolbar is { } tools)
        {
            if (!tools.Bounds.Contains(point)) Stop();
            return;
        }
        if (overlays.Count == 0) return;
        if (!left)
        {
            Stop();
            return;
        }
        if (captureLimit.Contains(point))
        {
            start = point;
            redraw.Start();
            Redraw();
        }
        else if (regionResult is not null) Stop();
    }

    private void Redraw()
    {
        if (start is not { } origin) return;
        var current = RegionBetween(origin, Cursor.Position, captureLimit);
        if (current == lastDrawn) return;
        lastDrawn = current;
        foreach (var overlay in overlays) overlay.SetSelection(current);
    }

    internal static Rectangle RegionBetween(Point start, Point end, Rectangle desktop) => Rectangle.Intersect(
        Rectangle.FromLTRB(Math.Min(start.X, end.X), Math.Min(start.Y, end.Y), Math.Max(start.X, end.X), Math.Max(start.Y, end.Y)),
        desktop);

    private async Task FinishAsync(Point point)
    {
        if (start is not { } origin || lifetime is not { } current) return;
        var token = current.Token;
        var bounds = RegionBetween(origin, point, captureLimit);
        var capturedDisplays = displays;
        CloseOverlays();
        if (bounds.Width < 3 || bounds.Height < 3)
        {
            Stop();
            return;
        }
        if ((long)bounds.Width * bounds.Height > PixelLimit)
        {
            ReportCaptureFailure(point, "选区过大，请缩小范围后重试。");
            return;
        }

        try
        {
            // Wait for the compositor to remove every selector before reading the pixels.
            await Task.Delay(50, token);
            if (!capturedDisplays.SequenceEqual(DisplayBounds()))
            {
                ReportCaptureFailure(point, "屏幕布局已更改，请重新截图。");
                return;
            }
            if (validateArea?.Invoke() == false)
            {
                ReportCaptureFailure(point, "聊天窗口已切换或移动，请重新框选。");
                return;
            }
            var screenshot = await Task.Run(() => ReadPixels(bounds, capturedDisplays), token);
            if (token.IsCancellationRequested || lifetime != current)
            {
                screenshot.Dispose();
                return;
            }
            if (validateArea?.Invoke() == false)
            {
                screenshot.Dispose();
                ReportCaptureFailure(point, "聊天窗口已切换或移动，请重新框选。");
                return;
            }
            if (regionResult is { } result)
            {
                regionResult = null;
                using (screenshot) result.TrySetResult(screenshot.Png);
                Stop();
                return;
            }
            image = screenshot;
            var copied = CopyImage(screenshot);
            ShowToolbar(new Point(bounds.Left, bounds.Bottom), copied ? null : "剪贴板正忙，请点击复制截图重试。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is Win32Exception or ExternalException or ArgumentException)
        {
            if (lifetime == current) ReportCaptureFailure(point, "无法读取屏幕画面，请重新截图。");
        }
    }

    private void ReportCaptureFailure(Point point, string message)
    {
        if (regionResult is not { } result)
        {
            ShowToolbar(point, message);
            return;
        }
        regionResult = null;
        Stop();
        result.TrySetException(new InvalidOperationException(message));
    }

    private static Rectangle[] DisplayBounds() => Screen.AllScreens.Select(screen => screen.Bounds)
        .OrderBy(bounds => bounds.X).ThenBy(bounds => bounds.Y).ThenBy(bounds => bounds.Width).ThenBy(bounds => bounds.Height).ToArray();

    private static CaptureImage ReadPixels(Rectangle bounds, IReadOnlyList<Rectangle> screens)
    {
        _ = DwmFlush();
        var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        try
        {
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Black);
                foreach (var screen in screens)
                {
                    var portion = Rectangle.Intersect(bounds, screen);
                    if (portion.Width <= 0 || portion.Height <= 0) continue;
                    var destination = new Point(portion.Left - bounds.Left, portion.Top - bounds.Top);
                    graphics.CopyFromScreen(portion.Location, destination, portion.Size, CopyPixelOperation.SourceCopy);
                }
            }
            using var png = new MemoryStream();
            bitmap.Save(png, ImageFormat.Png);
            return new CaptureImage(bitmap, png.ToArray());
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static bool CopyImage(CaptureImage screenshot)
    {
        using var png = new MemoryStream(screenshot.Png, writable: false);
        try
        {
            var data = new DataObject();
            data.SetImage(screenshot.Bitmap);
            data.SetData("PNG", autoConvert: false, png);
            Clipboard.SetDataObject(data, copy: true, retryTimes: 5, retryDelay: 30);
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    private void ShowToolbar(Point anchor, string? message)
    {
        if (lifetime is not { } active) return;
        var cancellation = active.Token;
        var captured = image;
        var panel = new WindowsSelectionPopup(new Size(218, 40)) { BackColor = Color.FromArgb(24, 31, 45) };
        var status = new Label
        {
            Bounds = new Rectangle(8, 40, 202, 31), ForeColor = Color.Gainsboro, TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true, Visible = false,
        };
        var copy = ToolButton(captured is null ? "关闭" : "复制截图", new Rectangle(4, 4, 110, 32));
        var ocr = ToolButton("OCR", new Rectangle(118, 4, 96, 32));
        ocr.Enabled = captured is not null && captured.Png.Length <= OCRByteLimit;
        copy.Click += (_, _) =>
        {
            if (captured is null || CopyImage(captured)) Stop();
            else UpdateStatus("剪贴板正忙，请重试。");
        };
        string? recognized = null;
        ocr.Click += async (_, _) =>
        {
            if (captured is null || cancellation.IsCancellationRequested) return;
            ocr.Enabled = false;
            try
            {
                if (recognized is null)
                {
                    UpdateStatus("正在识别…");
                    recognized = await recognize(captured.Png, cancellation);
                    if (string.IsNullOrWhiteSpace(recognized))
                    {
                        recognized = null;
                        if (!cancellation.IsCancellationRequested) UpdateStatus("未识别到文字。");
                        return;
                    }
                }
                if (cancellation.IsCancellationRequested) return;
                ocr.Text = "复制文字";
                Clipboard.SetText(recognized);
                Stop();
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            catch (ExternalException) when (recognized is not null)
            {
                if (!cancellation.IsCancellationRequested) UpdateStatus("剪贴板正忙，请重试。");
            }
            catch (Exception)
            {
                if (!cancellation.IsCancellationRequested) UpdateStatus("OCR 失败，请检查网络和 DeepSeek 设置。");
            }
            finally
            {
                if (!cancellation.IsCancellationRequested) ocr.Enabled = true;
            }
        };
        panel.Controls.AddRange([copy, ocr, status]);
        toolbar = panel;
        UpdateStatus(message ?? (captured?.Png.Length > OCRByteLimit ? "图片过大，仍可复制截图。" : null));
        panel.Show();

        void UpdateStatus(string? text)
        {
            status.Text = text ?? "";
            status.Visible = text is not null;
            panel.ClientSize = new Size(218, text is null ? 40 : 74);
            panel.PlaceNear(anchor);
        }
    }

    private static Button ToolButton(string title, Rectangle bounds)
    {
        var button = new Button
        {
            Text = title, Bounds = bounds, FlatStyle = FlatStyle.Flat, TabStop = false,
            BackColor = Color.FromArgb(36, 45, 62), ForeColor = Color.White,
        };
        button.FlatAppearance.BorderSize = 0;
        return button;
    }

    private void CloseOverlays()
    {
        redraw.Stop();
        start = null;
        lastDrawn = Rectangle.Empty;
        foreach (var overlay in overlays) overlay.Dispose();
        overlays.Clear();
    }

    public void Dispose()
    {
        if (disposed) return;
        Stop();
        disposed = true;
        redraw.Dispose();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    private sealed record CaptureImage(Bitmap Bitmap, byte[] Png) : IDisposable
    {
        public void Dispose() => Bitmap.Dispose();
    }

    private sealed class Selector : WindowsSelectionPopup
    {
        private readonly Rectangle display;
        private readonly bool hasInstructions;
        private Rectangle selection;

        internal Selector(Rectangle display, bool hasInstructions) : base(display.Size)
        {
            this.display = display;
            this.hasInstructions = hasInstructions;
            Bounds = display;
            BackColor = Color.Black;
            Cursor = Cursors.Cross;
            Opacity = 0.38;
            DoubleBuffered = true;
        }

        internal void SetSelection(Rectangle next)
        {
            var future = ToLocal(next);
            if (selection == future) return;
            var dirty = selection.IsEmpty ? future : future.IsEmpty ? selection : Rectangle.Union(selection, future);
            selection = future;
            dirty.Inflate(3, 3);
            Invalidate(Rectangle.Intersect(dirty, ClientRectangle));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!selection.IsEmpty)
            {
                using var tint = new SolidBrush(Color.FromArgb(64, 209, 185));
                using var outline = new Pen(Color.White, 2);
                e.Graphics.FillRectangle(tint, selection);
                e.Graphics.DrawRectangle(outline, selection);
            }
            if (hasInstructions)
            {
                using var pill = new SolidBrush(Color.FromArgb(19, 26, 40));
                var rect = new Rectangle(12, 12, 312, 36);
                e.Graphics.FillRectangle(pill, rect);
                TextRenderer.DrawText(e.Graphics, "拖动选择截图区域    Esc 取消", Font, rect, Color.White,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }

        private Rectangle ToLocal(Rectangle region)
        {
            if (region.IsEmpty || !region.IntersectsWith(display)) return Rectangle.Empty;
            region.Offset(-display.X, -display.Y);
            return region;
        }
    }
}

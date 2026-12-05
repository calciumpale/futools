using System.IO;
using System.Text.Json;

namespace Futools;

internal sealed record ChatCopilotMaterial(Guid Id, string Title, string Text, string? Asset, string Kind)
{
    public override string ToString() => $"{Title}   ·   {Kind}";
}

internal sealed class ChatCopilotLibraryStore
{
    private readonly string file;
    private readonly string assets;
    private List<ChatCopilotMaterial> items = [];

    internal ChatCopilotLibraryStore(string? directory = null)
    {
        directory ??= Path.Combine(SettingsStore.DataDirectory, "Copilot Library");
        file = Path.Combine(directory, "materials.json");
        assets = Path.Combine(directory, "Assets");
        try
        {
            if (File.Exists(file))
                items = JsonSerializer.Deserialize<List<ChatCopilotMaterial>>(File.ReadAllBytes(file)) ?? throw new JsonException();
        }
        catch (Exception failure) when (failure is IOException or JsonException or UnauthorizedAccessException)
        {
            LoadError = "无法读取本机资料库，请检查应用数据目录。";
        }
    }

    internal IReadOnlyList<ChatCopilotMaterial> Items => items;
    internal string? LoadError { get; }
    internal string? FilePath(ChatCopilotMaterial item)
    {
        if (item.Asset is not { Length: > 0 } asset) return null;
        var name = Path.GetFileName(asset);
        return name is not ("" or "." or "..") && asset == Path.Combine(item.Id.ToString("N"), name)
            ? Path.Combine(assets, asset) : null;
    }

    internal ChatCopilotMaterial Save(Guid? id, string title, string text)
    {
        var index = items.FindIndex(item => item.Id == id);
        var old = index >= 0 ? items[index] : null;
        if (old?.Asset is null && string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("请输入资料内容。");
        var kind = old?.Asset is not null ? old.Kind : IsLink(text.Trim()) ? "链接" : "文字";
        var item = new ChatCopilotMaterial(old?.Id ?? Guid.NewGuid(), title, text, old?.Asset, kind);
        var updated = items.ToList();
        if (index < 0) updated.Add(item);
        else updated[index] = item;
        Commit(updated);
        return item;
    }

    internal async Task<ChatCopilotMaterial> ImportFileAsync(string path)
    {
        if (LoadError is not null) throw new InvalidOperationException(LoadError);
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension.Length > 12 || extension.Any(character => !(char.IsAsciiLetterOrDigit(character) || character == '.')))
            extension = "";
        var id = Guid.NewGuid();
        var name = Path.GetFileName(path);
        Directory.CreateDirectory(assets);
        var destinationFolder = Path.Combine(assets, id.ToString("N"));
        Directory.CreateDirectory(destinationFolder);
        var output = Path.Combine(destinationFolder, name);
        try
        {
            await using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65_536, useAsync: true))
            await using (var destination = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536, useAsync: true))
            {
                await input.CopyToAsync(destination);
            }
            var item = new ChatCopilotMaterial(id, name, "", Path.Combine(id.ToString("N"), name), KindOf(extension));
            Commit([.. items, item]);
            return item;
        }
        catch
        {
            try { Directory.Delete(destinationFolder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    internal void Remove(ChatCopilotMaterial item)
    {
        Commit(items.Where(candidate => candidate.Id != item.Id).ToList());
        if (FilePath(item) is { } path)
        {
            try
            {
                File.Delete(path);
                Directory.Delete(Path.GetDirectoryName(path)!);
            }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal ChatCopilotMaterial[] Relevant(string question)
    {
        var words = question.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(word => word.Length > 1).Take(20);
        var han = question.Where(character => character is >= '\u3400' and <= '\u9fff').Take(90).ToArray();
        var bigrams = Enumerable.Range(0, Math.Max(0, han.Length - 1)).Select(i => new string(han, i, 2));
        var terms = words.Concat(bigrams).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return items.Select(item => (Item: item, Score: terms.Sum(term =>
                item.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ? 3 : item.Text.Contains(term, StringComparison.OrdinalIgnoreCase) ? 1 : 0)))
            .OrderByDescending(candidate => candidate.Score).Take(6).Select(candidate => candidate.Item).ToArray();
    }

    private void Commit(List<ChatCopilotMaterial> values)
    {
        if (LoadError is not null) throw new InvalidOperationException(LoadError);
        SettingsStore.WriteAtomically(file, JsonSerializer.SerializeToUtf8Bytes(values));
        items = values;
    }

    private static bool IsLink(string value) => Uri.TryCreate(value, UriKind.Absolute, out var result) && result.Scheme is "http" or "https";

    private static string KindOf(string extension) => extension switch
    {
        ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif" or ".heic" or ".tiff" => "图片",
        ".mp4" or ".mov" or ".mkv" or ".avi" or ".webm" or ".wmv" => "视频",
        _ => "文件",
    };
}

internal sealed class ChatCopilotLibrary : UserControl
{
    private readonly ChatCopilotLibraryStore store;
    private readonly Action<string> insertText;
    private readonly Action<string> insertFile;
    private readonly TextBox search = new() { Dock = DockStyle.Fill, PlaceholderText = "搜索资料", AccessibleName = "搜索资料" };
    private readonly ListBox list = new() { Dock = DockStyle.Fill, IntegralHeight = false, AccessibleName = "资料列表" };
    private readonly TextBox title = new() { Dock = DockStyle.Fill, PlaceholderText = "资料名称", AccessibleName = "资料名称", MaxLength = 160 };
    private readonly TextBox content = new()
    {
        Dock = DockStyle.Fill, Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical,
        PlaceholderText = "文字、链接或文件备注", AccessibleName = "资料内容", MaxLength = 24_000,
    };
    private readonly Label status = UiTheme.Label("", muted: true);
    private readonly Button insert = UiTheme.Button("填入", primary: true);
    private readonly Button save = UiTheme.Button("保存");
    private readonly Button remove = UiTheme.Button("删除");
    private Guid? current;
    private bool refreshing;
    private bool importing;

    internal ChatCopilotLibrary(ChatCopilotLibraryStore store, Action<string> insertText, Action<string> insertFile)
    {
        this.store = store;
        this.insertText = insertText;
        this.insertFile = insertFile;
        Dock = DockStyle.Fill;
        BackColor = UiTheme.Surface;
        Padding = new Padding(9);
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7 };
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 53));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 47));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.Controls.Add(search, 0, 0);
        panel.Controls.Add(list, 0, 1);
        panel.Controls.Add(ChatCopilotForm.ButtonRow(
            ActionButton("新增", BeginNew), ActionButton("导入文件", PickFile), ActionButton("从剪贴板导入", ImportClipboard)), 0, 2);
        panel.Controls.Add(title, 0, 3);
        panel.Controls.Add(content, 0, 4);
        panel.Controls.Add(ChatCopilotForm.ButtonRow(insert, save, remove), 0, 5);
        panel.Controls.Add(status, 0, 6);
        Controls.Add(panel);
        search.TextChanged += (_, _) => RefreshList();
        list.SelectedIndexChanged += (_, _) => { if (!refreshing) ReadSelection(); };
        list.DoubleClick += (_, _) => InsertSelected();
        insert.Click += (_, _) => InsertSelected();
        save.Click += (_, _) => Save();
        remove.Click += (_, _) => Remove();
        RefreshList();
        if (store.LoadError is { } error) status.Text = error;
    }

    private static Button ActionButton(string text, Action action)
    {
        var button = UiTheme.Button(text);
        button.Click += (_, _) => action();
        return button;
    }

    private void RefreshList(Guid? select = null)
    {
        var keyword = search.Text.Trim();
        var matches = store.Items.Where(item => item.Title.Contains(keyword, StringComparison.CurrentCultureIgnoreCase) ||
            item.Text.Contains(keyword, StringComparison.CurrentCultureIgnoreCase) || item.Kind.Contains(keyword, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        refreshing = true;
        list.BeginUpdate();
        list.Items.Clear();
        list.Items.AddRange(matches);
        var index = Array.FindIndex(matches, item => item.Id == (select ?? current));
        list.SelectedIndex = index;
        list.EndUpdate();
        refreshing = false;
        ReadSelection();
    }

    private void ReadSelection()
    {
        var selected = list.SelectedItem as ChatCopilotMaterial;
        current = selected?.Id;
        title.Text = selected?.Title ?? "";
        content.Text = selected?.Text ?? "";
        insert.Enabled = remove.Enabled = selected is not null;
    }

    private void BeginNew()
    {
        list.ClearSelected();
        ReadSelection();
        title.Focus();
    }

    private void Save()
    {
        if (store.LoadError is not null) { status.Text = store.LoadError; return; }
        var name = title.Text.Trim();
        if (name.Length == 0) { status.Text = "请输入名称。"; title.Focus(); return; }
        try
        {
            var item = store.Save(current, name, content.Text);
            ShowSaved(item);
        }
        catch (Exception error) { ShowError(error); }
    }

    private void PickFile()
    {
        if (importing) return;
        using var picker = new OpenFileDialog { Title = "导入图片、视频或文件", CheckFileExists = true };
        if (picker.ShowDialog(this) == DialogResult.OK) _ = ImportFileAsync(picker.FileName);
    }

    private void ImportClipboard()
    {
        if (importing) return;
        try
        {
            var files = Clipboard.GetFileDropList();
            if (files.Count > 0 && files[0] is { } file && File.Exists(file)) { _ = ImportFileAsync(file); return; }
            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText();
                if (string.IsNullOrWhiteSpace(text)) { status.Text = "剪贴板没有可导入的资料。"; return; }
                BeginNew();
                title.Text = text.Trim().Split('\n')[0].Trim().TruncateForCopilot(100);
                content.Text = text.TruncateForCopilot(24_000);
                status.Text = "已载入剪贴板内容，点「保存」加入资料库。";
                return;
            }
            status.Text = "剪贴板没有可导入的文字或文件。";
        }
        catch (Exception error) { ShowError(error); }
    }

    private async Task ImportFileAsync(string file)
    {
        importing = true;
        status.Text = "正在复制文件到本机资料库…";
        try
        {
            var saved = await store.ImportFileAsync(file);
            if (!IsDisposed) ShowSaved(saved);
        }
        catch (Exception error) { if (!IsDisposed) ShowError(error); }
        finally { importing = false; }
    }

    private void Remove()
    {
        if (list.SelectedItem is not ChatCopilotMaterial item) return;
        if (MessageBox.Show(this, $"移除「{item.Title}」？", "移除资料", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                            MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        try { store.Remove(item); RefreshList(); status.Text = "已从资料库移除。"; }
        catch (Exception error) { ShowError(error); }
    }

    private void InsertSelected()
    {
        if (list.SelectedItem is not ChatCopilotMaterial item) return;
        if (item.Asset is not null)
        {
            if (store.FilePath(item) is { } path && File.Exists(path)) insertFile(path);
            else status.Text = "找不到本机资料文件，请重新导入。";
        }
        else insertText(item.Text);
    }

    private void ShowSaved(ChatCopilotMaterial item)
    {
        search.Clear();
        RefreshList(item.Id);
        status.Text = "已保存资料。";
    }

    private void ShowError(Exception error) => status.Text = error is InvalidOperationException
        ? error.Message : "无法保存或读取资料，请检查本机文件和剪贴板。";

}

internal static class ChatCopilotText
{
    internal static string TruncateForCopilot(this string value, int count)
    {
        if (value.Length <= count) return value;
        if (char.IsHighSurrogate(value[count - 1])) count--;
        return value[..count];
    }
}

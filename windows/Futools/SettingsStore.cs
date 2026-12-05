using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

namespace Futools;

internal readonly record struct Hotkey(uint Modifiers, Keys Key);

internal sealed class Prompt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string Category { get; set; } = "";

    public Prompt() { }

    public Prompt(Guid id, string title, string body, string category)
    {
        Id = id;
        Title = title;
        Body = body;
        Category = category;
    }
}

internal sealed class AppSettings
{
    public Hotkey PaletteHotkey { get; set; } = new(3, Keys.Space);
    public Hotkey ScreenshotHotkey { get; set; } = new(3, Keys.S);
    public Hotkey SelectionHotkey { get; set; } = new(3, Keys.T);
    public Hotkey CompactHotkey { get; set; } = new(7, Keys.Space);
    public Hotkey CopilotHotkey { get; set; } = new(3, Keys.K);
    public List<Prompt> Prompts { get; set; } =
    [
        new(Guid.NewGuid(), "梳理需求", "请先复述你理解的目标，再列出关键约束和待确认的问题。", "工作"),
        new(Guid.NewGuid(), "修改文字", "请保留原意，把下面的文字改得简洁、自然，给出改写后的完整版本。", "写作"),
        new(Guid.NewGuid(), "总结要点", "请总结下面内容的关键结论、依据，以及还需确认的问题。", "阅读")
    ];
}

internal sealed class SettingsStore
{
    public static string DataDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "futools");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private const string ApiKeyName = "deepseek-api";
    private readonly string directory;
    private readonly string path;
    public AppSettings Settings { get; }
    public bool HasApiKey => SecretStore.Exists(ApiKeyName, directory);

    public SettingsStore(string? directory = null)
    {
        this.directory = directory ?? DataDirectory;
        path = Path.Combine(this.directory, "settings.json");
        if (!File.Exists(path))
        {
            Settings = new AppSettings();
            return;
        }

        try
        {
            Settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllBytes(path), JsonOptions)
                ?? throw new JsonException("设置文件内容为空。");
            Settings.Prompts ??= [];
        }
        catch (JsonException)
        {
            File.Move(path, path + $".backup-{Guid.NewGuid():N}");
            Settings = new AppSettings();
        }
    }

    public void Save() => WriteAtomically(path, JsonSerializer.SerializeToUtf8Bytes(Settings, JsonOptions));

    public string? LoadApiKey() => SecretStore.Read(ApiKeyName, directory);

    public void SaveApiKey(string key)
    {
        key = key.Trim();
        if (key.Length is < 1 or > 512 || key.Any(character => character is < '!' or > '~'))
            throw new ArgumentException("请输入有效的 DeepSeek API Key。");
        SecretStore.Write(ApiKeyName, key, directory);
    }

    public void RemoveApiKey() => SecretStore.Remove(ApiKeyName, directory);

    internal static void WriteAtomically(string path, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, content);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}

internal static class SecretStore
{
    private const uint DisallowUi = 1;

    public static bool Exists(string name, string? directory = null) => File.Exists(PathFor(name, directory));

    public static string? Read(string name, string? directory = null)
    {
        var file = PathFor(name, directory);
        if (!File.Exists(file)) return null;
        var encrypted = File.ReadAllBytes(file);
        var result = Transform(encrypted, name, protect: false);
        try { return Encoding.UTF8.GetString(result); }
        finally { CryptographicOperations.ZeroMemory(result); }
    }

    public static void Write(string name, string value, string? directory = null)
    {
        var file = PathFor(name, directory);
        var raw = Encoding.UTF8.GetBytes(value);
        try { SettingsStore.WriteAtomically(file, Transform(raw, name, protect: true)); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    public static void Remove(string name, string? directory = null) => File.Delete(PathFor(name, directory));

    private static string PathFor(string name, string? directory)
    {
        if (name.Length is < 1 or > 96 ||
            name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-')) ||
            name is "." or "..")
            throw new ArgumentException("凭证名称无效。", nameof(name));
        return Path.Combine(directory ?? SettingsStore.DataDirectory, "Credentials", name + ".dpapi");
    }

    private static byte[] Transform(byte[] source, string name, bool protect)
    {
        var entropy = Encoding.UTF8.GetBytes("futools/windows/" + name);
        var sourceHandle = GCHandle.Alloc(source, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        var input = new DataBlob { Size = source.Length, Data = sourceHandle.AddrOfPinnedObject() };
        var extra = new DataBlob { Size = entropy.Length, Data = entropyHandle.AddrOfPinnedObject() };
        var output = new DataBlob();
        try
        {
            var success = protect
                ? CryptProtectData(ref input, null, ref extra, 0, 0, DisallowUi, out output)
                : CryptUnprotectData(ref input, 0, ref extra, 0, 0, DisallowUi, out output);
            if (!success || output.Size <= 0)
                throw new CryptographicException("Windows 无法访问 futools 的受保护凭证。");
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        finally
        {
            if (output.Data != 0)
            {
                if (!protect)
                    for (var index = 0; index < output.Size; index++) Marshal.WriteByte(output.Data, index, 0);
                LocalFree(output.Data);
            }
            entropyHandle.Free();
            sourceHandle.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public nint Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, ref DataBlob entropy,
        nint reserved, nint prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, nint description, ref DataBlob entropy,
        nint reserved, nint prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}

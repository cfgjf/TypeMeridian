using System.IO;
using System.Text.Json;
using System.Windows;

namespace TypeMeridian.App;

internal enum CloseAction { Ask, Tray, Exit }

internal sealed class UserSettings
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, RespectNullableAnnotations = true };

    public CloseAction OnClose { get; set; }
    public string? IndexDirectory { get; set; }
    public string IndexPath(string folder) => Path.Combine(IndexDirectory ?? folder, "catalog.sqlite");
    public List<string> Roots { get; init; } = [];
    public List<string> Expanded { get; set; } = [];
    public HashSet<string> Stars { get; init; } = [];
    public Dictionary<string, string> Styles { get; init; } = [];
    public bool Dark { get; set; }
    public bool CheckUpdatesOnStartup { get; set; }
    public DateTimeOffset? LastUpdateCheck { get; set; }
    public ActivationMode Activation { get; set; } = ActivationMode.Original;
    public bool Grouped { get; set; } = true;
    public bool ShowInfo { get; set; } = true;
    public bool FinderInfo { get; set; }
    public int PreviewSize { get; set; } = 31;
    public double? NavigationWidth { get; set; }
    public double? DetailsWidth { get; set; }
    public double Width { get; set; } = 1010;
    public double Height { get; set; } = 726;
    public double? Left { get; set; }
    public double? Top { get; set; }

    public static UserSettings Read(string folder)
    {
        string path = Path.Combine(folder, "settings.json");
        // 只有文件缺失才按首次运行处理。占用、权限和内容错误须先交给启动窗口处理。
        try
        {
            var settings = JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(path), Json);
            if (settings == null || settings.Roots.Any(string.IsNullOrWhiteSpace))
                throw new JsonException("设置或字体根目录为空。");
            return settings;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        var area = SystemParameters.WorkArea;
        return new UserSettings { Width = Math.Min(1010, area.Width), Height = Math.Min(726, area.Height) };
    }

    internal static string PreserveDamagedFile(string folder)
    {
        string copy = Path.Combine(folder, $"settings.damaged-{DateTime.Now:yyyyMMdd-HHmmssfff}.json");
        File.Move(Path.Combine(folder, "settings.json"), copy);
        return copy;
    }

    public void Save(string folder)
    {
        string path = Path.Combine(folder, "settings.json");
        string temp = path + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

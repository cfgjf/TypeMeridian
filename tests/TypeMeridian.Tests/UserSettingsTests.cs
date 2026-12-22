using System.IO;
using System.Text.Json;
using TypeMeridian.App;
using static TypeMeridian.Tests.Program;

namespace TypeMeridian.Tests;

internal static class UserSettingsTests
{
    internal static void Run(string output)
    {
        string folder = Directory.CreateDirectory(Path.Combine(output, "设置恢复", "UserData")).FullName;
        string path = Path.Combine(folder, "settings.json");
        var settings = UserSettings.Read(folder);
        Check(settings.IndexPath(folder) == Path.Combine(folder, "catalog.sqlite"), "首次启动应使用便携目录索引");
        settings.Roots.Add(output);
        settings.Stars.Add("字面#0");
        settings.Styles["字族"] = "字面#0";
        settings.Save(folder);
        string saved = File.ReadAllText(path);

        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try
            {
                UserSettings.Read(folder);
                throw new InvalidOperationException("独占设置文件时不能返回空白配置");
            }
            catch (IOException) { }
        }
        var retry = UserSettings.Read(folder);
        Check(retry.Roots.SequenceEqual([output]) && retry.Stars.SetEquals(["字面#0"]) &&
            retry.Styles["字族"] == "字面#0", "解除占用后应能读取原有目录和偏好");
        retry.Stars.Clear();
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try
            {
                retry.Save(folder);
                throw new InvalidOperationException("不能覆盖被占用的设置文件");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Check(File.ReadAllText(path) == saved && !File.Exists(path + ".tmp"), "替换失败须保留原文件并清理临时文件");

        foreach (string invalid in new[] { "null", """{"Roots":null}""", """{"Stars":null}""", saved[..^1] })
        {
            File.WriteAllText(path, invalid);
            try
            {
                UserSettings.Read(folder);
                throw new InvalidOperationException("设置损坏时不能静默返回默认值");
            }
            catch (JsonException) { }
            Check(File.ReadAllText(path) == invalid, "确认恢复前应保留原文件");
        }

        string copy = UserSettings.PreserveDamagedFile(folder);
        UserSettings.Read(folder).Save(folder);
        Check(File.ReadAllText(copy) == saved[..^1] && UserSettings.Read(folder).Roots.Count == 0,
            "使用默认设置并保存后，仍应保留损坏文件的原始内容");
        Console.WriteLine("设置占用重试、损坏文件保留与恢复通过");
    }
}

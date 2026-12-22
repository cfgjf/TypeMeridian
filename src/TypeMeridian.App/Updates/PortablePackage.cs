using System.Diagnostics;
using System.IO;
using System.IO.Compression;

namespace TypeMeridian.App;

internal static class PortablePackage
{
    private const string Manifest = "TypeMeridian.files";
    private const string Executable = "TypeMeridian.App.exe";
    private static readonly string[] Required =
    [
        Executable, "TypeMeridian.App.dll", "TypeMeridian.Windows.dll",
        "TypeMeridian.App.deps.json", "TypeMeridian.App.runtimeconfig.json", "Licenses/TypeMeridian.txt"
    ];

    internal static Version Extract(string zipPath, string destination, Version current, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var zip = ZipFile.OpenRead(zipPath);
        var manifest = zip.GetEntry(Manifest) ?? throw new InvalidDataException("请选择墨衡便携版 ZIP 包。");
        Directory.CreateDirectory(destination);
        var buffer = new byte[65536];
        ExtractFile(manifest, Path.Combine(destination, Manifest));
        var pending = ReadManifest(destination);
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            string name = entry.FullName.Replace('\\', '/');
            if (entry == manifest || name.EndsWith('/')) continue;
            // 只解压清单内的相对路径。每项恰好出现一次，避免同名文件覆盖。
            if (!pending.Remove(name))
                throw new InvalidDataException($"更新包包含未登记或重复的文件 · {name}");
            string target = Path.Combine(destination, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            ExtractFile(entry, target);
        }
        if (pending.Count > 0) throw new InvalidDataException($"更新包缺少文件 · {pending.First()}");

        var app = FileVersionInfo.GetVersionInfo(Path.Combine(destination, Executable));
        var assembly = FileVersionInfo.GetVersionInfo(Path.Combine(destination, "TypeMeridian.App.dll"));
        if (app.ProductName != "墨衡 TypeMeridian" || app.ProductVersion != assembly.ProductVersion ||
            !Version.TryParse(app.ProductVersion, out var version))
            throw new InvalidDataException("更新包中的墨衡程序版本无效。");
        if (ReleaseFeed.Compare(version, current) <= 0)
            throw new InvalidDataException($"更新包版本 v{version} 不高于当前版本。");
        return version;

        // ZIP 解压流可以正常读完损坏的正文。写入暂存文件时同步核对条目自带的 CRC 和长度。
        void ExtractFile(ZipArchiveEntry entry, string path)
        {
            using var input = entry.Open();
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            uint crc = uint.MaxValue;
            int count;
            while ((count = input.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                foreach (byte value in buffer.AsSpan(0, count))
                    crc = CrcTable[(crc ^ value) & 0xff] ^ (crc >> 8);
                output.Write(buffer, 0, count);
            }
            if (output.Position != entry.Length || ~crc != entry.Crc32)
                throw new InvalidDataException($"更新包中的文件已损坏 · {entry.FullName}");
            File.SetLastWriteTime(output.SafeFileHandle, entry.LastWriteTime.LocalDateTime);
        }
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        // ZIP 的 CRC-32 按最低位优先处理，每个表项对应一个字节的八次移位。
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
                value = (value & 1) == 0 ? value >> 1 : (value >> 1) ^ 0xedb88320u;
            table[i] = value;
        }
        return table;
    }

    private static HashSet<string> ReadManifest(string folder)
    {
        string path = Path.Combine(folder, Manifest);
        if (!File.Exists(path)) throw new InvalidDataException($"缺少程序文件清单 · {path}");
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(path))
        {
            string name = line.Replace('\\', '/');
            if (!IsProgramFile(name) || !files.Add(name))
                throw new InvalidDataException($"程序文件清单中的路径无效或重复 · {name}");
        }
        if (!files.IsSupersetOf(Required)) throw new InvalidDataException("程序文件清单不完整。");
        return files;
    }

    private static bool IsProgramFile(string name)
    {
        // 便携包只管理根目录中的程序组件和 Licenses 下的许可，绝不接管 UserData 或字体目录。
        var parts = name.Split('/');
        if (parts.Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ') ||
                           p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) return false;
        if (parts.Length == 1)
            return name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                   Required.Contains(name, StringComparer.OrdinalIgnoreCase);
        return parts[0].Equals("Licenses", StringComparison.OrdinalIgnoreCase) &&
               name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);
    }

    internal static void Apply(string appDir, string stagedDir, string backupDir)
    {
        var previous = ReadManifest(appDir);
        var next = ReadManifest(stagedDir);
        foreach (var name in next)
            if (!previous.Contains(name) && Path.Exists(Path.Combine(appDir, name)))
                throw new IOException($"更新将与现有文件重名，请先移走该文件 · {name}");

        if (Directory.Exists(backupDir)) throw new IOException("请先恢复上次更新留下的备份。");
        Directory.CreateDirectory(backupDir);
        try
        {
            // 旧清单最后移入备份。只有这一步完成后，才可能在原目录中出现新版文件。
            foreach (string name in previous.Append(Manifest))
            {
                string backup = Path.Combine(backupDir, name);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Move(Path.Combine(appDir, name), backup);
            }
            foreach (string name in next.Append(Manifest))
            {
                string target = Path.Combine(appDir, name);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(stagedDir, name), target);
            }
        }
        catch
        {
            Rollback(appDir, stagedDir, backupDir);
            throw;
        }
    }

    internal static void Rollback(string appDir, string stagedDir, string backupDir)
    {
        if (!Directory.Exists(backupDir)) return;
        bool installing = File.Exists(Path.Combine(backupDir, Manifest));
        var previous = ReadManifest(installing ? backupDir : appDir);
        if (installing)
        {
            // 新增项已在替换前排除重名。旧版共有项直接由备份覆盖，回滚中断后可重试。
            foreach (string name in ReadManifest(stagedDir))
            {
                string target = Path.Combine(appDir, name);
                if (!previous.Contains(name) && File.Exists(target)) File.Delete(target);
            }
        }
        foreach (string name in previous.Append(Manifest))
        {
            string backup = Path.Combine(backupDir, name);
            if (File.Exists(backup)) File.Move(backup, Path.Combine(appDir, name), true);
        }
        Directory.Delete(backupDir, recursive: true);
    }
}

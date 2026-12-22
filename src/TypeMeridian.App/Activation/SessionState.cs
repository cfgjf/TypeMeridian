using System.IO;
using System.Runtime.InteropServices;

namespace TypeMeridian.App;

// 只有正在使用的原文件需要恢复。每份文件只记一次物理加载，根目录可以有多个。
internal sealed class SessionState(string folder)
{
    private readonly string path = Path.Combine(folder, "tmp", "active-session.bin");
    internal string FilePath => path;
    private static readonly long Login = LoginTime();
    private const byte Loading = 2;

    // Windows 会重用会话编号。WTSINFOW 最后两个 LARGE_INTEGER 为登录时间和当前时间。
    private static long LoginTime()
    {
        const int currentSession = -1, sessionInfo = 24;
        if (!WTSQuerySessionInformationW(0, currentSession, sessionInfo, out var buffer, out int size))
            return 0;
        try { return size >= 16 ? Marshal.ReadInt64(buffer, size - 16) : 0; }
        finally { WTSFreeMemory(buffer); }
    }

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern bool WTSQuerySessionInformationW(nint server, int session, int info, out nint buffer, out int size);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(nint buffer);

    // 文件先写完整的路径与来源，再原子替换。批处理中只改成功标记，不追加操作历史。
    internal void Save(Dictionary<string, HashSet<string>> requests, FontBatches? batches,
        string? addingRoot = null, string[]? adding = null)
    {
        var owners = requests.SelectMany(pair => pair.Value
            .Where(file => batches?.IsPacked(file) != true)
            .Select(file => (File: file, Root: pair.Key, Loaded: true)));
        if (addingRoot != null && adding != null)
            owners = owners.Concat(adding.Select(file => (file, addingRoot, false)));
        var files = owners.ToLookup(owner => owner.File, StringComparer.OrdinalIgnoreCase);
        if (files.Count == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        if (Login == 0) throw new IOException("无法识别当前 Windows 登录会话");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var staging = path + ".new";
        try
        {
            using (var output = new BinaryWriter(File.Create(staging)))
            {
                output.Write(Login);
                foreach (var file in files)
                {
                    output.Write(file.Key);
                    output.Write(file.First().Loaded);
                    foreach (var owner in file) output.Write(owner.Root);
                    output.Write("");
                }
            }
            File.Move(staging, path, true);
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }

    internal int Restore(Dictionary<string, HashSet<string>> requests)
    {
        if (File.Exists(path + ".new")) File.Delete(path + ".new");
        if (!File.Exists(path)) return 0;
        if (Login == 0) throw new IOException("无法识别当前 Windows 登录会话");
        var owners = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        int count = 0;
        // 父进程被结束时，最后一份工作可能还在返回。等工作进程关闭文件再接管。
        using (var input = new BinaryReader(OpenForRecovery()))
        {
            if (input.ReadInt64() == Login)
            {
                // 没有请求时 Save 会删除文件，只剩登录时间说明记录也被截断了。
                if (input.BaseStream.Position == input.BaseStream.Length) throw new EndOfStreamException();
                while (input.BaseStream.Position < input.BaseStream.Length)
                {
                    string file = input.ReadString();
                    bool loaded = IsOurs(file, input.ReadByte()) && !Sources.Installed(file);
                    bool accepted = false;
                    while (input.ReadString() is { Length: > 0 } root)
                    {
                        if (!loaded || !Sources.Contains(root, file)) continue;
                        if (!owners.TryGetValue(root, out var paths))
                            owners[root] = paths = new(StringComparer.OrdinalIgnoreCase);
                        paths.Add(file);
                        accepted = true;
                    }
                    if (accepted) count++;
                }
            }
        }
        if (owners.Count == 0) { File.Delete(path); return 0; }
        foreach (var pair in owners) requests.Add(pair.Key, pair.Value);
        return count;
    }

    // 整个进程树在 GDI 调用中被终止时，Windows 可能已经加载了文件，却来不及返回结果。
    private static bool IsOurs(string file, byte marker) => marker == 1 || marker == Loading && LoadedAtPath(file);

    // 强杀时 DirectWrite 的字体列表可能还没更新。GDI 的路径查询能区分两个同名字体文件。
    // 这是 GDI32 的非公开导出；缺少该入口时只接管已经确认成功的请求。
    private static bool LoadedAtPath(string file)
    {
        uint size = sizeof(uint);
        try { return GetFontResourceInfoW(file, ref size, out uint count, 0) && count > 0; }
        catch (EntryPointNotFoundException) { return false; }
    }

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetFontResourceInfoW(string file, ref uint size, out uint count, uint query);

    private FileStream OpenForRecovery()
    {
        for (int i = 0; ; i++)
        {
            try { return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) == 32 && i < 60) { Thread.Sleep(40); }
        }
    }

    // 每个进程只改自己领取的那一份，成功后立即写回，再回传进度。
    internal sealed class Markers : IDisposable
    {
        private readonly FileStream stream;
        private readonly Dictionary<string, long> slots = new(StringComparer.OrdinalIgnoreCase);

        internal Markers(string path)
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            try
            {
                using var input = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                if (input.ReadInt64() != Login) throw new IOException("字体会话已过期");
                while (stream.Position < stream.Length)
                {
                    string file = input.ReadString();
                    slots[file] = stream.Position;
                    input.ReadByte();
                    while (input.ReadString().Length > 0) { }
                }
            }
            catch
            {
                // 只有成功读完标记表才保留写回句柄，失败后要允许守护进程立即独占读取。
                stream.Dispose();
                throw;
            }
        }

        internal bool Change(string file, bool enable)
        {
            if (!slots.TryGetValue(file, out long position) || Sources.Installed(file)) return false;
            // 仅在原本无人加载时才能凭可见性认领。停用先放弃认领，失败再恢复，
            // 避免停用完成但回执丢失时，把其他应用仍在使用的同一路径再卸一次。
            byte pending = enable && !LoadedAtPath(file) ? Loading : (byte)0;
            RandomAccess.Write(stream.SafeFileHandle, [pending], position);
            bool ok = SessionFonts.ChangeWindowsFont(file, enable);
            bool loaded = ok ? enable : !enable;
            RandomAccess.Write(stream.SafeFileHandle, [(byte)(loaded ? 1 : 0)], position);
            return ok;
        }

        internal bool Matches(string file, bool enabled)
        {
            Span<byte> marker = stackalloc byte[1];
            return slots.TryGetValue(file, out long position)
                && RandomAccess.Read(stream.SafeFileHandle, marker, position) == 1
                && IsOurs(file, marker[0]) == enabled;
        }

        public void Dispose() => stream.Dispose();
    }

    internal Markers? OpenMarkers() => File.Exists(path) ? new Markers(path) : null;
}

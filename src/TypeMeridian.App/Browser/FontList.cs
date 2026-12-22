using System.ComponentModel;
using System.IO;
using System.Text;

namespace TypeMeridian.App;

internal sealed class FontRow : INotifyPropertyChanged
{
    private FontRecord selected;
    private readonly Action<FontRow> onChange;
    private readonly SessionFonts session;
    private readonly UserSettings settings;
    private readonly string? root;

    internal FontRow(FontRecord face, FontRecord[] variants, string text, bool header, bool child,
        string? root, SessionFonts session, UserSettings settings, Action<FontRow> onChange)
    {
        selected = face;
        Variants = variants;
        Sample = text;
        Header = header;
        Child = child;
        this.root = root;
        this.session = session;
        this.settings = settings;
        this.onChange = onChange;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public FontRecord Face
    {
        get => selected;
        set
        {
            if (value == null || ReferenceEquals(selected, value)) return;
            selected = value;
            Refresh();
            onChange(this);
        }
    }
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    public FontRecord[] Variants { get; }
    public sealed record Choice(FontRecord Record, string Label);
    private Choice[]? options;
    public Choice[] Options => options ??= Choices().ToArray();
    private IEnumerable<Choice> Choices()
    {
        if (!HasVariants || Header) yield break;
        var sameStyle = Variants.ToLookup(f => f.Style, StringComparer.OrdinalIgnoreCase);
        foreach (var f in Variants)
        {
            string label = f.Style;
            if (sameStyle[f.Style].Count() > 1)
                label += $" · {Sources.Label(f)} · {f.Vendor} · {Path.GetFileName(f.Path)} #{f.Index}";
            yield return new Choice(f, label);
        }
    }
    public string Sample { get; private set; }

    public void UpdateSample(string text)
    {
        if (Sample == text) return;
        Sample = text;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Sample)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Missing)));
    }

    public bool Header { get; }
    public bool Child { get; }
    public bool HasVariants => Variants.Length > 1;
    public string Disclosure => (Header ? "收起 " : "展开 ") + Variants.Length + " 款";
    public string Missing
    {
        get
        {
            var missing = Face.Missing(Sample);
            return missing.Length == 0 ? "" : "缺 " + missing;
        }
    }
    public bool Starred => settings.Stars.Contains(Face.Key);
    public bool Active => session.Enabled(Face.Path, root);
    public bool Installed => Sources.Installed(Face.Path);
    public string Source => !Active && session.Enabled(Face.Path) ? "他处启用" : Sources.Label(Face);
    public string StateHint => Installed ? "已由 Windows 安装" :
        (Active ? "临时停用" : "临时启用") + (Face.FaceCount > 1 ? $" · 集合内 {Face.FaceCount} 个字面一起生效" : "");
}

internal enum Scope { All, Stars, Active, System, Personal, Imported, Folder }

// 切换分类与分组只改变行模型；磁盘来源、收藏和字符映射仍以字面为单位。
internal sealed class FontList(UserSettings settings, SessionFonts session, Action<FontRow> onChange)
{
    private string appliedSearch = "";
    private FontRecord[]? coveredFaces;

    public Scope Scope { get; set; }
    public DirectoryNode? Folder { get; set; }
    public string? Expanded { get; set; }
    public int FamilyCount { get; private set; }
    public int FaceCount { get; private set; }

    // 搜索与试排共用输入延时。只改文字时，只有「完整覆盖」可能改变列表成员。
    public bool CanKeepRows(IReadOnlyList<FontRecord> library, string search, string sample) =>
        appliedSearch == search && (coveredFaces == null ||
            coveredFaces.SequenceEqual(Filter(library, search, sample), ReferenceEqualityComparer.Instance));

    private IEnumerable<FontRecord> Filter(IReadOnlyList<FontRecord> library, string search, string? sample)
    {
        var words = search.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var required = sample == null ? [] : sample.EnumerateRunes().Where(c => c.Value is not ('\r' or '\n'))
            .Select(c => c.Value).Distinct().ToArray();
        return library.Where(f => InScope(f) && words.All(w =>
            f.SearchText.Contains(w, StringComparison.OrdinalIgnoreCase))
            && (required.Length == 0 || required.All(f.Supports)));
    }

    public List<FontRow> Build(IReadOnlyList<FontRecord> library, string search, string sample, bool covered,
        string? selectedKey)
    {
        appliedSearch = search;
        var faces = Filter(library, search, covered ? sample : null);
        coveredFaces = covered ? faces.ToArray() : null;
        var groups = (coveredFaces ?? faces).GroupBy(f => f.FamilyKey)
            .OrderBy(g => g.First().Family, StringComparer.CurrentCultureIgnoreCase);
        var rows = new List<FontRow>();
        FamilyCount = FaceCount = 0;
        foreach (var group in groups)
        {
            var family = group.OrderBy(f => f.Weight).ThenBy(f => f.Style).ThenBy(f => f.Path).ThenBy(f => f.Index).ToArray();
            FamilyCount++;
            FaceCount += family.Length;
            FontRow Row(FontRecord f, FontRecord[] variants, bool header = false, bool child = false) =>
                new(f, variants, sample, header, child, Folder?.Root, session, settings, onChange);
            if (settings.Grouped && family.Length > 1)
            {
                var choice = family.FirstOrDefault(f => f.Key == selectedKey)
                    ?? family.FirstOrDefault(f => f.Key == settings.Styles.GetValueOrDefault(group.Key))
                    ?? family.FirstOrDefault(f => f.Style is "Regular" or "常规" or "正常")
                    ?? family.OrderBy(f => Math.Abs(f.Weight - 400)).ThenByDescending(f => f.Weight).First();
                bool open = Expanded == group.Key;
                rows.Add(Row(choice, family, header: open));
                if (open)
                    foreach (var f in family) rows.Add(Row(f, [f], child: true));
            }
            else
                foreach (var f in family) rows.Add(Row(f, [f]));
        }
        return rows;
    }

    private bool InScope(FontRecord f) => Scope switch
    {
        Scope.Stars => settings.Stars.Contains(f.Key),
        Scope.Active => session.Enabled(f.Path),
        Scope.System => Sources.Contains(Sources.SystemPath, f.Path),
        Scope.Personal => Sources.Contains(Sources.UserPath, f.Path),
        Scope.Imported => !Sources.Installed(f.Path),
        Scope.Folder => Folder?.Files.Contains(f.Path) == true,
        _ => true
    };
}

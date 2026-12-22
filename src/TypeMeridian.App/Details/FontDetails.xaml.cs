using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Fonts = TypeMeridian.Windows.Fonts;
using FilePath = System.IO.Path;

namespace TypeMeridian.App;

internal partial class FontDetails : UserControl
{
    private const int PageSize = 24;
    private const int FieldsPerPage = 10;
    private const int Symbols = 8;
    private sealed record Choice(FontRecord Face, string Label);
    private sealed record Cell(int Value, bool Available)
    {
        public string Character => char.ConvertFromUtf32(Value);
        public string Sample => Value switch { 32 => "␣", 9 => "⇥", 0x3000 => "□", _ => Character };
        public string Code => $"U+{Value:X4}";
    }

    private FontRecord current = null!;
    private Choice[] choices = [];
    private Coverage[] standard = [];
    private int setIndex = Symbols;
    private int page;
    private bool showMissing = true;
    private FieldGroup[]? metadata;
    private int groupIndex;
    private int fieldPage;
    private int request;
    private bool loadingFields;

    public FontDetails() => InitializeComponent();

    internal event Action? Back;

    internal void ShowFont(FontRecord face, IReadOnlyList<FontRecord> choices, string text)
    {
        // 只在详情页内切换，原来字库或找字结果的选中项不随之改变。
        current = face;
        var faces = choices.Any(f => f.Key == face.Key) ? choices : choices.Prepend(face);
        this.choices = faces.Select(f => new Choice(f, $"{f.Family} · {f.Style}"))
            .GroupBy(c => c.Label)
            .SelectMany(group => group.Count() == 1 ? group :
                group.Select(c => c with { Label = $"{c.Label} · {FilePath.GetFileName(c.Face.Path)} #{c.Face.Index}" }))
            .ToArray();
        standard = [];
        Translation.Text = text;
        setIndex = string.IsNullOrEmpty(text) ? Symbols : -1;
        showMissing = true;
        SetsTab.IsChecked = true;
        Lookup.Clear();
        RefreshPicker();
        SelectTab();
    }

    private void RefreshPicker()
    {
        FontPicker.SelectedItem = null;
        FontPicker.ItemsSource = FamilyOnly.IsChecked == true
            ? choices.Where(c => c.Face.FamilyKey == current.FamilyKey).OrderBy(c => c.Face.Weight).ToArray()
            : choices;
        FontPicker.SelectedItem = choices.First(c => c.Face.Key == current.Key);
    }

    private void FamilyClick(object sender, RoutedEventArgs e) => RefreshPicker();
    private void PreviousFontClick(object sender, RoutedEventArgs e) => FontPicker.SelectedIndex--;
    private void NextFontClick(object sender, RoutedEventArgs e) => FontPicker.SelectedIndex++;

    private void BackClick(object sender, RoutedEventArgs e)
    {
        request++;
        Back?.Invoke();
    }

    private async void PickerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FontPicker.SelectedItem is not Choice item) return;
        PreviousFont.IsEnabled = FontPicker.SelectedIndex > 0;
        NextFont.IsEnabled = FontPicker.SelectedIndex < FontPicker.Items.Count - 1;
        var face = item.Face;
        if (current == face && standard.Length != 0) return;
        current = face;
        var ticket = ++request;
        FamilyName.Text = face.Family;
        StyleName.Text = face.Style;
        Glyphs.Text = face.GlyphCount.ToString("N0");
        Mapped.Text = face.MappedCount.ToString("N0");
        var format = FilePath.GetExtension(face.Path).TrimStart('.').ToUpperInvariant();
        string version = face.Version.Split([';', '{'], 2)[0].Trim();
        if (version.StartsWith("Version ", StringComparison.OrdinalIgnoreCase)) version = version[8..].Trim();
        Description.Text = string.Join("   ·   ", new[] { face.PostScript, format, version.Length == 0 ? "" : $"版本 {version}",
            face.FaceCount > 1 ? $"字面 #{face.Index}" : "" }.Where(s => s.Length > 0));
        Description.ToolTip = face.Path;
        Mark.Data = null;
        Feedback.Text = "";
        metadata = null;
        loadingFields = false;
        Groups.ItemsSource = null;
        Fields.ItemsSource = null;
        standard = CharacterSet.Standard.Select(s => s.Measure(face)).ToArray();
        RefreshSets();
        if (FieldsTab.IsChecked == true) LoadMetadata();

        // 字面图标用实际轮廓。只把冻结后的图形交给界面，不长期持有字体对象。
        try
        {
            var outline = await Task.Run(() => Outline(face));
            if (ticket == request) Mark.Data = outline;
        }
        catch (Exception ex) when (CannotRead(ex))
        {
            if (ticket == request) Feedback.Text = "无法载入字形";
        }
    }

    private static Geometry? Outline(FontRecord face)
    {
        using var fonts = new Fonts();
        var typeface = fonts.OpenFace(face.Path, face.Index).Typeface;
        foreach (var code in "墨字Aa1")
        {
            if (!typeface.CharacterToGlyphMap.TryGetValue(code, out var glyph) || glyph == 0) continue;
            var outline = typeface.GetGlyphOutline(glyph, 54, 54);
            if (outline.Bounds.IsEmpty) continue;
            outline.Freeze();
            return outline;
        }
        return null;
    }

    private static bool CannotRead(Exception error) => error is IOException or InvalidDataException
        or FileFormatException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private void TabClick(object sender, RoutedEventArgs e) => SelectTab();

    private void SelectTab()
    {
        bool showSets = SetsTab.IsChecked == true;
        SetPane.Visibility = Translation.Visibility = showSets ? Visibility.Visible : Visibility.Collapsed;
        MetadataPane.Visibility = Lookup.Visibility = showSets ? Visibility.Collapsed : Visibility.Visible;
        Footnote.Text = showSets
            ? "按当前字面的 Unicode 映射计数。各字表有重叠，数量不可相加。"
            : "集合序号从 0 开始。文件大小属于整个文件，其他属性按所选字面展示。";
        Feedback.Text = "";
        UpdateHint();
        if (!showSets && metadata == null) LoadMetadata();
    }

    private void UpdateHint() => Hint.Text = SetsTab.IsChecked == true
        ? (Translation.Text.Length == 0 ? "粘贴译文检查缺字" : "")
        : (Lookup.Text.Length == 0 ? "搜索字段、键或值" : "");

    private void TextChanged(object sender, TextChangedEventArgs e)
    {
        if (standard.Length == 0) return;
        UpdateHint();
        setIndex = -1;
        showMissing = true;
        RefreshSets();
    }

    private void RefreshSets()
    {
        var text = CharacterSet.Translation(Translation.Text);
        bool hasText = text.Codes.Length != 0;
        if (!hasText && setIndex < 0) setIndex = Symbols;
        SetRows.SelectedItem = null;
        SetRows.ItemsSource = hasText ? standard.Prepend(text.Measure(current)).ToArray() : standard;
        SetRows.SelectedIndex = setIndex + (hasText ? 1 : 0);
        SetRows.ScrollIntoView(SetRows.SelectedItem);
    }

    private void SetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SetRows.SelectedItem is not Coverage row) return;
        int index = SetRows.SelectedIndex - (SetRows.Items.Count - standard.Length);
        if (setIndex != index) showMissing = true;
        setIndex = index;
        page = 0;
        SetTitle.Text = row.Set.Name;
        SetScope.Text = row.Set.Scope;
        SetPercent.Text = row.Percentage;
        MissingOnly.Content = $"缺字 {row.Missing.Length:N0}";
        MissingOnly.IsEnabled = !row.Complete;
        AllCodes.Content = $"全部 {row.Total:N0}";
        CopyMissing.Content = row.Complete ? "本组全部覆盖" : "复制全部缺字";
        CopyMissing.IsEnabled = !row.Complete;
        RefreshCodes();
    }

    private void SubsetClick(object sender, RoutedEventArgs e)
    {
        showMissing = sender == MissingOnly;
        page = 0;
        RefreshCodes();
    }

    private void PreviousCodesClick(object sender, RoutedEventArgs e) { page--; RefreshCodes(); }
    private void NextCodesClick(object sender, RoutedEventArgs e) { page++; RefreshCodes(); }

    private void CodePageBlur(object sender, RoutedEventArgs e) => CodePage.Text = (page + 1).ToString();

    private void CodePageKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (int.TryParse(CodePage.Text, out int target)) page = target - 1;
        RefreshCodes();
        CodePage.SelectAll();
    }

    // 两个表头固定，窄窗口出现滚动条时仍与正文使用相同的可见宽度。
    private void TableScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.ViewportWidthChange == 0) return;
        var header = sender == SetRows ? SetHeader : FieldHeader;
        header.Width = Math.Max(0, e.ViewportWidth - header.Margin.Left - header.Margin.Right);
    }

    private void RefreshCodes()
    {
        if (SetRows.SelectedItem is not Coverage row) return;
        bool onlyMissing = showMissing && !row.Complete;
        MissingOnly.IsChecked = onlyMissing;
        AllCodes.IsChecked = !onlyMissing;
        var codes = onlyMissing ? row.Missing : row.Set.Codes;
        int pages = (codes.Length + PageSize - 1) / PageSize;
        page = Math.Clamp(page, 0, pages - 1);
        CodePage.Text = (page + 1).ToString();
        CodePages.Text = $"/ {pages}";
        PreviousCodes.IsEnabled = page > 0;
        NextCodes.IsEnabled = page + 1 < pages;
        // 修改译文后，即使第一个缺字没变，它所在的位置也可能已变。
        Cells.SelectedItem = null;
        var batch = codes.Skip(page * PageSize).Take(PageSize);
        Cells.ItemsSource = batch.Select(c => new Cell(c, current.Supports(c))).ToArray();
        Cells.Height = 42 * ((Cells.Items.Count + 5) / 6);
        Cells.SelectedIndex = 0;
    }

    private void CellChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Cells.SelectedItem is not Cell cell) return;
        CopyChar.Tag = cell.Character;
        CopyChar.Content = cell.Sample;
        CopyCode.Content = CopyCode.Tag = cell.Code;
        MappedState.Text = cell.Available ? "已映射" : "无映射";
        MappedState.SetResourceReference(ForegroundProperty, cell.Available ? "Jade" : "Warning");
        Positions.ToolTip = Positions.Text = setIndex < 0 ? Locations(Translation.Text, cell.Value) : "";
        Positions.Visibility = setIndex < 0 ? Visibility.Visible : Visibility.Collapsed;
        Feedback.Text = "";
    }

    private static string Locations(string text, int code)
    {
        // 位置从一开始，按码点而非 UTF-16 码元计列。粘贴的 CRLF 只占一次换行。
        int line = 1, column = 0;
        var locations = new List<string>();
        foreach (var rune in text.ReplaceLineEndings("\n").EnumerateRunes())
        {
            if (rune.Value == '\n') { line++; column = 0; continue; }
            column++;
            if (rune.Value == code) locations.Add($"第 {line} 行第 {column} 字");
        }
        return string.Join("、", locations);
    }

    private async void LoadMetadata()
    {
        if (loadingFields) return;
        var face = current;
        int ticket = request;
        loadingFields = true;
        Message.Text = "正在读取字体表…";
        FieldCount.Text = FieldPages.Text = "";
        PreviousFields.IsEnabled = NextFields.IsEnabled = false;
        var origin = Sources.Origin(face);
        try
        {
            var fields = await Task.Run(() => FontMetadata.Read(face, origin));
            if (ticket != request) return;
            metadata = fields;
            Groups.ItemsSource = metadata;
            RefreshFields();
        }
        catch (Exception ex) when (CannotRead(ex))
        {
            if (ticket == request) Message.Text = $"无法读取字体表。{ex.Message}";
        }
        finally
        {
            if (ticket == request) loadingFields = false;
        }
    }

    private void GroupChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Groups.SelectedIndex < 0 || Groups.SelectedIndex == groupIndex && Lookup.Text.Length == 0) return;
        groupIndex = Groups.SelectedIndex;
        Lookup.Clear();
        fieldPage = 0;
        RefreshFields();
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        fieldPage = 0;
        UpdateHint();
        RefreshFields();
    }

    private void PreviousFieldsClick(object sender, RoutedEventArgs e) { fieldPage--; RefreshFields(); }
    private void NextFieldsClick(object sender, RoutedEventArgs e) { fieldPage++; RefreshFields(); }

    private void RefreshFields()
    {
        if (metadata == null) return;
        string query = Lookup.Text.Trim();
        bool search = query.Length != 0;
        Groups.SelectedIndex = search ? -1 : groupIndex;
        var source = search ? metadata.SelectMany(g => g.Fields).Where(f => f.Contains(query)) : metadata[groupIndex].Fields;
        var rows = source.Where(f => HideEmpty.IsChecked != true || !f.Missing).ToArray();
        int pages = Math.Max(1, (rows.Length + FieldsPerPage - 1) / FieldsPerPage);
        fieldPage = Math.Clamp(fieldPage, 0, pages - 1);
        PreviousFields.IsEnabled = fieldPage > 0;
        NextFields.IsEnabled = fieldPage + 1 < pages;
        FieldCount.Text = (search ? "所有分组 · " : "") + $"{rows.Length} 个字段";
        FieldPages.Text = $"{fieldPage + 1} / {pages}";
        Message.Text = rows.Length == 0 ? "没有匹配的字段" : "";
        Feedback.Text = "";
        Fields.ItemsSource = rows.Skip(fieldPage * FieldsPerPage).Take(FieldsPerPage).ToArray();
        FieldsScroll.ScrollToTop();
    }

    private void CopyClick(object sender, RoutedEventArgs e) => Copy((string)((Button)sender).Tag);

    private void CopyMissingClick(object sender, RoutedEventArgs e)
    {
        if (SetRows.SelectedItem is Coverage row)
            Copy(string.Concat(row.Missing.Select(char.ConvertFromUtf32)));
    }

    private void Copy(string value)
    {
        try
        {
            Clipboard.SetText(value);
            Feedback.Text = "已复制";
        }
        catch (ExternalException)
        {
            Feedback.Text = "剪贴板占用中，请重试";
        }
    }
}

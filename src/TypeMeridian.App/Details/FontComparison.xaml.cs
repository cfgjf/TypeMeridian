using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace TypeMeridian.App;

internal partial class FontComparison : UserControl
{
    private sealed record Choice(FontRecord Face)
    {
        public string Name => $"{Face.Family} · {Face.Style}";
        public string Origin => $"{Sources.Origin(Face)} · {Path.GetFileName(Face.Path)}" +
            (Face.FaceCount > 1 ? $" #{Face.Index}" : "");
    }

    private sealed class Line(Choice[] choices, Choice selected, string text, Action changed) : INotifyPropertyChanged
    {
        public Choice[] Choices => choices;
        public Choice Selected
        {
            get => selected;
            set
            {
                if (value == null || value == selected) return;
                selected = value;
                Refresh(Text);
                changed();
            }
        }
        public string Text { get; private set; } = text;
        public string Missing { get; private set; } = selected.Face.Missing(text);
        public string Status => Text.Length == 0 ? "" : Missing.Length == 0 ? "全部覆盖" : $"缺字  {Missing}";
        public event PropertyChangedEventHandler? PropertyChanged;

        public void Refresh(string sample)
        {
            Text = sample;
            Missing = selected.Face.Missing(sample);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }

    private readonly List<Line> lines = [];
    private Choice[] options = [];

    public FontComparison() => InitializeComponent();

    internal event Action? Back;

    internal void ShowFonts(IReadOnlyList<FontRecord> initial, IReadOnlyList<FontRecord> choices, string text)
    {
        var start = initial.DistinctBy(f => f.Key).Take(5).ToArray();
        options = start.Concat(choices).DistinctBy(f => f.Key).Select(f => new Choice(f)).ToArray();
        lines.Clear();
        Sample.Text = string.IsNullOrWhiteSpace(text) ? "今天也很努力呢！" : text;
        foreach (var choice in options.Take(start.Length))
            lines.Add(new Line(options, choice, Sample.Text, UpdateFilter));
        UpdateFilter();
    }

    private void SampleChanged(object sender, TextChangedEventArgs e)
    {
        foreach (var line in lines) line.Refresh(Sample.Text);
        if (Covered.IsChecked == true) UpdateFilter();
    }

    private void BackClick(object sender, RoutedEventArgs e) => Back?.Invoke();

    private void FilterClick(object sender, RoutedEventArgs e) => UpdateFilter();

    // 只过滤对比页的行，不改动原始候选与用户选定的字面。
    private void UpdateFilter()
    {
        bool filter = Covered.IsChecked == true;
        var visible = lines.Where(line => !filter || line.Missing.Length == 0).ToArray();
        if (!Lines.Items.Cast<Line>().SequenceEqual(visible)) Lines.ItemsSource = visible;
        NoMatches.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Add.IsEnabled = !filter && lines.Count < Math.Min(5, options.Length);
    }

    private void AddClick(object sender, RoutedEventArgs e)
    {
        var next = options.First(o => !lines.Any(l => l.Selected == o));
        lines.Add(new Line(options, next, Sample.Text, UpdateFilter));
        UpdateFilter();
    }

    private void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (lines.Count <= 2) return;
        lines.Remove((Line)((Button)sender).DataContext);
        UpdateFilter();
    }
}

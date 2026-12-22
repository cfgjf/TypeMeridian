using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TypeMeridian.App;

internal partial class FontFinder
{
    private readonly LetterSelection selection = new();
    private CancellationTokenSource? detection;
    private bool fine, drawing;
    private double zoom = 1;
    private Point anchor;
    private Piece? dragged;
    private readonly List<(Piece Piece, Rect Area)> hitAreas = [];
    internal IReadOnlyList<Piece> Suggestions => selection.Candidates;
    internal bool Detecting => detection != null;

    private void ResetEditor()
    {
        StopDrag();
        selection.Reset();
        hitAreas.Clear();
        Marks.Children.Clear();
        Emphasis.Source = null;
        Picks.Children.Clear();
        fine = drawing = false;
        zoom = 1;
        Viewport.ScrollToHome();
    }

    private void DirectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Working != null && !drawing) StartDetection();
    }

    private void ModeClick(object sender, RoutedEventArgs e)
    {
        if (sender == Draw)
        {
            CancelDetection();
            drawing = true;
            RefreshEditor();
            return;
        }
        if (!drawing && fine == (sender == Fine)) return;
        drawing = false;
        fine = sender == Fine;
        StartDetection();
    }

    private void CancelDetection()
    {
        detection?.Cancel();
        detection = null;
    }

    private async void StartDetection(double? degrees = null)
    {
        if (source is not { } input) return;
        CancelDetection();
        using var job = new CancellationTokenSource();
        detection = job;
        Emphasis.Source = null;
        bool vertical = Direction.SelectedIndex == 1, detailed = fine;
        LayoutPhoto();
        RefreshEditor();
        try
        {
            if (prepared == null)
            {
                var adjusted = await Task.Run(() => ImageCorrection.Prepare(input, degrees, job.Token), job.Token);
                if (detection != job) return;
                prepared = adjusted;
                correction = adjusted.Degrees;
                if (degrees == null) autoAngle = correction;
                Adjust.Content = correction == 0 ? "校正角度" : $"校正 {correction:0.##}°";
            }
            // 两种底图的选框坐标相同，切换背景后重算拆分建议，保留已选字及顺序。
            var image = prepared.View(removeBackground);
            Photo.Source = image;
            LayoutPhoto();
            var (boxes, overlay) = await Task.Run(() => LetterDetection.Detect(image, vertical, detailed, job.Token), job.Token);
            if (detection != job) return;
            selection.Suggest(boxes);
            Emphasis.Source = overlay;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ImageSearch.Unreadable(ex))
        {
            if (detection != job) return;
            prepared ??= new CorrectedImage(input, null, null, 0);
            Photo.Source = Working;
            selection.Suggest([]);
            LayoutPhoto();
        }
        finally
        {
            if (detection == job)
            {
                detection = null;
                RefreshEditor();
            }
        }
    }

    private void ToggleBackground(object sender, RoutedEventArgs e)
    {
        if (prepared?.Clean == null || Detecting) return;
        StopDrag();
        removeBackground = !removeBackground;
        StartDetection();
    }

    private bool enhance = true;

    private void ToggleEmphasis(object sender, RoutedEventArgs e)
    {
        enhance = !enhance;
        ShowEmphasis();
    }

    private void ShowEmphasis()
    {
        bool available = !drawing && Emphasis.Source != null;
        ContrastButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        MainWindow.Highlight(ContrastButton, enhance);
        Emphasis.Visibility = available && enhance ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshEditor()
    {
        CleanBackgroundButton.Visibility = prepared?.Clean == null ? Visibility.Collapsed : Visibility.Visible;
        CleanBackgroundButton.IsEnabled = !Detecting;
        MainWindow.Highlight(CleanBackgroundButton, removeBackground);
        MainWindow.Highlight(Normal, !drawing && !fine);
        MainWindow.Highlight(Fine, !drawing && fine);
        MainWindow.Highlight(Draw, drawing);
        ShowEmphasis();
        int count = selection.Chosen.Count;
        Adjust.IsEnabled = Direction.IsEnabled = Normal.IsEnabled = Fine.IsEnabled = Draw.IsEnabled = !Detecting;
        PickCount.Text = $"已选  {count} / {LetterSelection.Limit}";
        Next.IsEnabled = count > 0 && !Detecting;
        Undo.IsEnabled = selection.CanUndo && !Detecting;
        ClearPicks.IsEnabled = count != 0 && !Detecting;
        Picks.IsEnabled = !Detecting;
        EmptyPicks.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Advice.Text = Detecting ? "正在分离文字…" :
            count == LetterSelection.Limit ? "已选满 10 个字，点下方缩略图可移除。" :
            drawing ? "拖框选取一个字，选中后自动编号。" :
            Suggestions.Count == 0 ? "未找到清晰的字，试试精细拆分或框选。" :
            fine ? "拖动拼字，右键点粘连处切开。" :
            "点选单字，将一块拖到另一块上拼字。";
        Picks.Children.Clear();
        for (int i = 0; i < count; i++)
        {
            var piece = selection.Chosen[i];
            var button = new Button
            {
                Style = (Style)FindResource("QuietButton"), Padding = new Thickness(2),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch, ToolTip = $"移除第 {i + 1} 个字"
            };
            var number = new TextBlock { Text = (i + 1).ToString(), HorizontalAlignment = HorizontalAlignment.Center,
                FontSize = 11, FontWeight = FontWeights.SemiBold };
            number.SetResourceReference(ForegroundProperty, "Jade");
            DockPanel.SetDock(number, Dock.Bottom);
            button.Content = new DockPanel { Children = { number, new Image { Source = piece.Extract(Working!) } } };
            button.Click += (_, _) => Toggle(piece);
            Picks.Children.Add(button);
        }
        DrawMarks();
    }

    private void Toggle(Piece piece)
    {
        if (selection.Toggle(piece)) RefreshEditor();
        else Advice.Text = "最多选 10 个字，请先移除一个。";
    }

    private void ClearSelected(object sender, RoutedEventArgs e)
    {
        selection.Clear();
        RefreshEditor();
    }

    private void UndoEdit(object sender, RoutedEventArgs e)
    {
        if (Detecting) return;
        StopDrag();
        selection.Undo();
        RefreshEditor();
    }

    private void ViewResized(object sender, SizeChangedEventArgs e) => LayoutPhoto();

    private void LayoutPhoto()
    {
        if (Working == null || Viewport.ActualWidth <= 0 || Viewport.ActualHeight <= 0) return;
        double scale = zoom * Math.Min(Viewport.ActualWidth / Working.PixelWidth, Viewport.ActualHeight / Working.PixelHeight);
        Surface.Width = Math.Max(1, Math.Floor(Working.PixelWidth * scale));
        Surface.Height = Math.Max(1, Math.Floor(Working.PixelHeight * scale));
        ZoomOut.IsEnabled = zoom > 1;
        ZoomIn.IsEnabled = zoom < 16;
        DrawMarks();
    }

    private void ZoomClick(object sender, RoutedEventArgs e) =>
        SetZoom(sender == Fit ? 1 : sender == ZoomIn ? zoom * 1.5 : zoom / 1.5);

    private void ZoomWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        SetZoom(e.Delta > 0 ? zoom * 1.5 : zoom / 1.5);
        e.Handled = true;
    }

    private void SetZoom(double value)
    {
        if (Working == null || double.IsNaN(Surface.Width)) return;
        StopDrag();
        double x = (Viewport.HorizontalOffset + Math.Min(Viewport.ViewportWidth, Surface.Width) / 2) / Surface.Width;
        double y = (Viewport.VerticalOffset + Math.Min(Viewport.ViewportHeight, Surface.Height) / 2) / Surface.Height;
        zoom = Math.Clamp(value, 1, 16);
        LayoutPhoto();
        Viewport.ScrollToHorizontalOffset(x * Surface.Width - Viewport.ViewportWidth / 2);
        Viewport.ScrollToVerticalOffset(y * Surface.Height - Viewport.ViewportHeight / 2);
    }

    private Rect Screen(Int32Rect box)
    {
        double sx = Surface.Width / Working!.PixelWidth, sy = Surface.Height / Working.PixelHeight;
        return new Rect(box.X * sx, box.Y * sy, box.Width * sx, box.Height * sy);
    }

    // 切换拆分精度时保留已选框，不让它底下的新碎片挡住取消选择的操作。
    private IEnumerable<Piece> VisibleCandidates()
    {
        if (drawing) yield break;
        foreach (var piece in Suggestions)
        {
            var rect = Screen(piece.Bounds);
            var center = new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
            if (!selection.Chosen.Any(p => Screen(p.Bounds).Contains(center))) yield return piece;
        }
    }

    // 仅在框或缩放改变时换算坐标。鼠标移动时优先命中已选框和重叠的小偏旁。
    private Piece? Hit(Point point)
    {
        foreach (var (piece, area) in hitAreas)
            if (area.Contains(point)) return piece;
        return null;
    }

    private void DrawMarks()
    {
        Marks.Children.Clear();
        hitAreas.Clear();
        Target.Visibility = Guide.Visibility = Visibility.Collapsed;
        if (Working == null || Detecting || double.IsNaN(Surface.Width)) return;
        Surface.Cursor = drawing ? Cursors.Cross : Cursors.Arrow;
        foreach (var candidate in VisibleCandidates().OrderBy(p => (long)p.Bounds.Width * p.Bounds.Height))
            Outline(candidate, 0);
        for (int i = 0; i < selection.Chosen.Count; i++) Outline(selection.Chosen[i], i + 1);
    }

    private void Outline(Piece piece, int number)
    {
        var rect = Screen(piece.Bounds);
        bool picked = number > 0;
        if (picked) hitAreas.Insert(0, (piece, rect));
        else hitAreas.Add((piece, rect));
        var border = new Border
        {
            Width = rect.Width, Height = rect.Height, CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(picked ? 2 : 1),
            BorderBrush = new SolidColorBrush(picked ? Color.FromRgb(0, 139, 107) : Color.FromArgb(190, 26, 152, 145)),
            Background = picked ? new SolidColorBrush(Color.FromArgb(42, 0, 185, 142)) : null
        };
        Canvas.SetLeft(border, rect.X);
        Canvas.SetTop(border, rect.Y);
        Marks.Children.Add(border);
        if (!picked) return;
        var tag = new Border
        {
            Background = border.BorderBrush, CornerRadius = new CornerRadius(4), Padding = new Thickness(4, 1, 4, 1),
            Child = new TextBlock { Text = number.ToString(), Foreground = Brushes.White, FontSize = 11,
                FontWeight = FontWeights.SemiBold }
        };
        Canvas.SetLeft(tag, rect.X);
        Canvas.SetTop(tag, Math.Max(0, rect.Y - 16));
        Marks.Children.Add(tag);
    }

    private void PointerDown(object sender, MouseButtonEventArgs e)
    {
        if (Detecting || Working == null) return;
        anchor = e.GetPosition(Surface);
        dragged = drawing ? null : Hit(anchor);
        if (!drawing && dragged == null) return;
        Surface.CaptureMouse();
        e.Handled = true;
    }

    private void CutAtPointer(object sender, MouseButtonEventArgs e)
    {
        if (Detecting || drawing || Working == null) return;
        var p = e.GetPosition(Surface);
        if (Hit(p) is not { } piece) return;
        bool vertical = Direction.SelectedIndex == 1;
        int at = (int)Math.Round(vertical ? p.Y * Working.PixelHeight / Surface.Height
                                         : p.X * Working.PixelWidth / Surface.Width);
        if (selection.Cut(piece, at, vertical)) RefreshEditor();
        e.Handled = true;
    }

    private void PointerLeft(object sender, MouseEventArgs e)
    {
        if (!Surface.IsMouseCaptured) Target.Visibility = Guide.Visibility = Visibility.Collapsed;
    }

    private void DragLost(object sender, MouseEventArgs e) => StopDrag();

    private void StopDrag()
    {
        dragged = null;
        Target.Visibility = Guide.Visibility = Ghost.Visibility = Visibility.Collapsed;
        DragPicture.Source = null;
        if (Surface.IsMouseCaptured) Surface.ReleaseMouseCapture();
    }

    private bool IsDrag(Point p) => Math.Abs(p.X - anchor.X) >= SystemParameters.MinimumHorizontalDragDistance
        || Math.Abs(p.Y - anchor.Y) >= SystemParameters.MinimumVerticalDragDistance;

    private void PointerMoved(object sender, MouseEventArgs e)
    {
        if (Detecting || Working == null) return;
        var point = e.GetPosition(Surface);
        if (drawing)
        {
            if (Surface.IsMouseCaptured) ShowTarget(CropRect(point));
            return;
        }
        var target = Hit(point);
        Surface.Cursor = target == null ? Cursors.Arrow : Cursors.Hand;
        if (target == null) Target.Visibility = Visibility.Collapsed;
        else ShowTarget(Screen(target.Bounds));
        if (dragged == null || !Surface.IsMouseCaptured || !IsDrag(point))
        {
            Guide.Visibility = Visibility.Collapsed;
            if (fine && target != null)
            {
                var rect = Screen(target.Bounds);
                bool vertical = Direction.SelectedIndex == 1;
                Guide.X1 = vertical ? rect.Left : point.X;
                Guide.X2 = vertical ? rect.Right : point.X;
                Guide.Y1 = vertical ? point.Y : rect.Top;
                Guide.Y2 = vertical ? point.Y : rect.Bottom;
                Guide.Visibility = Visibility.Visible;
            }
            return;
        }
        DragPicture.Source ??= dragged.Extract(Working);
        Canvas.SetLeft(Ghost, point.X + 10);
        Canvas.SetTop(Ghost, point.Y + 10);
        Guide.X1 = anchor.X;
        Guide.Y1 = anchor.Y;
        Guide.X2 = point.X;
        Guide.Y2 = point.Y;
        Guide.Visibility = Ghost.Visibility = Visibility.Visible;
    }

    private void ShowTarget(Rect rect)
    {
        Canvas.SetLeft(Target, rect.Left);
        Canvas.SetTop(Target, rect.Top);
        Target.Width = rect.Width;
        Target.Height = rect.Height;
        Target.Visibility = Visibility.Visible;
    }

    private Rect CropRect(Point point)
    {
        var rect = new Rect(anchor, point);
        rect.Intersect(new Rect(0, 0, Surface.Width, Surface.Height));
        return rect;
    }

    private void PointerUp(object sender, MouseButtonEventArgs e)
    {
        if (!Surface.IsMouseCaptured) return;
        var start = anchor;
        var end = e.GetPosition(Surface);
        StopDrag();
        ApplyGesture(start, end);
        e.Handled = true;
    }

    internal void ApplyGesture(Point start, Point end)
    {
        if (Detecting || Working == null) return;
        anchor = start;
        if (drawing)
        {
            var rect = CropRect(end);
            if (rect.Width < 3 || rect.Height < 3) return;
            double sx = Working.PixelWidth / Surface.Width, sy = Working.PixelHeight / Surface.Height;
            int x = (int)Math.Floor(rect.Left * sx), y = (int)Math.Floor(rect.Top * sy);
            int right = Math.Min(Working.PixelWidth, (int)Math.Ceiling(rect.Right * sx));
            int bottom = Math.Min(Working.PixelHeight, (int)Math.Ceiling(rect.Bottom * sy));
            Toggle(new Piece(new Int32Rect(x, y, right - x, bottom - y)));
            return;
        }
        var source = Hit(start);
        if (source == null) return;
        var target = Hit(end);
        if (target == source && !IsDrag(end)) Toggle(source);
        else if (target != null && target != source)
        {
            selection.Merge(source, target);
            RefreshEditor();
            Advice.Text = "已拼合。点选新字，或继续拖入其他部分。";
        }
    }
}

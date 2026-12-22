using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using TypeMeridian.App;
using TypeMeridian.Windows;
using static TypeMeridian.Tests.Program;

namespace TypeMeridian.Tests;

internal static class SearchResultsTests
{
    public static async Task CheckBoxes(FontFinder finder, string output)
    {
        CheckSelectionLimit();
        await CheckBackground(finder);
        await CheckCorrection(finder, output);
        async Task<Piece[]> Load()
        {
            finder.LoadFile("data/synthetic/s01.png");
            await WaitForDetection(finder);
            Check(!finder.Detecting && finder.Suggestions.Count >= 7 && finder.Surface.Width > 0 &&
                  finder.Surface.Height > 0 && !finder.Next.IsEnabled, "样图应至少分出七个字，未选字时不能继续");
            return finder.Suggestions.ToArray();
        }

        // 命中测试使用 Surface 的坐标，原图像素需跟随窗口缩放。
        Point Center(Piece piece)
        {
            var image = (BitmapSource)finder.Photo.Source!;
            var box = piece.Bounds;
            return new Point((box.X + box.Width * .5) * finder.Surface.Width / image.PixelWidth,
                (box.Y + box.Height * .5) * finder.Surface.Height / image.PixelHeight);
        }
        void Pick(Piece piece) => finder.ApplyGesture(Center(piece), Center(piece));
        Letter[] Paired() => finder.InputLetters.Items.Cast<Letter>().ToArray();

        // 只有 PNG 文件头的截图会让 WPF 解码器抛出 FileFormatException。
        var incomplete = Path.Combine(output, "不完整.png");
        File.WriteAllBytes(incomplete, File.ReadAllBytes("data/synthetic/s01.png")[..8]);
        finder.LoadFile(incomplete);
        Check(finder.AcceptsImage && !finder.Detecting && finder.Photo.Source == null &&
              finder.StartMessage.Text.Contains("无法打开图片"), "损坏截图应提示重选并留在开始页");
        var boxes = await Load();
        var layer = finder.Emphasis.Source;
        var photo = finder.Photo.Source;
        Check(layer != null && finder.Emphasis.IsVisible, "应显示候选笔画增强层");
        Click(finder.ContrastButton);
        Check(!finder.Emphasis.IsVisible && finder.Photo.Source == photo && finder.Suggestions.SequenceEqual(boxes),
            "切换对比度不应修改原图或重新拆字");
        Click(finder.ContrastButton);
        Check(finder.Emphasis.Source == layer && finder.Emphasis.IsVisible, "恢复对比度应复用增强层");
        Pick(boxes[4]);
        Pick(boxes[0]);
        var original = finder.Photo.Source;
        finder.LoadImage(new GrayImage(1, 1, [255]).Bitmap());
        Check(finder.Photo.Source == original && finder.Picks.Children.Count == 2 && finder.Next.IsEnabled,
            "选字期间不能被新图片覆盖");
        finder.ApplyGesture(Center(boxes[4]), Center(boxes[0]));
        Check(finder.Picks.Children.Count == 1 && finder.Suggestions.Count == boxes.Length - 1, "拖动应拼合两个已选图块");
        Click(finder.Undo);
        Check(finder.Suggestions.SequenceEqual(boxes) && finder.Picks.Children.Count == 2, "撤销应还原选字和拆分结果");

        Click(finder.Next);
        finder.Original.Text = "努、 今";
        await Settle();
        var pair = Paired();
        Check(finder.Go.IsEnabled && pair is [{ Number: 1, Text: "努" }, { Number: 2, Text: "今" }] &&
              ((CroppedBitmap)pair[0].Picture).SourceRect == boxes[4].Bounds &&
              ((CroppedBitmap)pair[1].Picture).SourceRect == boxes[0].Bounds,
            "应按点击顺序配字，跳过标点和空格");
        finder.Original.Text = "𠀀、□";
        await Settle();
        Check(!finder.Go.IsEnabled && Paired()[1].Text == "□", "缺失建议必须保留位置，补齐前不可找字");
        Click(Children<Button>(finder.InputLetters).Last());
        Check(finder.Original.SelectedText == "□", "点击配字时应正确跳过标点和辅助平面字符");
        finder.Original.SelectedText = "今";
        Check(finder.Go.IsEnabled && Paired()[1].Text == "今", "修改建议后应恢复检索");
        finder.Original.Text = "努、 今";
        finder.Original.Text += "w";
        Check(!finder.Go.IsEnabled && Paired().SequenceEqual(pair), "多输入一个字不应移动或替换已选样张");
        finder.Original.Text = "努今";
        Click(finder.BackToPicks);
        Check(finder.Editor.IsVisible && finder.Picks.Children.Count == 2, "返回选字时丢失了已选项");
        Click(finder.Next);
        finder.LoadFile("data/synthetic/s01.png");
        Check(finder.Workspace.IsVisible && finder.Photo.Source == original && finder.Original.Text == "努今" &&
              finder.Go.IsEnabled, "未改变选字时应保留原文，查询页也不能被新图片覆盖");
        Click(finder.Restart);
        Check(finder.AcceptsImage && finder.Photo.Source == null && finder.Emphasis.Source == null && finder.Picks.Children.Count == 0 &&
              finder.Original.Text.Length == 0 && Paired().Length == 0, "重新搜索应清空图片、选择和配字");

        foreach (var piece in (await Load()).Take(7)) Pick(piece);
        await Settle();
        Save(finder, output, "finder-picks");
        Click(finder.Next);
        await Settle();
        Save(finder, output, "finder-suggestions");
        Console.WriteLine($"系统识字  {finder.Original.Text}  {finder.Status.Text}");
        finder.Original.Text = "今天也很努力呢！";
        Check(finder.Go.IsEnabled && string.Concat(Paired().Select(l => l.Text)) == "今天也很努力呢",
            "正常点选七个汉字后应可直接开始找字");
        await Settle();
        Save(finder, output, "finder-pairing");
    }

    private static async Task CheckBackground(FontFinder finder)
    {
        // 给直立样图加一条贴边黑线。即使不旋转也应保留两张同尺寸的工作图。
        var input = GrayImage.Load("data/synthetic/s01.png");
        for (int y = 0; y < input.Height; y++) input.Pixels[y * input.Width] = 0;
        var bitmap = input.Bitmap();
        bitmap.Freeze();
        var fixedAngle = ImageCorrection.Prepare(bitmap, 0, default);
        Check(fixedAngle.Clean != null && fixedAngle.Raw == bitmap &&
              GrayImage.FromBitmap(fixedAngle.Clean).Pixels[0] == 255 &&
              GrayImage.FromBitmap(fixedAngle.Raw).Pixels[0] == 0, "零度时应清理背景并保留原图");

        finder.LoadImage(bitmap);
        await WaitForDetection(finder);
        Check(finder.CleanBackgroundButton.IsVisible, "存在边线时应能切换去背景");
        var clean = finder.Photo.Source;
        var box = finder.Suggestions[0].Bounds;
        var point = new Point((box.X + box.Width * .5) * finder.Surface.Width / input.Width,
            (box.Y + box.Height * .5) * finder.Surface.Height / input.Height);
        finder.ApplyGesture(point, point);
        Click(finder.Next);
        finder.Original.Text = "今";
        Check(((Letter)finder.InputLetters.Items[0]).WithBackground != null, "启用去背景时还应比较保留背景的同一区域");
        Click(finder.BackToPicks);
        Click(finder.CleanBackgroundButton);
        await WaitForDetection(finder);
        Check(finder.Photo.Source != clean && finder.Picks.Children.Count == 1, "切换去背景不应移动或丢失选框");
        Click(finder.Next);
        var letter = (Letter)finder.InputLetters.Items[0];
        Check(letter.Text == "今" && letter.WithBackground == null && ((CroppedBitmap)letter.Picture).SourceRect == box,
            "关闭去背景后只用原图，保留已配文字和坐标");
        Click(finder.Restart);

        // 一块贴边的正文即使占全图墨量不多，也不能把整段清空。
        var pixels = Enumerable.Repeat((byte)255, 90 * 20).ToArray();
        for (int y = 3; y < 17; y++)
        foreach (int x in new[] { 6, 35, 77 }) Array.Fill(pixels, (byte)0, y * 90 + x, 13);
        Check(ImageCorrection.Prepare(new GrayImage(90, 20, pixels).Bitmap(), 0, default).Clean == null,
            "去背景会抹掉尾部整字时应保留原图");

        // 白底黑框内的亮色笔画可作附加参考，外部白底必须排除。
        var hollow = Enumerable.Repeat((byte)255, 32 * 32).ToArray();
        for (int y = 1; y < 31; y++)
        {
            Array.Fill(hollow, (byte)0, y * 32 + 1, 30);
            if (y is >= 4 and < 28) Array.Fill(hollow, (byte)255, y * 32 + 4, 24);
        }
        var interior = HollowLetter.TryExtract(new GrayImage(32, 32, hollow));
        Check(interior != null && interior.Pixels[0] == 255 && interior.Pixels[16 * 32 + 16] == 0,
            "空心描边应提取内侧亮区");
        Check(HollowLetter.TryExtract(input) == null, "普通正文不能整块填黑");
    }

    private static async Task WaitForDetection(FontFinder finder)
    {
        for (int i = 0; i < 500 && finder.Detecting; i++) await Task.Delay(10);
        Check(!finder.Detecting, "拆分超时");
        await Settle();
    }

    private static async Task CheckCorrection(FontFinder finder, string output)
    {
        var original = GrayImage.Load("data/synthetic/s01.png");
        var tilted = Lettering.Rotate(original, Math.PI / 10);
        finder.LoadImage(tilted.Bitmap());
        await WaitForDetection(finder);
        Check(finder.Suggestions.Count == 8, "倾斜行应分出七个正文和一个标点");
        Click(finder.Adjust);
        Check(Math.Abs(finder.Angle.Value + 18) <= 1, "倾角方向或校正角度错误");
        await Settle();
        Save(finder, output, "finder-angle");
        Click(finder.Turn);
        Click(finder.ApplyRotation);
        await WaitForDetection(finder);
        Check(finder.Direction.SelectedIndex == 1 && finder.Suggestions.Count == 8, "转 90° 应改为竖排并重新拆分");
        Click(finder.Fine);
        await WaitForDetection(finder);
        Check(finder.Suggestions.Count > 8, "精细拆分应能分开相邻的笔画");
        Click(finder.Draw);
        finder.ApplyGesture(new Point(3, 3), new Point(finder.Surface.Width - 3, finder.Surface.Height / 8));
        Check(finder.Picks.Children.Count == 1, "手动画框后应可在已选区看到该字");
        Click(finder.Restart);
    }

    private static void CheckSelectionLimit()
    {
        var selection = new LetterSelection();
        var pieces = Enumerable.Range(0, 11).Select(x => new Piece(new Int32Rect(x * 10, 0, 8, 8))).ToArray();
        foreach (var piece in pieces.Take(10)) Check(selection.Toggle(piece), "未满十字时应允许框选");
        Check(!selection.Toggle(pieces[10]) && selection.Chosen.Count == 10, "不能选入第十一个字");
        selection.Merge(pieces[7], pieces[2]);
        Check(selection.Chosen.Count == 9 && selection.Chosen[2].Bounds == new Int32Rect(20, 0, 58, 8) &&
              selection.Chosen[3] == pieces[3] && selection.Chosen[7] == pieces[8],
            "合并手动选中的图块应沿用较早的编号，其余编号按原顺序递补");
        var joined = selection.Chosen[2];
        Check(selection.Cut(joined, 40, false) && selection.Candidates.Count == 2 &&
              selection.Candidates[0].Bounds.Width == 20 && selection.Candidates[1].Bounds.X == 40,
            "粘连文字应能从指定位置切开");
        selection.Undo();
        Check(selection.Chosen[2] == joined, "切分后撤销应还原已选编号");
    }

    // 使用清理测试中三份不同路径的合成字体。距离不同、名称不同也要按所选字形合并。
    public static void SameShape(IReadOnlyList<FontRecord> copies)
    {
        var other = copies[2] with { Family = "另一名称" };
        var letters = Letters("TT");
        var (hits, failed) = SearchResults.Build(
            [(other, 0.003), (copies[0], 0.001), (copies[1], 0.001)], letters, default);
        Check(failed == 0 && hits.Count == 1 && hits[0].Faces.SequenceEqual([copies[0], copies[1], other]),
            "单字重复时应合并同形来源，并保持同分次序");
        var hit = hits[0];
        var first = hit.Letters;
        Check(first is [not null, not null], "重复字应保留两列样张");
        hit.PreferActive(f => f == other);
        var third = hit.Letters;
        Check(hit.Face == other && third is [not null, not null] && third[0] != first[0],
            "同形组应优先显示已启用的字面及其实际样张");
        hit.PreferActive(f => f != copies[0]);
        Check(hit.Face == copies[1], "多款已启用时应沿用原始排名");
        hit.PreferActive(_ => false);
        Check(hit.Face == copies[0] && hit.Letters == first, "全部停用后应恢复组内首项");
        hit.Face = other;
        hit.PreferActive(_ => true);
        Check(hit.Face == other && hit.Letters == third && hit.Distance == 0.001 &&
              hit.Faces.SequenceEqual([copies[0], copies[1], other]),
            "手选来源后应保留对应样张，原始来源顺序和排序距离不变");
        hit.Face = copies[0];
        Check(hit.Letters[0] == first[0], "切回首项未取回原始预览");
    }

    public static void TopTen(IReadOnlyList<FontRecord> library)
    {
        var first = library.First(f => f.PostScript == "toolboxHeiGB18030-Medium");
        var thick = library.First(f => f.FamilyKey == first.FamilyKey && f.Style == "Ultra");
        var rest = library.Where(f => !Sources.Installed(f.Path) && f.Missing("今天也").Length == 0);
        // 故意把两款不同字重写成同名、同分，检查它们仍按实际图像分为两行。
        var second = thick with { Style = first.Style, PostScript = first.PostScript };
        var ranking = rest.Prepend(second).Prepend(first).DistinctBy(f => f.Key)
            .Take(32).Select(f => (f, 0.01)).ToList();
        var (hits, _) = SearchResults.Build(ranking, Letters("今天也"), default);
        Check(hits.Count == 10 && hits[0].Face == first && hits[1].Face == second,
            "同名同分不应合并字重差异明显的字面，且应返回十行");
    }

    private static Letter[] Letters(string text)
    {
        // 排名已给定，结果阶段只读取选中的正文。
        var placeholder = new GrayImage(1, 1, [255]).Bitmap();
        return text.Select((c, i) => new Letter(i + 1, c.ToString(), placeholder)).ToArray();
    }
}

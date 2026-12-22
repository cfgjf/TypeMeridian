using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TypeMeridian.App;
using static TypeMeridian.Tests.Program;

namespace TypeMeridian.Tests;

internal static class PreviewTests
{
    public static async Task CheckFrames(FontRecord face)
    {
        const int width = 224, height = 52;
        using var source = new HwndSource(new HwndSourceParameters("Preview.Tests", width, height)
            { WindowStyle = unchecked((int)0x80000000) });
        source.SizeToContent = SizeToContent.WidthAndHeight;
        var preview = new FontPreview { Face = face, Sample = "墨", Width = width, Height = height, Em = 32 };
        source.RootVisual = preview;

        int[] Frame()
        {
            preview.UpdateLayout();
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(preview);
            var pixels = new int[width * height];
            bitmap.CopyPixels(pixels, width * 4, 0);
            return pixels;
        }

        await Settle();
        var old = Frame();
        Check(old.Any(pixel => pixel != 0), "首张试排未绘制");
        preview.Sample = "墨衡墨衡墨衡";
        // 改字后先同步取帧，再让 UI 线程接收异步结果。长样张的笔画会延伸至右半边。
        for (int i = 0; i < 180; i++)
        {
            var frame = Frame();
            if (!frame.AsSpan().SequenceEqual(old))
            {
                Check(frame.Where((_, index) => index % width >= width / 2).Any(pixel => pixel != 0),
                    "同一字面换文字时，新样张就绪前不应清空原画面");
                return;
            }
            await Task.Delay(16);
        }
        throw new InvalidOperationException("切换试排文字后仍停留在旧样张");
    }

    public static async Task CheckScrolledList(MainWindow window)
    {
        var rows = window.Rows;
        var last = (FontRow)rows.Items[^1];
        var item = rows.ItemContainerGenerator.ContainerFromItem(last);
        var preview = Children<FontPreview>(item).Single();
        var scroll = Children<ScrollViewer>(rows).First();
        var offset = scroll.VerticalOffset;
        var selection = rows.SelectedItem;
        window.Trial.Text = "还没输入完";
        window.Trial.Text = "等一下，别走！🦄";
        await Settle();

        Check(rows.SelectedItem == selection && scroll.VerticalOffset == offset &&
              rows.ItemContainerGenerator.ContainerFromItem(last) == item,
            "换字应保留选择、滚动位置和已显示的行");
        Check(preview.Sample == window.Trial.Text && rows.Items.Cast<FontRow>().All(r => r.Sample == preview.Sample),
            "连续输入后可见预览和滚出视口的行都应使用最终文字");
    }

    public static async Task CheckCoverage(MainWindow window)
    {
        var rows = window.Rows;
        var selected = (FontRow)rows.SelectedItem;
        window.Trial.Text = "墨🦄";
        await Settle();
        Check(selected.Missing.Contains("🦄") && window.CoverageLine.Text.Contains("🦄"),
            "试排文字的缺字应同步到列表和详情");
        Click(window.CoverButton);
        Check(rows.Items.Count == 0, "完整覆盖应过滤缺字字面");
        window.Trial.Text = "墨";
        await Settle();
        var first = rows.SelectedItem;
        window.Trial.Text = "墨墨";
        await Settle();
        Check(first != null && rows.SelectedItem == first && ((FontRow)first).Sample == "墨墨",
            "完整覆盖结果不变时应原地更新样张");
        Click(window.CoverButton);
    }
}

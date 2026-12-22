using System.Windows;
using System.Windows.Media.Imaging;
using TypeMeridian.Windows;

namespace TypeMeridian.App;

// 位置使用校正后的图像像素。合并保留各块的偏移，拼左右、上下结构都不移动笔画。
internal sealed class Piece
{
    private readonly Int32Rect[] parts;
    public Int32Rect Bounds { get; }

    public Piece(Int32Rect box)
    {
        Bounds = box;
        parts = [box];
    }

    public Piece(Piece first, Piece second)
    {
        parts = [.. first.parts, .. second.parts];
        var a = first.Bounds;
        var b = second.Bounds;
        int x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y);
        Bounds = new Int32Rect(x, y, Math.Max(a.X + a.Width, b.X + b.Width) - x,
            Math.Max(a.Y + a.Height, b.Y + b.Height) - y);
    }

    public BitmapSource Extract(BitmapSource image)
    {
        var crop = new CroppedBitmap(image, Bounds);
        crop.Freeze();
        if (parts.Length == 1) return crop;

        // 拖拽拼字时只取参与合并的图块，避免把包围框内的其它字也带入检索。
        var gray = GrayImage.FromBitmap(crop);
        var pixels = new byte[gray.Pixels.Length];
        if (gray.Pixels.Count(p => p >= 128) >= pixels.Length / 2) Array.Fill(pixels, (byte)255);
        foreach (var part in parts)
        for (int y = 0; y < part.Height; y++)
        {
            int start = (part.Y - Bounds.Y + y) * gray.Width + part.X - Bounds.X;
            Array.Copy(gray.Pixels, start, pixels, start, part.Width);
        }
        var picture = new GrayImage(gray.Width, gray.Height, pixels).Bitmap();
        picture.Freeze();
        return picture;
    }
}

internal sealed class LetterSelection
{
    internal const int Limit = 10;
    private readonly List<Piece> candidates = [];
    private readonly List<Piece> chosen = [];
    private readonly Stack<(Piece[] Candidates, Piece[] Chosen)> undo = [];

    public IReadOnlyList<Piece> Candidates => candidates;
    public IReadOnlyList<Piece> Chosen => chosen;
    public bool CanUndo => undo.Count > 0;

    public void Reset()
    {
        candidates.Clear();
        chosen.Clear();
        undo.Clear();
    }

    public void Suggest(IEnumerable<Int32Rect> boxes)
    {
        // 换拆分精度不改变已经点选的单字和编号。撤销只回到本轮拆分内。
        undo.Clear();
        candidates.Clear();
        candidates.AddRange(boxes.Select(box => new Piece(box)));
    }

    private void Remember() => undo.Push((candidates.ToArray(), chosen.ToArray()));

    public void Undo()
    {
        if (!undo.TryPop(out var previous)) return;
        candidates.Clear();
        candidates.AddRange(previous.Candidates);
        chosen.Clear();
        chosen.AddRange(previous.Chosen);
    }

    public bool Toggle(Piece piece)
    {
        int index = chosen.IndexOf(piece);
        if (index < 0 && chosen.Count == Limit) return false;
        Remember();
        if (index >= 0) chosen.RemoveAt(index);
        else chosen.Add(piece);
        return true;
    }

    public void Clear()
    {
        if (chosen.Count == 0) return;
        Remember();
        chosen.Clear();
    }

    public void Merge(Piece source, Piece target)
    {
        if (source == target) return;
        Remember();
        var joined = new Piece(source, target);
        candidates.Remove(source);
        candidates.Remove(target);
        candidates.Add(joined);

        // 已选碎片合并后沿用较早的编号。两个都未选时只拼接，等用户主动点选。
        int index = chosen.FindIndex(p => p == source || p == target);
        if (index < 0) return;
        chosen.RemoveAll(p => p == source || p == target);
        chosen.Insert(index, joined);
    }

    // 文字连成一块时，允许按阅读方向指定一个像素边界，切开的两块重新等待点选。
    public bool Cut(Piece piece, int at, bool vertical)
    {
        var a = piece.Bounds;
        var b = piece.Bounds;
        int start = vertical ? a.Y : a.X;
        if (at <= start || at >= start + (vertical ? a.Height : a.Width)) return false;
        if (vertical)
        {
            a.Height = at - a.Y;
            b.Y = at;
            b.Height -= a.Height;
        }
        else
        {
            a.Width = at - a.X;
            b.X = at;
            b.Width -= a.Width;
        }
        Remember();
        candidates.Remove(piece);
        chosen.Remove(piece);
        candidates.Add(new Piece(a));
        candidates.Add(new Piece(b));
        return true;
    }
}

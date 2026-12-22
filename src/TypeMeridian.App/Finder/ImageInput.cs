using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace TypeMeridian.App;

internal partial class FontFinder
{
    private CorrectedImage? prepared;
    private bool removeBackground = true;
    private BitmapSource? Working => prepared?.View(removeBackground);
    private const string Formats = "PNG、JPEG、BMP、TIFF";

    internal void LoadImage(BitmapSource bitmap)
    {
        if (!AcceptsImage) return;
        bitmap.Freeze();
        Direction.SelectedIndex = bitmap.PixelHeight > bitmap.PixelWidth ? 1 : 0;
        source = bitmap;
        Photo.Source = bitmap;
        ShowStep(Editor);
        StartDetection();
    }

    private void RestartSearch(object sender, RoutedEventArgs e)
    {
        CancelDetection();
        ClearResults();
        ResetEditor();
        source = null;
        prepared = null;
        removeBackground = true;
        Photo.Source = null;
        paired = [];
        letters = [];
        Original.Clear();
        InputLetters.ItemsSource = null;
        StartMessage.Text = Formats;
        ShowStep(Welcome);
        Focus();
    }

    private void OpenFile(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择文字图片",
            Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff|所有文件|*.*"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) LoadFile(dialog.FileName);
    }

    internal void LoadFile(string path)
    {
        if (!AcceptsImage) return;
        try
        {
            using var file = File.OpenRead(path);
            LoadImage(BitmapFrame.Create(file, BitmapCreateOptions.None, BitmapCacheOption.OnLoad));
        }
        catch (Exception ex) when (ImageSearch.Unreadable(ex) || ex is COMException)
        {
            InputError("无法打开图片，请检查文件或改用 PNG、JPEG。");
        }
    }

    private void InputError(string message) => StartMessage.Text = message;

    private void PasteImage(object sender, RoutedEventArgs e)
    {
        if (!Paste()) InputError("剪贴板里没有图片，请先复制一张截图。");
    }

    private bool Paste()
    {
        if (!AcceptsImage) return false;
        try
        {
            if (Clipboard.GetImage() is { } pasted) LoadImage(pasted);
            else if (Clipboard.GetFileDropList() is { Count: > 0 } files) LoadFile(files[0]!);
            else return false;
        }
        catch (ExternalException) { InputError("暂时无法读取剪贴板，请稍后重试。"); }
        return true;
    }

    private void Shortcut(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && AcceptsImage)
            e.Handled = Paste(); // 输入页让文本框正常接收文字粘贴。
        else if (Editor.Visibility == Visibility.Visible && e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control)
        {
            UndoEdit(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (Correction.Visibility == Visibility.Visible) HideCorrection(sender, e);
            else if (Editor.Visibility == Visibility.Visible) StopDrag();
            else Cancel();
            e.Handled = true;
        }
    }

    private void DragImage(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) && !e.Data.GetDataPresent(DataFormats.Bitmap))
            return;
        e.Effects = AcceptsImage ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void DropImage(object sender, DragEventArgs e)
    {
        if (!AcceptsImage) { e.Handled = true; return; }
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
            LoadFile(files[0]);
        else if (e.Data.GetData(DataFormats.Bitmap) is BitmapSource image)
            LoadImage(image);
        else return;
        e.Handled = true;
    }
}

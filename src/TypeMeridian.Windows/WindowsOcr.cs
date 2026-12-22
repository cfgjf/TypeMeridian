using System.Runtime.InteropServices;

namespace TypeMeridian.Windows;

// 仅调用系统提供的 WinRT OCR 接口。创建、识别和释放都在同一个 MTA 工作线程上完成。
internal sealed unsafe class WindowsOcr : IDisposable
{
    private Com engine;

    private WindowsOcr(nint pointer) => engine = new Com(pointer);

    internal static WindowsOcr? TryCreate(string languageTag)
    {
        const int multithreaded = 1;
        if (RoInitialize(multithreaded) < 0) return null;
        nint value = 0;
        try
        {
            using var languages = Factory("Windows.Globalization.Language", "9b0252ac-0c27-44f8-b792-9793fb66c63e");
            var createLanguage = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)languages[0];
            using var tag = new HString(languageTag);
            nint language;
            Check(createLanguage(languages.Pointer, tag.Pointer, &language));
            using var locale = new Com(language);

            using var engines = Factory("Windows.Media.Ocr.OcrEngine", "5bffa85a-3384-3540-9940-699120d428a8");
            var tryCreateFromLanguage = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)engines[3];
            Check(tryCreateFromLanguage(engines.Pointer, locale.Pointer, &value));
            return value == 0 ? null : new WindowsOcr(value);
        }
        catch (COMException) { return null; }
        finally
        {
            // 无引擎时在这里平衡 RoInitialize，成功时交给 Dispose。
            if (value == 0) RoUninitialize();
        }
    }

    internal string Read(GrayImage image, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(engine.Pointer == 0, this);
        try
        {
            using var bitmap = Bitmap(image);
            var recognizeAsync = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)engine[0];
            nint task;
            Check(recognizeAsync(engine.Pointer, bitmap.Pointer, &task));
            using var operation = new Com(task);
            Wait(operation, token);

            var getResults = (delegate* unmanaged[Stdcall]<nint, nint*, int>)operation[2];
            nint result;
            Check(getResults(task, &result));
            using var recognized = new Com(result);
            var getText = (delegate* unmanaged[Stdcall]<nint, nint*, int>)recognized[2];
            nint text;
            Check(getText(result, &text));
            using var line = new HString(text);
            var chars = WindowsGetStringRawBuffer(text, out int length);
            return length == 0 ? "" : new string(chars, 0, length);
        }
        catch (COMException)
        {
            token.ThrowIfCancellationRequested();
            return ""; // 系统未能识别这张图，保留手动配字。
        }
    }

    private static Com Bitmap(GrayImage image)
    {
        // CreateFromByteArray 将紧密排列的 8 位像素复制到系统 IBuffer，无需临时图片文件。
        using var buffers = Factory("Windows.Security.Cryptography.CryptographicBuffer", "320b7e22-3cb0-4cdf-8663-1d28910065eb");
        var createFromByteArray = (delegate* unmanaged[Stdcall]<nint, int, byte*, nint*, int>)buffers[3];
        nint data;
        fixed (byte* pixels = image.Pixels)
            Check(createFromByteArray(buffers.Pointer, image.Pixels.Length, pixels, &data));
        using var buffer = new Com(data);
        using var bitmaps = Factory("Windows.Graphics.Imaging.SoftwareBitmap", "df0385db-672f-4a9d-806e-c2442f343e86");
        var createCopyFromBuffer = (delegate* unmanaged[Stdcall]<nint, nint, int, int, int, nint*, int>)bitmaps[3];
        const int gray8 = 62;
        nint bitmap;
        Check(createCopyFromBuffer(bitmaps.Pointer, buffer.Pointer, gray8, image.Width, image.Height, &bitmap));
        return new Com(bitmap);
    }

    private static void Wait(Com operation, CancellationToken token)
    {
        var asyncInfo = new Guid("00000036-0000-0000-c000-000000000046");
        Check(Marshal.QueryInterface(operation.Pointer, in asyncInfo, out nint pointer));
        using var info = new Com(pointer);
        var getStatus = (delegate* unmanaged[Stdcall]<nint, int*, int>)info[1];
        var cancel = (delegate* unmanaged[Stdcall]<nint, int>)info[3];
        // 取消是异步请求。等这一张结束后再释放位图，否则同一引擎重试会收到上次的中止结果。
        bool cancelling = false;
        while (true)
        {
            int status;
            Check(getStatus(pointer, &status));
            if (status != 0) break;
            if (!cancelling && token.IsCancellationRequested)
            {
                cancel(pointer);
                cancelling = true;
            }
            Thread.Sleep(4);
        }
        token.ThrowIfCancellationRequested();
    }

    public void Dispose()
    {
        if (engine.Pointer == 0) return;
        engine.Dispose();
        engine = default;
        RoUninitialize();
    }

    // Windows SDK 的 WinRT 接口先列 IUnknown 和 IInspectable 共六个方法。
    // 下标从派生接口的第一个方法算起，每个成功返回的接口指针只释放一次。
    private readonly struct Com(nint pointer) : IDisposable
    {
        internal readonly nint Pointer = pointer;
        internal nint this[int index] => (*(nint**)Pointer)[6 + index];
        public void Dispose() => Marshal.Release(Pointer);
    }

    private readonly struct HString(nint pointer) : IDisposable
    {
        internal readonly nint Pointer = pointer;
        internal HString(string value) : this(0) => Check(WindowsCreateString(value, value.Length, out Pointer));
        public void Dispose() => WindowsDeleteString(Pointer);
    }

    private static Com Factory(string name, string interfaceId)
    {
        using var className = new HString(name);
        Check(RoGetActivationFactory(className.Pointer, new Guid(interfaceId), out nint factory));
        return new Com(factory);
    }

    private static void Check(int result)
    {
        if (result < 0) throw new COMException("系统文字识别不可用", result);
    }

    [DllImport("combase.dll")]
    private static extern int RoInitialize(int type);
    [DllImport("combase.dll")]
    private static extern void RoUninitialize();
    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(nint name, in Guid interfaceId, out nint factory);
    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string value, int length, out nint pointer);
    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(nint pointer);
    [DllImport("combase.dll")]
    private static extern char* WindowsGetStringRawBuffer(nint pointer, out int length);
}

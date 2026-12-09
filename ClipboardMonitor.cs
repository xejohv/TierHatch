using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TierHatch;

internal sealed class ClipboardMonitor : IDisposable
{
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    private string? lastSignature;

    /// <summary>接收文件落盘的根目录。</summary>
    public string ReceiveRoot { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TierHatch", "Received");
    private string? lastSkippedKey;

    public event Action<ClipboardContent>? LocalContentChanged;

    /// <summary>本机复制了文件或图片：走 offer + 分块通道，等对端点了才传。</summary>
    public event Action<List<string>>? LocalFilesChanged;
    public event Action<string>? LocalSkipped;

    /// <summary>
    /// 首屏基线不能在构造函数里做。剪贴板一旦被别人攥着（远程桌面、剪贴板同步工具都会），
    /// 第一次读就会卡在 OLE 上，主线程永远走不到 Application.Run，托盘和悬浮条都起不来，
    /// 而且那次没返回的 OpenClipboard 会把整个系统的剪贴板锁死——所有程序复制都失败。
    /// 改成第一次 Tick 时补，卡住也只是跳过一轮。
    /// </summary>
    private bool baselinePending = true;

    /// <summary>连续几轮读得异常慢：说明有人在抢，主动把间隔拉长，别硬撞。</summary>
    private int slowRounds;
    private bool clipboardBusy;
    private const int NormalInterval = 1000;
    private const int BackoffInterval = 3000;

    public ClipboardMonitor()
    {
        timer.Tick += (_, _) => Poll();
    }

    private void CaptureBaseline()
    {
        // 剪贴板里已经有文件/图片时也要算进基线，否则软件一启动就把旧内容当成"刚复制"，
        // 对端平白多出一条待接收。
        try
        {
            var initialFiles = ReadClipboardFiles();
            if (initialFiles is not null)
            {
                lastSignature = "files:" + string.Join("|", initialFiles.Select(path => path + ":" + SafeLength(path)));
            }
            else
            {
                lastSignature = PeekImageSignature() ?? ReadContent()?.Signature;
            }
        }
        catch
        {
            // 拿不到基线就等下一轮，最坏只是多发一次 offer。
        }
    }

    public void Start()
    {
        timer.Start();
    }

    /// The file paths currently on the clipboard, for a chunked transfer. Only regular files are
    /// supported; folders surface a skip status and return null. Size is deliberately not checked —
    /// transfers stream disk-to-disk.
    public List<string>? ReadFilePathsForManualSend()
    {
        try
        {
            if (!Clipboard.ContainsFileDropList())
            {
                return null;
            }

            var paths = Clipboard.GetFileDropList().Cast<string>().ToList();
            if (paths.Count == 0)
            {
                return null;
            }

            foreach (var path in paths)
            {
                if (!File.Exists(path))
                {
                    LocalSkipped?.Invoke(AppText.Text("status.folderUnsupported"));
                    return null;
                }
            }
            return paths;
        }
        catch (ExternalException)
        {
            clipboardBusy = true;
            return null;
        }
    }

    /// Names of the files currently on the clipboard, for menu display only. Mirrors
    /// ReadFilePathsForManualSend (null for folders or an empty clipboard) but never surfaces a
    /// skip status.
    public List<string>? PeekFileNamesForManualSend()
    {
        try
        {
            if (!Clipboard.ContainsFileDropList())
            {
                return null;
            }

            var paths = Clipboard.GetFileDropList().Cast<string>().ToList();
            if (paths.Count == 0 || paths.Any(path => !File.Exists(path)))
            {
                return null;
            }
            return paths.Select(path => Path.GetFileName(path)).ToList();
        }
        catch (ExternalException)
        {
            clipboardBusy = true;
            return null;
        }
    }

    /// Puts files a completed transfer already wrote to disk onto the clipboard as a file-drop list.
    public bool ApplyReceivedFilePaths(List<string> paths)
    {
        try
        {
            var fileDropList = new StringCollection();
            foreach (var path in paths)
            {
                fileDropList.Add(path);
            }
            if (fileDropList.Count == 0)
            {
                return false;
            }
            Clipboard.SetFileDropList(fileDropList);
            MarkClipboardAsOwn();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 程序化写入剪贴板（把收到的文件或图片回填）之后立刻刷新基线签名，
    /// 否则下一轮 Poll 会把它当成"用户刚复制了文件"，再对全网广播一次 offer —— 形成回声。
    /// </summary>
    private void MarkClipboardAsOwn()
    {
        try
        {
            var files = ReadClipboardFiles();
            if (files is not null)
            {
                lastSignature = "files:" + string.Join("|", files.Select(path => path + ":" + SafeLength(path)));
                lastSkippedKey = null;
                return;
            }
            var image = DumpClipboardImage();
            if (image is { } dumped)
            {
                lastSignature = dumped.Signature;
                lastSkippedKey = null;
                return;
            }
            var content = ReadContent();
            if (content is not null)
            {
                lastSignature = content.Signature;
                lastSkippedKey = null;
            }
        }
        catch
        {
            // 基线没刷新成功也不该让回填失败；最坏情况只是多发一次 offer。
        }
    }

    /// <summary>把收到的图片文件直接放回剪贴板。</summary>
    public bool ApplyReceivedImageFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var image = Image.FromStream(stream);
            Clipboard.SetImage((Image)image.Clone());
            MarkClipboardAsOwn();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 清空系统剪贴板并把基线归零。归零是必要的：如果只清空内容而留着旧签名，
    /// 之后再次复制同一段文字会被判定成"没变化"，网络那头就收不到。
    /// </summary>
    public bool ClearClipboard()
    {
        try
        {
            Clipboard.Clear();
            lastSignature = null;
            lastSkippedKey = null;
            return true;
        }
        catch
        {
            // 剪贴板被别的进程锁住时清不掉；面板记录照旧清，用户再点一次即可。
            return false;
        }
    }

    public bool ApplyContent(ClipboardContent content)
    {
        if (content.Signature == lastSignature)
        {
            return true;
        }

        try
        {
            switch (content.Kind)
            {
                case "image":
                    if (!ApplyImage(content.Image))
                    {
                        return false;
                    }
                    break;
                case "files":
                    if (!ApplyFiles(content.Files))
                    {
                        return false;
                    }
                    break;
                default:
                    Clipboard.SetText(content.Text);
                    break;
            }

            lastSignature = content.Signature;
            return true;
        }
        catch
        {
            // Clipboard can be locked, and remote binary payloads can be malformed.
            return false;
        }
    }

    private void Poll()
    {
        if (baselinePending)
        {
            baselinePending = false;
            CaptureBaseline();
            return;
        }

        // 这轮读得慢说明有人在抢剪贴板（远程桌面、另一个同步工具）。
        // 慢就退到 3 秒一次，连续三轮快再收回 1 秒——比每 450ms 硬撞要安全得多。
        var started = Environment.TickCount64;
        clipboardBusy = false;
        try
        {
            PollCore();
        }
        finally
        {
            var elapsed = Environment.TickCount64 - started;
            if (elapsed > 600 || clipboardBusy)
            {
                slowRounds = 3;
                timer.Interval = BackoffInterval;
            }
            else if (slowRounds > 0 && --slowRounds == 0)
            {
                timer.Interval = NormalInterval;
            }
        }
    }

    private void PollCore()
    {
        var files = ReadClipboardFiles();
        if (files is not null)
        {
            var fileSignature = "files:" + string.Join("|", files.Select(path => path + ":" + SafeLength(path)));
            if (fileSignature != lastSignature)
            {
                lastSignature = fileSignature;
                lastSkippedKey = null;
                LocalFilesChanged?.Invoke(files);
            }
            return;
        }

        var image = DumpClipboardImage();
        if (image is { } dumped)
        {
            if (dumped.Signature != lastSignature)
            {
                lastSignature = dumped.Signature;
                lastSkippedKey = null;
                LocalFilesChanged?.Invoke(new List<string> { dumped.Path });
            }
            return;
        }

        var content = ReadContent();
        if (content is null || content.Signature == lastSignature)
        {
            return;
        }

        lastSkippedKey = null;
        lastSignature = content.Signature;
        LocalContentChanged?.Invoke(content);
    }

    private static long SafeLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch
        {
            return -1;
        }
    }

    private List<string>? ReadClipboardFiles()
    {
        try
        {
            if (!Clipboard.ContainsFileDropList())
            {
                return null;
            }
            var paths = Clipboard.GetFileDropList().Cast<string>().ToList();
            return paths.Count > 0 && paths.All(File.Exists) ? paths : null;
        }
        catch (ExternalException)
        {
            clipboardBusy = true;
            return null;
        }
    }

    /// <summary>把剪贴板里的图片落成一个临时 PNG，供分块通道发送。</summary>
    /// <summary>只算签名、不落盘：启动基线用，避免每次启动都往临时目录丢一张 png。</summary>
    private string? PeekImageSignature()
    {
        try
        {
            if (!Clipboard.ContainsImage())
            {
                return null;
            }
            using var image = Clipboard.GetImage();
            if (image is null)
            {
                return null;
            }
            return "image:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ImageToPng(image)));
        }
        catch
        {
            return null;
        }
    }

    private (string Path, string Signature)? DumpClipboardImage()
    {
        try
        {
            if (!Clipboard.ContainsImage())
            {
                return null;
            }
            using var image = Clipboard.GetImage();
            if (image is null)
            {
                return null;
            }
            var bytes = ImageToPng(image);
            var signature = "image:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            var directory = Path.Combine(Path.GetTempPath(), "TierHatch", "outbox");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"clipboard-{DateTime.Now:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.png");
            File.WriteAllBytes(path, bytes);
            return (path, signature);
        }
        catch
        {
            return null;
        }
    }

    private static byte[] ImageToPng(Image image)
    {
        using var stream = new MemoryStream();
        image.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    private ClipboardContent? ReadContent()
    {
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                if (Clipboard.GetFileDropList().Count > 0)
                {
                    return null;
                }
            }

            if (Clipboard.ContainsImage())
            {
                return ReadImageContent();
            }

            return Clipboard.ContainsText()
                ? ClipboardContent.TextContent(Clipboard.GetText())
                : null;
        }
        catch (ExternalException)
        {
            clipboardBusy = true;
            return null;
        }
    }

    private ClipboardContent? ReadImageContent()
    {
        try
        {
            using var image = Clipboard.GetImage();
            if (image is null)
            {
                return null;
            }

            using var stream = new MemoryStream();
            image.Save(stream, ImageFormat.Png);
            var data = stream.ToArray();
            return ClipboardContent.ImageContent(new ClipboardImagePayload
            {
                MimeType = "image/png",
                FileName = "clipboard.png",
                DataBase64 = Convert.ToBase64String(data),
                Size = data.Length
            });
        }
        catch
        {
            return null;
        }
    }

    private static bool ApplyImage(ClipboardImagePayload? image)
    {
        if (image is null)
        {
            return false;
        }

        var data = Convert.FromBase64String(image.DataBase64);

        using var stream = new MemoryStream(data);
        using var decoded = Image.FromStream(stream);
        Clipboard.SetImage((Image)decoded.Clone());
        return true;
    }

    private bool ApplyFiles(IEnumerable<ClipboardFilePayload> files)
    {
        var directory = Path.Combine(ReceiveRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        var fileDropList = new StringCollection();
        var index = 1;
        foreach (var file in files)
        {
            var data = Convert.FromBase64String(file.DataBase64);

            var name = SafeFileName(file.Name, $"clipboard-file-{index}");
            var destination = Path.Combine(directory, name);
            File.WriteAllBytes(destination, data);
            fileDropList.Add(destination);
            index++;
        }

        if (fileDropList.Count == 0)
        {
            return false;
        }

        Clipboard.SetFileDropList(fileDropList);
        return true;
    }

    private static string SafeFileName(string? name, string fallback)
    {
        var fileName = Path.GetFileName(name ?? "");
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return fallback;
        }

        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            fileName = fileName.Replace(invalid, '_');
        }

        return string.IsNullOrWhiteSpace(fileName) ? fallback : fileName;
    }

    private void NotifySkipped(string reason, string key)
    {
        if (key == lastSkippedKey)
        {
            return;
        }

        lastSkippedKey = key;
        LocalSkipped?.Invoke(reason);
    }

    public void Dispose()
    {
        timer.Dispose();
    }
}

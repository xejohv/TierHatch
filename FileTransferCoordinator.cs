using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace TierHatch;

/// Runs chunked, targeted file transfers over the sync transport. The sender streams each file
/// off disk in fixed-size chunks with a small acknowledgement window (so a slow peer applies
/// backpressure instead of ballooning transport buffers), and the receiver streams chunks straight
/// to disk, verifying each file's SHA-256 before anything touches the clipboard. Neither side ever
/// holds more than a few chunks in memory, so there is no file-size limit.
internal sealed class FileTransferCoordinator : IDisposable
{
    public const int ChunkBytes = 1024 * 1024;
    private const int WindowChunks = 4;
    private const int MaxFilesPerTransfer = 5000;
    private static readonly TimeSpan InactivityTimeout = TimeSpan.FromSeconds(30);

    public event Action<FileTransferMessage>? MessageReady;
    /// Emits a "chunk" as its metadata (with DataBase64 null) plus the raw bytes, for the caller to
    /// ship as a binary BulkFrame. Chunks are 1 MiB and sent back to back, so keeping them off the
    /// base64+JSON envelope path is the whole point; every other file message stays on MessageReady.
    public event Action<FileTransferMessage, byte[]>? ChunkReady;
    public event Action<string>? StatusChanged;
    /// Fires when an incoming transfer completed and verified; carries the received files' paths.
    public event Action<List<string>, long>? FilesReceived;
    /// <summary>超过 10 MB 的传输不再自动接收：只发一条待接收信息，等用户点击。</summary>
    public event Action<PendingOffer>? OfferReceived;
    /// <summary>接收进度（transferId, 0-100），用于在面板那一行上画进度条。</summary>
    public event Action<string, int>? ReceiveProgress;
    /// <summary>接收完成（transferId, 文件路径, 总字节），用于把面板那一行标成已接收。</summary>
    public event Action<string, List<string>, long>? TransferCompleted;
    /// <summary>待接收的 offer 被发送端撤回（超时或被新的一次复制覆盖），面板要把那一行删掉。</summary>
    public event Action<string>? OfferWithdrawn;
    /// <summary>本机发出的传输结束（对方收完或被取消），面板要把"已发出"那一行收掉。</summary>
    public event Action<string>? OutgoingFinished;
    /// <summary>落地失败（磁盘满、校验不过、写盘被拒），悬浮条的灯要停下来并说明原因。</summary>
    public event Action<string>? SlotFailed;
    /// <summary>本机往外投送的进度（0-100），悬浮条用它画那条明暗进度。</summary>
    public event Action<int>? SendProgress;

    private readonly object sync = new();
    private string deviceId = "";
    private string receiveRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TierHatch", "Received");
    private OutgoingTransfer? outgoing;
    private bool autoAccept;
    private readonly Dictionary<string, IncomingTransfer> incoming = [];
    private readonly Dictionary<string, PendingOffer> pendingOffers = [];
    private static readonly TimeSpan OfferTimeout = TimeSpan.FromMinutes(30);

    internal sealed class PendingOffer
    {
        public required string TransferId { get; init; }
        public required string Origin { get; init; }
        public required List<FileTransferFileInfo> Files { get; init; }
        public long TotalBytes { get; init; }
        public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    }
    private System.Threading.Timer? watchdog;
    private bool disposed;

    private sealed class OutgoingTransfer
    {
        public string TransferId { get; } = Guid.NewGuid().ToString("N");
        public required string Target { get; init; }
        public required string TargetName { get; init; }
        public required List<(string Path, FileTransferFileInfo Info)> Files { get; init; }
        public long TotalBytes { get; set; }
        public bool Accepted { get; set; }
        public int FileIndex { get; set; }
        public long BytesSentOfCurrentFile { get; set; }
        public FileStream? Stream { get; set; }
        public IncrementalHash Hasher { get; set; } = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public int NextChunkIndex { get; set; }
        public int LastAckedChunkIndex { get; set; } = -1;
        // Cumulative transfer bytes after each sent chunk, indexed by chunk index, so an ack can
        // be translated into confirmed progress.
        public List<long> CumulativeBytesByChunk { get; } = [];
        public bool FinishedSending { get; set; }
        public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset LastActivity { get; set; } = DateTimeOffset.UtcNow;
        public int LastReportedPercent { get; set; } = -1;
    }

    private sealed class IncomingTransfer
    {
        public required string TransferId { get; init; }
        public required string Origin { get; init; }
        public required string Directory { get; init; }
        public required List<FileTransferFileInfo> Files { get; init; }
        public long TotalBytes { get; set; }
        public int FileIndex { get; set; }
        public long BytesWrittenOfCurrentFile { get; set; }
        public long TotalBytesWritten { get; set; }
        public FileStream? Stream { get; set; }
        public IncrementalHash Hasher { get; set; } = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public int ExpectedChunkIndex { get; set; }
        public List<string> WrittenPaths { get; } = [];
        public DateTimeOffset LastActivity { get; set; } = DateTimeOffset.UtcNow;
        public int LastReportedPercent { get; set; } = -1;
        public bool Paused { get; set; }
        public int LastChunkIndex { get; set; } = -1;
    }

    // MARK: Public entry points

    /// Must be called before any transfer so replies (accept/ack/done) carry this device's id as
    /// their origin — the receiver side speaks first the moment an offer arrives.
    /// <summary>投送模式：收到就收，不再等用户点接收；缓存只留最近一次，新的进来顶掉旧的。</summary>
    public bool AutoAccept
    {
        get { lock (sync) { return autoAccept; } }
        set { lock (sync) { autoAccept = value; } }
    }

    public void Configure(string deviceId)
    {
        lock (sync)
        {
            this.deviceId = deviceId;
        }
    }

    /// <summary>接收文件的落盘根目录，由配置里的"缓存/接收目录"决定。</summary>
    public void SetReceiveRoot(string root)
    {
        lock (sync)
        {
            receiveRoot = string.IsNullOrWhiteSpace(root) ? receiveRoot : root;
        }
    }

    /// Packages the given local files and offers them to target. One outgoing transfer runs at a
    /// time; starting a new one while another is active is refused so its progress reporting stays
    /// unambiguous.
    public string? SendFiles(List<string> paths, string target, string targetName)
    {
        lock (sync)
        {
            if (outgoing is { } busy)
            {
                if (busy.Accepted)
                {
                    StatusChanged?.Invoke(AppText.Text("status.fileTransferBusy"));
                    return null;
                }
                // 上一条 offer 还没被对方点接收：直接作废改发新的。
                // 否则连着复制几次文件，后面几次都被当成"忙"静默丢掉，对端永远看不到。
                Send("cancel", busy.TransferId, busy.Target, reason: "superseded");
                FinishOutgoing(busy, failure: null);
            }

            var files = new List<(string Path, FileTransferFileInfo Info)>();
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                if (files.Count >= MaxFilesPerTransfer)
                {
                    break;
                }
                var info = File.Exists(path) ? new FileInfo(path) : null;
                var isDir = info is null && Directory.Exists(path);
                if (info is null && !isDir)
                {
                    continue;
                }
                var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var rootName = SafeFileName(Path.GetFileName(trimmed), $"clipboard-file-{files.Count + 1}");
                if (!roots.Add(rootName))
                {
                    continue;
                }
                if (info is not null)
                {
                    files.Add((path, new FileTransferFileInfo
                    {
                        Name = rootName,
                        RelativePath = rootName,
                        Size = info.Length
                    }));
                    continue;
                }
                // 文件夹：先落一个目录项，保证空目录也能在对端出现，再递归收文件。
                files.Add((path, new FileTransferFileInfo
                {
                    Name = rootName,
                    RelativePath = rootName,
                    IsDirectory = true
                }));
                CollectFolder(path, rootName, files);
            }
            if (files.Count == 0)
            {
                StatusChanged?.Invoke(AppText.Text("status.copyFilesFirst"));
                return null;
            }
            if (files.Count >= MaxFilesPerTransfer)
            {
                // 不静默截断：超出上限时明确说一声，否则用户会以为整包都过去了。
                StatusChanged?.Invoke(AppText.Format("status.fileTooMany", MaxFilesPerTransfer));
            }

            var transfer = new OutgoingTransfer
            {
                Target = target,
                TargetName = targetName,
                Files = files,
                TotalBytes = files.Sum(f => f.Info.Size)
            };
            outgoing = transfer;
            StartWatchdogIfNeeded();
            Diag.Write($"offer queued target='{target}' files={files.Count} total={transfer.TotalBytes}");
            Send("offer", transfer.TransferId, target, files: files.Select(f => f.Info).ToList());
            StatusChanged?.Invoke(AppText.Text("status.fileTransferStarted"));
            return transfer.TransferId;
        }
    }

    public void Handle(FileTransferMessage message)
    {
        lock (sync)
        {
            if (disposed)
            {
                return;
            }
            switch (message.Kind)
            {
                case "offer":
                    HandleOffer(message);
                    break;
                case "accept":
                    HandleAccept(message);
                    break;
                case "chunk":
                    // Chunks now arrive as binary BulkFrames via HandleChunk(message, data); a
                    // "chunk" on the JSON path is a stale or hostile peer and is ignored.
                    break;
                case "ack":
                    HandleAck(message);
                    break;
                case "fileDone":
                    HandleFileDone(message);
                    break;
                case "done":
                    HandleDone(message);
                    break;
                case "cancel":
                    HandleCancel(message);
                    break;
            }
        }
    }

    /// Drops every transfer without notifying peers — used when the transport restarts or stops,
    /// at which point the peers are unreachable anyway and their own watchdogs will clean up.
    public void CancelAll()
    {
        lock (sync)
        {
            if (outgoing is { } transfer)
            {
                FinishOutgoing(transfer, failure: null);
            }
            foreach (var incomingTransfer in incoming.Values.ToList())
            {
                AbortIncoming(incomingTransfer, notifyPeer: false, failure: null);
            }
            StopWatchdogIfIdle();
        }
    }

    /// <summary>
    /// 用户点面板「清空」：撤销所有待接收的 offer、中止进行中的收发，并对端各发一条 cancel，
    /// 让对面的行跟着消失，而不是留一行幽灵等到 30 分钟超时。
    /// </summary>
    public void ClearAllTransfers()
    {
        lock (sync)
        {
            if (outgoing is { } transfer)
            {
                if (!transfer.Accepted)
                {
                    Send("cancel", transfer.TransferId, transfer.Target, reason: "cleared by user");
                }
                FinishOutgoing(transfer, failure: null);
            }
            foreach (var offer in pendingOffers.Values.ToList())
            {
                Send("cancel", offer.TransferId, offer.Origin, reason: "cleared by user");
            }
            pendingOffers.Clear();
            foreach (var incomingTransfer in incoming.Values.ToList())
            {
                AbortIncoming(incomingTransfer, notifyPeer: true, failure: null);
            }
            StopWatchdogIfIdle();
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            disposed = true;
        }
        CancelAll();
    }

    // MARK: Sender side

    private void HandleAccept(FileTransferMessage message)
    {
        if (outgoing is not { } transfer || transfer.TransferId != message.TransferId || transfer.Accepted)
        {
            return;
        }
        transfer.Accepted = true;
        transfer.LastActivity = DateTimeOffset.UtcNow;
        Pump(transfer);
    }

    private void HandleAck(FileTransferMessage message)
    {
        if (outgoing is not { } transfer
            || transfer.TransferId != message.TransferId
            || message.ChunkIndex is not { } chunkIndex
            || chunkIndex <= transfer.LastAckedChunkIndex
            || chunkIndex >= transfer.NextChunkIndex)
        {
            return;
        }
        transfer.LastAckedChunkIndex = chunkIndex;
        transfer.LastActivity = DateTimeOffset.UtcNow;
        ReportSendProgress(transfer);
        Pump(transfer);
    }

    private void HandleDone(FileTransferMessage message)
    {
        if (outgoing is not { } transfer || transfer.TransferId != message.TransferId)
        {
            return;
        }
        FinishOutgoing(transfer, failure: null);
        StatusChanged?.Invoke(AppText.Format("status.filesSent", transfer.TargetName));
    }

    /// Sends chunks until the acknowledgement window is full or every file has been read. Called
    /// again on each ack, so throughput self-paces to whatever the receiver confirms.
    private void Pump(OutgoingTransfer transfer)
    {
        if (!ReferenceEquals(outgoing, transfer) || !transfer.Accepted || transfer.FinishedSending)
        {
            return;
        }

        while (transfer.NextChunkIndex - transfer.LastAckedChunkIndex - 1 < WindowChunks)
        {
            if (transfer.FileIndex >= transfer.Files.Count)
            {
                transfer.FinishedSending = true;
                return;
            }

            var file = transfer.Files[transfer.FileIndex];
            if (file.Info.IsDirectory)
            {
                // 目录本身没有内容，只宣告这一条完成，接收端据此建出空目录。
                Send("fileDone", transfer.TransferId, transfer.Target, fileIndex: transfer.FileIndex, sha256: EmptyDigest);
                transfer.FileIndex++;
                continue;
            }
            try
            {
                if (transfer.Stream is null)
                {
                    transfer.Stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    transfer.Hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    transfer.BytesSentOfCurrentFile = 0;
                }

                var buffer = new byte[ChunkBytes];
                var read = transfer.Stream.Read(buffer, 0, buffer.Length);
                if (read == 0)
                {
                    // End of file: its byte count must match what the offer declared, otherwise
                    // the file changed on disk mid-transfer and the receiver's bookkeeping is off.
                    if (transfer.BytesSentOfCurrentFile != file.Info.Size)
                    {
                        throw new InvalidOperationException($"file changed while sending: {file.Info.Name}");
                    }
                    transfer.Stream.Dispose();
                    transfer.Stream = null;
                    var digest = Convert.ToHexString(transfer.Hasher.GetHashAndReset()).ToLowerInvariant();
                    Send("fileDone", transfer.TransferId, transfer.Target, fileIndex: transfer.FileIndex, sha256: digest);
                    transfer.FileIndex++;
                    continue;
                }

                if (transfer.BytesSentOfCurrentFile + read > file.Info.Size)
                {
                    throw new InvalidOperationException($"file changed while sending: {file.Info.Name}");
                }
                transfer.Hasher.AppendData(buffer, 0, read);
                transfer.BytesSentOfCurrentFile += read;
                var cumulative = (transfer.CumulativeBytesByChunk.Count > 0 ? transfer.CumulativeBytesByChunk[^1] : 0) + read;
                transfer.CumulativeBytesByChunk.Add(cumulative);
                var chunk = new byte[read];
                Array.Copy(buffer, 0, chunk, 0, read);
                ChunkReady?.Invoke(
                    new FileTransferMessage
                    {
                        Type = "file",
                        Origin = deviceId,
                        Target = transfer.Target,
                        Kind = "chunk",
                        TransferId = transfer.TransferId,
                        FileIndex = transfer.FileIndex,
                        ChunkIndex = transfer.NextChunkIndex,
                        SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
                    },
                    chunk);
                transfer.NextChunkIndex++;
            }
            catch (Exception ex)
            {
                Send("cancel", transfer.TransferId, transfer.Target, reason: ex.Message);
                FinishOutgoing(transfer, failure: ex.Message);
                return;
            }
        }
    }

    private void ReportSendProgress(OutgoingTransfer transfer)
    {
        if (transfer.TotalBytes <= 0 || transfer.LastAckedChunkIndex < 0)
        {
            return;
        }
        var ackedBytes = transfer.CumulativeBytesByChunk[transfer.LastAckedChunkIndex];
        var percent = (int)(ackedBytes * 100 / transfer.TotalBytes);
        if (percent == transfer.LastReportedPercent)
        {
            return;
        }
        transfer.LastReportedPercent = percent;
        SendProgress?.Invoke(percent);
        StatusChanged?.Invoke(AppText.Format("status.fileSendProgress", transfer.TargetName, percent));
    }

    private void FinishOutgoing(OutgoingTransfer transfer, string? failure)
    {
        if (!ReferenceEquals(outgoing, transfer))
        {
            return;
        }
        transfer.Stream?.Dispose();
        transfer.Stream = null;
        outgoing = null;
        if (failure is not null)
        {
            StatusChanged?.Invoke(AppText.Format("status.fileTransferFailed", failure));
        }
        OutgoingFinished?.Invoke(transfer.TransferId);
        StopWatchdogIfIdle();
    }

    // MARK: Receiver side

    private void HandleOffer(FileTransferMessage message)
    {
        if (incoming.ContainsKey(message.TransferId)
            || message.Files is not { Count: > 0 and <= MaxFilesPerTransfer } files
            || files.Any(f => f.Size < 0))
        {
            return;
        }

        Diag.Write($"offer pendant added transfer={message.TransferId}");
        // 图片与文件一律不自动落盘：先挂一条待接收，等用户点那行文字再传。
        var offer = new PendingOffer
        {
            TransferId = message.TransferId,
            Origin = message.Origin,
            Files = files,
            TotalBytes = files.Sum(f => f.Size)
        };
        pendingOffers[message.TransferId] = offer;
        StartWatchdogIfNeeded();
        if (autoAccept)
        {
            pendingOffers.Remove(offer.TransferId);
            SupersedeSlot(offer.TransferId);
            StartIncoming(offer.TransferId, offer.Origin, offer.Files, offer.TotalBytes);
            return;
        }
        OfferReceived?.Invoke(offer);
    }

    /// <summary>用户点"接收"后才真正开始收流。</summary>
    public void AcceptOffer(string transferId)
    {
        lock (sync)
        {
            if (!pendingOffers.Remove(transferId, out var offer))
            {
                return;
            }
            StartIncoming(offer.TransferId, offer.Origin, offer.Files, offer.TotalBytes);
        }
    }

    /// <summary>暂停下载：不再回 ack，发送端的窗口很快填满并停在原地。</summary>
    public void PauseIncoming(string transferId)
    {
        lock (sync)
        {
            if (incoming.TryGetValue(transferId, out var transfer))
            {
                transfer.Paused = true;
            }
        }
    }

    /// <summary>继续下载：补发一次 ack 把发送端叫醒。</summary>
    public void ResumeIncoming(string transferId)
    {
        lock (sync)
        {
            if (!incoming.TryGetValue(transferId, out var transfer) || !transfer.Paused)
            {
                return;
            }
            transfer.Paused = false;
            transfer.LastActivity = DateTimeOffset.UtcNow;
            if (transfer.LastChunkIndex >= 0)
            {
                Send("ack", transfer.TransferId, transfer.Origin, chunkIndex: transfer.LastChunkIndex);
            }
        }
    }

    /// <summary>取消下载：丢掉已写的半成品，并通知发送端停止。</summary>
    public void CancelIncoming(string transferId)
    {
        lock (sync)
        {
            if (incoming.Remove(transferId, out var transfer))
            {
                try
                {
                    transfer.Stream?.Dispose();
                }
                catch
                {
                    // 忽略：文件可能已被占用，删目录时一并失败。
                }
                transfer.Stream = null;
                try
                {
                    Directory.Delete(transfer.Directory, recursive: true);
                }
                catch
                {
                    // 忽略：残留目录由用户手动清理。
                }
                Send("cancel", transfer.TransferId, transfer.Origin, reason: "cancelled by user");
                StopWatchdogIfIdle();
            }
            pendingOffers.Remove(transferId);
        }
    }

    public void DeclineOffer(string transferId)
    {
        lock (sync)
        {
            if (pendingOffers.Remove(transferId, out var offer))
            {
                Send("cancel", offer.TransferId, offer.Origin, reason: "declined");
            }
            StopWatchdogIfIdle();
        }
    }

    private void StartIncoming(string transferId, string origin, List<FileTransferFileInfo> files, long totalBytes)
    {
        // 投送模式每次收一个独立子目录，顶掉旧任务时删的是它自己，不会误伤上一次的缓存。
        var directory = autoAccept
            ? Path.Combine(receiveRoot, transferId[..Math.Min(8, transferId.Length)])
            : receiveRoot;
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch
        {
            Send("cancel", transferId, origin, reason: "cannot create destination");
            return;
        }

        // 按相对路径逐段清洗：同一目录下的同名文件靠相对路径区分，不再被去重挤成一条。
        // 顶层目录若与磁盘上已有的重名，整体改名，保证这次投送不会盖掉上一次的东西。
        var rootRenames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sanitized = new List<FileTransferFileInfo>(files.Count);
        for (var index = 0; index < files.Count; index++)
        {
            var file = files[index];
            var relative = string.IsNullOrEmpty(file.RelativePath) ? file.Name : file.RelativePath;
            var segments = relative
                .Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
                .Select(segment => SafeSegment(segment, $"clipboard-file-{index + 1}"))
                .ToList();
            if (segments.Count == 0)
            {
                continue;
            }
            var root = segments[0];
            if (!rootRenames.TryGetValue(root, out var finalRoot))
            {
                finalRoot = root;
                var counter = 2;
                while (Directory.Exists(Path.Combine(directory, finalRoot))
                    || File.Exists(Path.Combine(directory, finalRoot)))
                {
                    var extension = Path.GetExtension(root);
                    var stem = Path.GetFileNameWithoutExtension(root);
                    finalRoot = $"{stem} ({counter++}){extension}";
                }
                rootRenames[root] = finalRoot;
            }
            segments[0] = finalRoot;
            sanitized.Add(new FileTransferFileInfo
            {
                Name = segments[^1],
                RelativePath = string.Join('/', segments),
                IsDirectory = file.IsDirectory,
                Size = file.Size
            });
        }

        var transfer = new IncomingTransfer
        {
            TransferId = transferId,
            Origin = origin,
            Directory = directory,
            Files = sanitized,
            TotalBytes = sanitized.Sum(f => f.Size)
        };
        incoming[transferId] = transfer;
        StartWatchdogIfNeeded();
        Send("accept", transfer.TransferId, transfer.Origin);
    }

    /// Receives a "chunk" decoded from a binary BulkFrame: the metadata message plus the raw bytes,
    /// which go straight to disk with no base64 decode.
    public void HandleChunk(FileTransferMessage message, byte[] data)
    {
        lock (sync)
        {
            if (disposed)
            {
                return;
            }
            HandleChunkLocked(message, data);
        }
    }

    private void HandleChunkLocked(FileTransferMessage message, byte[] data)
    {
        if (!incoming.TryGetValue(message.TransferId, out var transfer) || transfer.Origin != message.Origin)
        {
            return;
        }

        if (message.ChunkIndex != transfer.ExpectedChunkIndex
            || message.FileIndex != transfer.FileIndex
            || transfer.FileIndex >= transfer.Files.Count
            || data.Length == 0
            || data.Length > ChunkBytes
            || transfer.BytesWrittenOfCurrentFile + data.Length > transfer.Files[transfer.FileIndex].Size)
        {
            AbortIncoming(transfer, notifyPeer: true, failure: "protocol error");
            return;
        }

        try
        {
            transfer.Stream ??= OpenNextFile(transfer);
            transfer.Stream.Write(data, 0, data.Length);
        }
        catch (Exception ex)
        {
            AbortIncoming(transfer, notifyPeer: true, failure: ex.Message);
            return;
        }

        transfer.Hasher.AppendData(data);
        transfer.BytesWrittenOfCurrentFile += data.Length;
        transfer.TotalBytesWritten += data.Length;
        transfer.ExpectedChunkIndex++;
        transfer.LastChunkIndex = message.ChunkIndex ?? transfer.LastChunkIndex;
        transfer.LastActivity = DateTimeOffset.UtcNow;
        if (!transfer.Paused)
        {
            Send("ack", transfer.TransferId, transfer.Origin, chunkIndex: transfer.LastChunkIndex);
        }
        ReportReceiveProgress(transfer);
    }

    private void HandleFileDone(FileTransferMessage message)
    {
        if (!incoming.TryGetValue(message.TransferId, out var transfer) || transfer.Origin != message.Origin)
        {
            return;
        }
        if (message.FileIndex != transfer.FileIndex || transfer.FileIndex >= transfer.Files.Count)
        {
            AbortIncoming(transfer, notifyPeer: true, failure: "protocol error");
            return;
        }

        var file = transfer.Files[transfer.FileIndex];
        if (file.IsDirectory)
        {
            try
            {
                Directory.CreateDirectory(PathFor(transfer, transfer.FileIndex));
            }
            catch (Exception ex)
            {
                AbortIncoming(transfer, notifyPeer: true, failure: ex.Message);
                return;
            }
            if (message.Sha256 is { } directoryDigest
                && !directoryDigest.Equals(EmptyDigest, StringComparison.OrdinalIgnoreCase))
            {
                AbortIncoming(transfer, notifyPeer: true, failure: "checksum mismatch");
                return;
            }
            NoteWritten(transfer, PathFor(transfer, transfer.FileIndex));
            transfer.FileIndex++;
            transfer.BytesWrittenOfCurrentFile = 0;
            transfer.LastActivity = DateTimeOffset.UtcNow;
            if (transfer.FileIndex == transfer.Files.Count)
            {
                incoming.Remove(transfer.TransferId);
                StopWatchdogIfIdle();
                Send("done", transfer.TransferId, transfer.Origin);
                TransferCompleted?.Invoke(transfer.TransferId, transfer.WrittenPaths, transfer.TotalBytes);
                FilesReceived?.Invoke(transfer.WrittenPaths, transfer.TotalBytes);
            }
            return;
        }
        try
        {
            // A zero-byte file arrives as a bare fileDone with no preceding chunk; materialize it.
            transfer.Stream ??= OpenNextFile(transfer);
            transfer.Stream.Dispose();
            transfer.Stream = null;
        }
        catch (Exception ex)
        {
            AbortIncoming(transfer, notifyPeer: true, failure: ex.Message);
            return;
        }

        var digest = Convert.ToHexString(transfer.Hasher.GetHashAndReset()).ToLowerInvariant();
        if (transfer.BytesWrittenOfCurrentFile != file.Size
            || message.Sha256 is not { } expected
            || !digest.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            AbortIncoming(transfer, notifyPeer: true, failure: "checksum mismatch");
            return;
        }

        transfer.FileIndex++;
        transfer.BytesWrittenOfCurrentFile = 0;
        transfer.LastActivity = DateTimeOffset.UtcNow;

        if (transfer.FileIndex == transfer.Files.Count)
        {
            incoming.Remove(transfer.TransferId);
            StopWatchdogIfIdle();
            Send("done", transfer.TransferId, transfer.Origin);
            TransferCompleted?.Invoke(transfer.TransferId, transfer.WrittenPaths, transfer.TotalBytes);
            FilesReceived?.Invoke(transfer.WrittenPaths, transfer.TotalBytes);
        }
    }

    private void HandleCancel(FileTransferMessage message)
    {
        if (incoming.TryGetValue(message.TransferId, out var incomingTransfer) && incomingTransfer.Origin == message.Origin)
        {
            AbortIncoming(incomingTransfer, notifyPeer: false, failure: message.Reason ?? "cancelled by sender");
        }
        // 还没被点接收的 offer 被发送端撤回：面板上这一行必须消失，否则点它什么也不会发生。
        if (pendingOffers.Remove(message.TransferId))
        {
            OfferWithdrawn?.Invoke(message.TransferId);
        }
        if (outgoing is { } outgoingTransfer && outgoingTransfer.TransferId == message.TransferId)
        {
            FinishOutgoing(outgoingTransfer, failure: message.Reason ?? "cancelled by receiver");
        }
    }

    private static string PathFor(IncomingTransfer transfer, int index)
    {
        var item = transfer.Files[index];
        var relative = string.IsNullOrEmpty(item.RelativePath) ? item.Name : item.RelativePath;
        return LongPath(Path.Combine(transfer.Directory, relative.Replace('/', Path.DirectorySeparatorChar)));
    }

    private FileStream OpenNextFile(IncomingTransfer transfer)
    {
        var path = PathFor(transfer, transfer.FileIndex);
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        NoteWritten(transfer, path);
        return stream;
    }

    /// 剪贴板里该放的是顶层那一项（单个文件，或整个文件夹），不是里面的每一个文件。
    private void NoteWritten(IncomingTransfer transfer, string path)
    {
        var item = transfer.Files[transfer.FileIndex];
        var relative = string.IsNullOrEmpty(item.RelativePath) ? "" : item.RelativePath;
        var root = relative.Length == 0
            ? path
            : Path.Combine(transfer.Directory, relative.Split('/')[0]);
        if (!transfer.WrittenPaths.Contains(root, StringComparer.OrdinalIgnoreCase))
        {
            transfer.WrittenPaths.Add(root);
        }
    }

    private static string LongPath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path;
        }
        return path.Length > 240 && Path.IsPathFullyQualified(path) ? @"\\?\" + path : path;
    }

    /// 单槽位：新任务进来，把在途的旧任务连同缓存一起丢掉。删不掉的（正在被资源管理器复制）
    /// 就留着，Windows 自己会拒绝删除，下次进来再清。
    private void SupersedeSlot(string keepTransferId)
    {
        foreach (var existing in incoming.Values.ToList())
        {
            if (existing.TransferId != keepTransferId)
            {
                AbortIncoming(existing, notifyPeer: true, failure: "superseded");
            }
        }
        try
        {
            if (!Directory.Exists(receiveRoot))
            {
                return;
            }
            foreach (var entry in Directory.GetFileSystemEntries(receiveRoot))
            {
                try
                {
                    if (Directory.Exists(entry))
                    {
                        Directory.Delete(entry, recursive: true);
                    }
                    else
                    {
                        File.Delete(entry);
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private void ReportReceiveProgress(IncomingTransfer transfer)
    {
        if (transfer.TotalBytes <= 0)
        {
            return;
        }
        var percent = (int)(transfer.TotalBytesWritten * 100 / transfer.TotalBytes);
        if (percent == transfer.LastReportedPercent)
        {
            return;
        }
        transfer.LastReportedPercent = percent;
        ReceiveProgress?.Invoke(transfer.TransferId, percent);
        StatusChanged?.Invoke(AppText.Format("status.fileReceiveProgress", percent));
    }

    private void AbortIncoming(IncomingTransfer transfer, bool notifyPeer, string? failure)
    {
        if (!incoming.Remove(transfer.TransferId))
        {
            return;
        }
        transfer.Stream?.Dispose();
        transfer.Stream = null;
        try
        {
            Directory.Delete(transfer.Directory, recursive: true);
        }
        catch
        {
            // Best effort; a stray partial directory is harmless.
        }
        if (notifyPeer)
        {
            Send("cancel", transfer.TransferId, transfer.Origin, reason: failure);
        }
        if (failure is not null)
        {
            StatusChanged?.Invoke(AppText.Format("status.fileTransferFailed", failure));
            if (autoAccept && failure != "superseded")
            {
                SlotFailed?.Invoke(failure);
            }
        }
        StopWatchdogIfIdle();
    }

    // MARK: Watchdog

    /// Transfers ride the same silent-drop transport as everything else, so a vanished peer (or a
    /// peer that never understood the offer) must be detected by inactivity rather than an error.
    private void StartWatchdogIfNeeded()
    {
        watchdog ??= new System.Threading.Timer(_ => CheckTimeouts(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    private void StopWatchdogIfIdle()
    {
        if (outgoing is not null || incoming.Count > 0)
        {
            return;
        }
        watchdog?.Dispose();
        watchdog = null;
    }

    private void CheckTimeouts()
    {
        lock (sync)
        {
            var cutoff = DateTimeOffset.UtcNow - InactivityTimeout;
            foreach (var offerId in pendingOffers.Values
                         .Where(o => DateTimeOffset.UtcNow - o.CreatedAt > OfferTimeout)
                         .Select(o => o.TransferId).ToList())
            {
                pendingOffers.Remove(offerId);
                OfferWithdrawn?.Invoke(offerId);
            }
            if (outgoing is { } unaccepted && !unaccepted.Accepted
                && DateTimeOffset.UtcNow - unaccepted.CreatedAt > OfferTimeout)
            {
                Send("cancel", unaccepted.TransferId, unaccepted.Target, reason: "not accepted in 30 minutes");
                FinishOutgoing(unaccepted, failure: "not accepted in 30 minutes");
            }
            else if (outgoing is { Accepted: true } transfer && transfer.LastActivity < cutoff)
            {
                // 只对"已被接受、之后停滞"的传输做 30 秒判死。
                // 还没被点接收的 offer 由上面的 30 分钟规则负责，不能被这里的 30 秒误杀。
                Send("cancel", transfer.TransferId, transfer.Target, reason: "timed out");
                FinishOutgoing(transfer, failure: "timed out");
            }
            foreach (var incomingTransfer in incoming.Values.Where(t => t.LastActivity < cutoff).ToList())
            {
                AbortIncoming(incomingTransfer, notifyPeer: true, failure: "timed out");
            }
        }
    }

    // MARK: Helpers

    private void Send(
        string kind,
        string transferId,
        string target,
        List<FileTransferFileInfo>? files = null,
        int? fileIndex = null,
        int? chunkIndex = null,
        string? dataBase64 = null,
        string? sha256 = null,
        string? reason = null)
    {
        MessageReady?.Invoke(new FileTransferMessage
        {
            Type = "file",
            Origin = deviceId,
            Target = target,
            Kind = kind,
            TransferId = transferId,
            Files = files,
            FileIndex = fileIndex,
            ChunkIndex = chunkIndex,
            DataBase64 = dataBase64,
            Sha256 = sha256,
            Reason = reason,
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    /// 空内容的 SHA-256。目录条目本身没有字节，用它的摘要占位，接收端据此判定"这条不是文件"。
    private static readonly string EmptyDigest =
        Convert.ToHexString(SHA256.HashData(Array.Empty<byte>())).ToLowerInvariant();

    /// 递归展开一个文件夹：跳过 junction 与符号链接（否则可能顺着系统链接把整个用户目录拖进来），
    /// 保留相对路径，空目录单独记一条，保证过去之后目录结构是完整的。
    private static void CollectFolder(string root, string rootName, List<(string Path, FileTransferFileInfo Info)> files)
    {
        var pending = new Stack<(string Directory, string Relative)>();
        pending.Push((root, rootName));
        while (pending.Count > 0 && files.Count < MaxFilesPerTransfer)
        {
            var (directory, relative) = pending.Pop();
            string[] children;
            try
            {
                children = Directory.GetFileSystemEntries(directory);
            }
            catch
            {
                continue;
            }
            foreach (var child in children)
            {
                if (files.Count >= MaxFilesPerTransfer)
                {
                    return;
                }
                var childName = Path.GetFileName(child);
                var childRelative = relative + "/" + childName;
                try
                {
                    var attributes = File.GetAttributes(child);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        files.Add((child, new FileTransferFileInfo
                        {
                            Name = childName,
                            RelativePath = childRelative,
                            IsDirectory = true
                        }));
                        pending.Push((child, childRelative));
                        continue;
                    }
                    files.Add((child, new FileTransferFileInfo
                    {
                        Name = childName,
                        RelativePath = childRelative,
                        Size = new FileInfo(child).Length
                    }));
                }
                catch
                {
                    // 没权限或被占用：跳过这一个，不让整单失败。
                }
            }
        }
    }

    private static string SafeSegment(string? segment, string fallback)
    {
        var name = SafeFileName(segment, fallback);
        return name is "" or "." or ".." ? fallback : name;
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

        fileName = fileName.Trim();
        return string.IsNullOrWhiteSpace(fileName) || fileName is "." or ".." ? fallback : fileName;
    }
}

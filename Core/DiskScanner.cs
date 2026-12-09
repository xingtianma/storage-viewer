using System.Collections.Concurrent;

namespace StorageViewer.Core;

/// <summary>One folder in the scanned tree. Only names are stored, to keep memory low.</summary>
public sealed class DirNode
{
    public DirNode(string name, DirNode? parent) { Name = name; Parent = parent; }

    public string Name { get; }
    public DirNode? Parent { get; }
    public List<DirNode>? Children;
    /// <summary>Individual files; only recorded for the drive root (pagefile.sys etc.).</summary>
    public List<(string Name, long Bytes)>? Files;
    /// <summary>Size on disk of the files directly inside this folder.</summary>
    public long FileBytes;
    /// <summary>Size on disk of everything below this folder.</summary>
    public long TotalBytes;
    public int FileCount;
    public bool Denied;
    /// <summary>The game/app this folder belongs to (set by the analyzer).</summary>
    public InstalledItem? Owner;

    public DirNode? Child(string name)
    {
        if (Children == null) return null;
        foreach (var c in Children)
            if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) return c;
        return null;
    }
}

public sealed class ScanProgress
{
    public long Files;
    public long Folders;
    public long Bytes;
    public volatile string? Current;
}

/// <summary>
/// Walks an entire drive in parallel using GetFileInformationByHandleEx(FileIdBothDirectoryInfo),
/// which returns each file's real allocation size (so compressed, sparse and cloud-only OneDrive
/// files are counted the way Windows counts "used space") plus its file ID, which lets us count
/// hard-linked files (common inside C:\Windows\WinSxS) only once.
/// </summary>
public sealed unsafe class DiskScanner
{
    private readonly ConcurrentStack<(DirNode Node, string Path)> _work = new();
    private readonly HashSet<long>[]? _seen;
    private readonly ScanProgress _progress;
    private int _pending;
    private int _denied;

    private DiskScanner(bool dedupeHardLinks, ScanProgress progress)
    {
        _progress = progress;
        if (dedupeHardLinks)
        {
            _seen = new HashSet<long>[64];
            for (int i = 0; i < _seen.Length; i++) _seen[i] = new HashSet<long>();
        }
    }

    public static DirNode Scan(string driveRoot, bool dedupeHardLinks, ScanProgress progress,
        CancellationToken ct, out int deniedFolders)
    {
        var scanner = new DiskScanner(dedupeHardLinks, progress);
        var root = new DirNode(driveRoot, null) { Files = new() };
        scanner._pending = 1;
        scanner._work.Push((root, driveRoot));

        Exception? failure = null;
        int threadCount = Math.Clamp(Environment.ProcessorCount, 4, 16);
        var threads = new Thread[threadCount];
        for (int i = 0; i < threadCount; i++)
        {
            threads[i] = new Thread(() =>
            {
                var buffer = new byte[64 * 1024];
                var spin = new SpinWait();
                while (Volatile.Read(ref scanner._pending) > 0 && !ct.IsCancellationRequested)
                {
                    if (scanner._work.TryPop(out var item))
                    {
                        try { scanner.ScanFolder(item.Node, item.Path, buffer); }
                        catch (Exception ex) { failure ??= ex; }
                        finally { Interlocked.Decrement(ref scanner._pending); }
                        spin.Reset();
                    }
                    else spin.SpinOnce();
                }
            }) { IsBackground = true, Name = $"scan-{i}" };
            threads[i].Start();
        }
        foreach (var t in threads) t.Join();

        ct.ThrowIfCancellationRequested();
        if (failure != null) throw new InvalidOperationException("Scan failed: " + failure.Message, failure);

        ComputeTotals(root);
        deniedFolders = scanner._denied;
        return root;
    }

    private void ScanFolder(DirNode node, string path, byte[] buffer)
    {
        using var handle = Native.CreateFileW(@"\\?\" + path, Native.FILE_LIST_DIRECTORY | Native.SYNCHRONIZE,
            Native.FILE_SHARE_ALL, IntPtr.Zero, Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            node.Denied = true;
            Interlocked.Increment(ref _denied);
            return;
        }

        string prefix = path.EndsWith('\\') ? path : path + "\\";
        List<DirNode>? children = null;
        List<(DirNode, string)>? subWork = null;
        long bytes = 0;
        int files = 0;

        fixed (byte* buf = buffer)
        {
            while (Native.GetFileInformationByHandleEx(handle, Native.FileIdBothDirectoryInfo, buf, (uint)buffer.Length))
            {
                int offset = 0;
                while (true)
                {
                    // FILE_ID_BOTH_DIR_INFO layout (x64)
                    byte* e = buf + offset;
                    uint next = *(uint*)e;
                    long allocation = *(long*)(e + 48);
                    uint attributes = *(uint*)(e + 56);
                    int nameChars = (int)(*(uint*)(e + 60) / 2);
                    uint reparseTag = *(uint*)(e + 64); // EaSize holds the reparse tag for reparse points
                    long fileId = *(long*)(e + 96);
                    char* name = (char*)(e + 104);

                    if ((attributes & Native.FILE_ATTRIBUTE_DIRECTORY) != 0)
                    {
                        bool isDot = name[0] == '.' && (nameChars == 1 || (nameChars == 2 && name[1] == '.'));
                        // Don't follow junctions/symlinks (they point at space counted elsewhere),
                        // but DO enter OneDrive/cloud folders, which are also reparse points.
                        bool isLink = (attributes & Native.FILE_ATTRIBUTE_REPARSE_POINT) != 0 &&
                                      (reparseTag == Native.IO_REPARSE_TAG_MOUNT_POINT || reparseTag == Native.IO_REPARSE_TAG_SYMLINK);
                        if (!isDot && !isLink)
                        {
                            var childName = new string(name, 0, nameChars);
                            var child = new DirNode(childName, node);
                            (children ??= new()).Add(child);
                            (subWork ??= new()).Add((child, prefix + childName));
                        }
                    }
                    else
                    {
                        files++;
                        if (allocation > 0 && FirstTimeSeen(fileId))
                        {
                            bytes += allocation;
                            node.Files?.Add((new string(name, 0, nameChars), allocation));
                        }
                    }

                    if (next == 0) break;
                    offset += (int)next;
                }
            }
        }

        node.Children = children;
        node.FileBytes = bytes;
        node.FileCount = files;

        Interlocked.Add(ref _progress.Files, files);
        Interlocked.Add(ref _progress.Bytes, bytes);
        Interlocked.Increment(ref _progress.Folders);
        _progress.Current = path;

        if (subWork != null)
        {
            // Count the new work *before* publishing it, so the pending counter can never hit 0 early.
            Interlocked.Add(ref _pending, subWork.Count);
            _work.PushRange(subWork.ToArray());
        }
    }

    private bool FirstTimeSeen(long fileId)
    {
        if (_seen == null) return true;
        var shard = _seen[(int)((ulong)(fileId ^ (fileId >> 29)) % 64)];
        lock (shard) return shard.Add(fileId);
    }

    private static void ComputeTotals(DirNode root)
    {
        var stack = new Stack<(DirNode Node, bool Done)>();
        stack.Push((root, false));
        while (stack.Count > 0)
        {
            var (n, done) = stack.Pop();
            if (done)
            {
                long total = n.FileBytes;
                if (n.Children != null) foreach (var c in n.Children) total += c.TotalBytes;
                n.TotalBytes = total;
                continue;
            }
            stack.Push((n, true));
            if (n.Children != null) foreach (var c in n.Children) stack.Push((c, false));
        }
    }
}

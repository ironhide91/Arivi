using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Arivi.MetaInfo;
using Arivi.Storage;
using Arivi.Tests.Support;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Arivi.Tests.Storage;

public class HandleCacheTests
{
    // ---------------------------------------------------------------- the cache itself

    private sealed class Files : IDisposable
    {
        private readonly TempDirectory _directory = new();

        public string PathOf(int index)
        {
            string path = Path.Combine(_directory.Path, $"file{index}.bin");
            if (!File.Exists(path))
                File.WriteAllBytes(path, new byte[16]);
            return path;
        }

        public SafeFileHandle Open(int index) => File.OpenHandle(PathOf(index), FileMode.Open, FileAccess.ReadWrite);

        public void Dispose() => _directory.Dispose();
    }

    [Fact]
    public void KeepsAtMostTheCapacityOpenAndClosesTheLeastRecentlyUsed()
    {
        using var files = new Files();
        using var cache = new FileHandleCache(2, files.Open);

        SafeFileHandle first;
        using (FileHandleCache.Lease lease = cache.Acquire(0))
            first = lease.Handle;
        using (cache.Acquire(1)) { }
        using (cache.Acquire(0)) { }            // 0 is now more recent than 1
        using (cache.Acquire(2)) { }            // over capacity: 1 is the least recently used and goes

        Assert.Equal(2, cache.OpenCount);
        Assert.False(first.IsClosed);           // 0 survived
        using (FileHandleCache.Lease again = cache.Acquire(0))
            Assert.Same(first, again.Handle);   // reused, not reopened
    }

    [Fact]
    public void NeverClosesAHandleThatIsInUse()
    {
        using var files = new Files();
        using var cache = new FileHandleCache(1, files.Open);

        FileHandleCache.Lease held = cache.Acquire(0);
        SafeFileHandle handle = held.Handle;

        using (cache.Acquire(1)) { }
        using (cache.Acquire(2)) { }            // far over capacity, but 0 is borrowed

        Assert.False(handle.IsClosed);
        held.Dispose();
        Assert.True(handle.IsClosed || cache.OpenCount <= 1);   // closed on release if it had been evicted, or kept as the single entry
        cache.CloseIdle();
        Assert.Equal(0, cache.OpenCount);
        Assert.True(handle.IsClosed);
    }

    [Fact]
    public void RemembersFilesClosedWithUnflushedWritesSoTheyCanBeFlushedLater()
    {
        using var files = new Files();
        using var cache = new FileHandleCache(1, files.Open);

        using (FileHandleCache.Lease lease = cache.Acquire(0))
            lease.MarkDirty();
        using (cache.Acquire(1)) { }            // evicts file 0 while it still has unflushed writes

        (var open, int[] closed) = cache.TakeUnflushed();

        Assert.Empty(open);                     // file 1 was only read
        Assert.Equal(new[] { 0 }, closed);

        (var openAgain, int[] closedAgain) = cache.TakeUnflushed();
        Assert.Empty(openAgain);
        Assert.Empty(closedAgain);              // taken means taken
    }

    [Fact]
    public void FlushWorkThatFailsCanBePutBack()
    {
        using var files = new Files();
        using var cache = new FileHandleCache(4, files.Open);

        using (FileHandleCache.Lease lease = cache.Acquire(0))
            lease.MarkDirty();

        (var open, int[] closed) = cache.TakeUnflushed();
        Assert.Single(open);

        cache.Requeue(open, [7]);
        foreach (FileHandleCache.Lease lease in open)
            lease.Dispose();

        (var retry, int[] retryClosed) = cache.TakeUnflushed();
        Assert.Single(retry);                   // still dirty
        Assert.Equal(new[] { 7 }, retryClosed);
        foreach (FileHandleCache.Lease lease in retry)
            lease.Dispose();
    }

    [Fact]
    public void RefusesAcquiresAfterDisposeAndClosesEverything()
    {
        using var files = new Files();
        var cache = new FileHandleCache(4, files.Open);
        SafeFileHandle handle;
        using (FileHandleCache.Lease lease = cache.Acquire(0))
            handle = lease.Handle;

        cache.Dispose();

        Assert.True(handle.IsClosed);
        Assert.Throws<ObjectDisposedException>(() => cache.Acquire(0));
    }

    // ---------------------------------------------------------------- a store with many files

    private const int FileCount = 40;
    private const int FileSize = 1000;
    private static readonly byte[] Content = TestTorrents.Content(FileCount * FileSize);

    private static Torrent ManyFilesTorrent() => TestTorrents.Multi(
        Enumerable.Range(0, FileCount).Select(i => Content[(i * FileSize)..((i + 1) * FileSize)]).ToArray(),
        Enumerable.Range(0, FileCount).Select(i => new[] { $"f{i:D2}.bin" }).ToArray(),
        pieceLength: 4096);

    [Fact]
    public async Task HoldsOnlyAFewFilesOpenHoweverManyTheTorrentHas()
    {
        using var temp = new TempDirectory();
        Torrent torrent = ManyFilesTorrent();

        Assert.True(DiskPieceStore.TryOpen(torrent, temp.Path, out DiskPieceStore store, maxOpenFiles: 4).Success);
        using (store)
        {
            Assert.Equal(0, store.OpenFileCount);                    // files are created up front, but nothing is held open

            for (int offset = 0; offset < Content.Length; offset += 3000)
            {
                int length = Math.Min(3000, Content.Length - offset);       // crosses file boundaries
                Assert.True((await store.WriteAsync(offset, Content.AsMemory(offset, length))).Success);
                Assert.InRange(store.OpenFileCount, 0, 4);
            }

            byte[] back = new byte[Content.Length];
            Assert.True((await store.ReadAsync(0, back)).Success);
            Assert.Equal(Content, back);
            Assert.InRange(store.OpenFileCount, 0, 4);
        }

        Assert.Equal(Content[^FileSize..], await File.ReadAllBytesAsync(Path.Combine(temp.Path, "bundle", "f39.bin")));
    }

    [Fact]
    public async Task ConcurrentReadersAndWritersNeverSeeAClosedHandle()
    {
        using var temp = new TempDirectory();
        Torrent torrent = ManyFilesTorrent();
        Assert.True(DiskPieceStore.TryOpen(torrent, temp.Path, out DiskPieceStore store, maxOpenFiles: 3).Success);

        using (store)
        {
            Assert.True((await store.WriteAsync(0, Content)).Success);

            // Many tasks hammering random ranges over a cache far smaller than the file count: eviction constantly races use.
            Task<int>[] workers = Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
            {
                var random = new Random(worker);
                int failures = 0;

                for (int i = 0; i < 300; i++)
                {
                    int length = random.Next(1, 5000);
                    int offset = random.Next(0, Content.Length - length);

                    if (random.Next(3) == 0)
                    {
                        // Writing the true content keeps every concurrent read well defined.
                        if (!(await store.WriteAsync(offset, Content.AsMemory(offset, length))).Success)
                            failures++;
                    }
                    else
                    {
                        byte[] back = new byte[length];
                        if (!(await store.ReadAsync(offset, back)).Success || !back.AsSpan().SequenceEqual(Content.AsSpan(offset, length)))
                            failures++;
                    }
                }

                return failures;
            })).ToArray();

            Assert.Equal(0, (await Task.WhenAll(workers)).Sum());
        }
    }

    [Fact]
    public async Task FlushSucceedsAndClosesIdleHandlesIncludingForFilesTheCacheAlreadyClosed()
    {
        using var temp = new TempDirectory();
        Torrent torrent = ManyFilesTorrent();
        Assert.True(DiskPieceStore.TryOpen(torrent, temp.Path, out DiskPieceStore store, maxOpenFiles: 2).Success);

        using (store)
        {
            Assert.True((await store.WriteAsync(0, Content)).Success);     // touches 40 files through a cache of 2

            Assert.True((await store.FlushAsync()).Success);
            Assert.Equal(0, store.OpenFileCount);
            Assert.True((await store.FlushAsync()).Success);               // nothing left to do
        }
    }

    // ---------------------------------------------------------------- fingerprint

    [Fact]
    public void FingerprintChangesWhenAFileChangesAndRecoversWhenItIsRestored()
    {
        using var temp = new TempDirectory();
        Torrent torrent = ManyFilesTorrent();
        Assert.True(DiskPieceStore.TryOpen(torrent, temp.Path, out DiskPieceStore store, maxOpenFiles: 4).Success);

        using (store)
        {
            string before = store.Fingerprint();
            Assert.NotNull(before);
            Assert.Equal(before, store.Fingerprint());                     // stable while nothing changes

            string path = Path.Combine(temp.Path, "bundle", "f07.bin");
            DateTime original = File.GetLastWriteTimeUtc(path);

            File.SetLastWriteTimeUtc(path, original.AddHours(1));
            Assert.NotEqual(before, store.Fingerprint());

            File.SetLastWriteTimeUtc(path, original);
            Assert.Equal(before, store.Fingerprint());
        }
    }

    [Fact]
    public void FingerprintIsNullWhenAFileHasGone()
    {
        using var temp = new TempDirectory();
        Assert.True(DiskPieceStore.TryOpen(ManyFilesTorrent(), temp.Path, out DiskPieceStore store).Success);

        using (store)
        {
            File.Delete(Path.Combine(temp.Path, "bundle", "f00.bin"));

            Assert.Null(store.Fingerprint());
        }
    }
}

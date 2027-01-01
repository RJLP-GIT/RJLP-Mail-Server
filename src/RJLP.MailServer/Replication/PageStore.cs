using System.Buffers.Binary;
using System.Security.Cryptography;

namespace RJLP.MailServer.Replication;

/// <summary>
/// The standby's copy of one database. Changed pages are first collected in a journal beside the file, and only
/// when the whole set has arrived are they written into it. If the power or the connection goes part way, the file
/// is either as it was before or, once the journal is replayed, as it should be: never something in between.
/// The database is never opened with SQLite here.
/// </summary>
internal sealed class PageStore(string file) : IDisposable
{
    private readonly string _journal = file + ".changes", _ready = file + ".changes-ready";
    private FileStream? _writing;
    private IncrementalHash? _hash;
    private int _pageSize;

    /// <summary>The hash of every page, for the main server to compare with its own.</summary>
    public byte[] Hashes(int pageSize)
    {
        Recover();
        if (!File.Exists(file)) return [];
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        var result = new MemoryStream();
        var page = new byte[pageSize];
        while (stream.ReadAtLeast(page, page.Length, throwOnEndOfStream: false) == page.Length)
            result.Write(SHA256.HashData(page).AsSpan(0, Wire.PageHash));
        return result.ToArray();
    }

    /// <summary>Notes a changed page; numbers start at 1.</summary>
    public void Add(uint number, ReadOnlySpan<byte> page)
    {
        if (_writing is null)
        {
            Discard();
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            _writing = new FileStream(_journal, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
            _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            _pageSize = page.Length;
        }
        if (number == 0 || page.Length != _pageSize) throw new IOException("A page does not fit the database.");
        Span<byte> head = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(head, number);
        Write(head);
        Write(page);
    }

    private void Write(ReadOnlySpan<byte> data)
    {
        _writing!.Write(data);
        _hash!.AppendData(data);
    }

    /// <summary>The set is complete: writes it into the database, which is then this many pages long.</summary>
    public void Apply(int pageSize, uint pages)
    {
        if (_writing is null && File.Exists(file) && new FileInfo(file).Length == (long)pages * pageSize) return;
        if (_writing is null)
        {
            // Only the length changed.
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            _writing = new FileStream(_journal, FileMode.Create, FileAccess.Write, FileShare.None);
            _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            _pageSize = pageSize;
        }
        Span<byte> tail = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(tail, 0); // no page 0: this is the end
        BinaryPrimitives.WriteInt32BigEndian(tail[4..], _pageSize);
        BinaryPrimitives.WriteUInt32BigEndian(tail[8..], pages);
        Write(tail);
        _writing!.Write(_hash!.GetHashAndReset());
        _writing.Flush(flushToDisk: true);
        _writing.Dispose();
        _writing = null;
        _hash.Dispose();
        _hash = null;
        File.Move(_journal, _ready, overwrite: true);
        Recover();
    }

    /// <summary>Finishes a change that was complete but not yet written in, such as after a power cut.</summary>
    public void Recover()
    {
        if (!File.Exists(_ready)) return;
        using (var journal = new FileStream(_ready, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
        {
            if (journal.Length < 44) throw new IOException($"{_ready} is damaged.");
            using (var check = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var block = new byte[1 << 20];
                for (var left = journal.Length - 32; left > 0;)
                {
                    var read = journal.Read(block, 0, (int)Math.Min(block.Length, left));
                    if (read == 0) break;
                    check.AppendData(block, 0, read);
                    left -= read;
                }
                var stored = new byte[32];
                journal.ReadExactly(stored);
                if (!stored.AsSpan().SequenceEqual(check.GetHashAndReset())) throw new IOException($"{_ready} is damaged.");
            }
            Span<byte> tail = stackalloc byte[8];
            journal.Position = journal.Length - 40;
            journal.ReadExactly(tail);
            var pageSize = BinaryPrimitives.ReadInt32BigEndian(tail);
            var pages = BinaryPrimitives.ReadUInt32BigEndian(tail[4..]);

            // Left behind by a database opened here earlier; they would be applied over the copy.
            File.Delete(file + "-wal");
            File.Delete(file + "-shm");
            using var target = new FileStream(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            journal.Position = 0;
            Span<byte> head = stackalloc byte[4];
            var page = new byte[pageSize];
            while (journal.Position < journal.Length - 44)
            {
                journal.ReadExactly(head);
                var number = BinaryPrimitives.ReadUInt32BigEndian(head);
                journal.ReadExactly(page);
                if (number > pages) continue;
                target.Position = (long)(number - 1) * pageSize;
                target.Write(page);
            }
            target.SetLength((long)pages * pageSize);
            target.Flush(flushToDisk: true);
        }
        File.Delete(_ready);
    }

    /// <summary>Drops a set that never arrived in full.</summary>
    public void Discard()
    {
        _writing?.Dispose();
        _writing = null;
        _hash?.Dispose();
        _hash = null;
        File.Delete(_journal);
    }

    public void Dispose() => Discard();
}

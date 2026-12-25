using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;

namespace PcSwitch.Core.Engine;

/// <summary>
/// Côté ancien PC : répond aux demandes du nouveau en lisant les fichiers. Ne garde aucun état durable :
/// après une coupure, le nouveau PC redemande simplement ce qui lui manque.
/// </summary>
public sealed class SourceLaneServer(SourceManifest manifest, TransferOptions options) : IDisposable
{
    private readonly BlockPool _pool = new(options.BlockSize);
    private readonly HashStateCache _hashStates = new();
    private readonly ReaderPool _readers = new(options.SmallReaders);

    /// <summary>Appelé après chaque bloc lu (chemin, position). Réservé aux tests.</summary>
    internal Action<string, long>? BlockRead { get; set; }

    /// <summary>Sert un flux jusqu'à sa fermeture. Bloquant ; un appel par flux, chacun sur son fil d'exécution.</summary>
    public void Run(Stream stream, CancellationToken ct = default)
    {
        using var lane = new Lane(this, stream, ct);
        lane.Run();
    }

    public void Dispose() => _readers.Dispose();

    private sealed class OutBuffer(byte[] data)
    {
        public readonly byte[] Data = data;
        public int Length;
    }

    private sealed class Lane : IDisposable
    {
        private const int BuffersPerLane = 4;
        private const int MaxAheadFiles = 96;
        private const long MaxAheadBytes = 12L * 1024 * 1024;

        private readonly SourceLaneServer _owner;
        private readonly Stream _stream;
        private readonly CancellationTokenSource _stop;
        private readonly BlockingCollection<FileRequest> _requests = new(new ConcurrentQueue<FileRequest>());
        private readonly BlockingCollection<OutBuffer> _free = new(new ConcurrentQueue<OutBuffer>());
        private readonly BlockingCollection<OutBuffer> _ready = new(new ConcurrentQueue<OutBuffer>());
        private readonly List<byte[]> _rented = [];
        private readonly int _blockSize;
        private OutBuffer? _current;
        private volatile bool _busy, _sending;
        private Exception? _failure;

        public Lane(SourceLaneServer owner, Stream stream, CancellationToken ct)
        {
            _owner = owner;
            _stream = stream;
            _blockSize = owner._pool.BufferSize - BlockPool.Margin;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            for (int i = 0; i < BuffersPerLane; i++)
            {
                byte[] data = owner._pool.Rent();
                _rented.Add(data);
                _free.Add(new OutBuffer(data));
            }
        }

        public void Run()
        {
            var receiver = StartThread(ReceiveRequests, "PC Switch - demandes");
            var sender = StartThread(SendBuffers, "PC Switch - envoi");
            using var abort = _stop.Token.Register(_stream.Dispose);
            try
            {
                ServeRequests();
                Submit();
                _ready.CompleteAdding();
                sender.Join();
            }
            catch (OperationCanceledException)
            {
                // Flux coupé : le nouveau PC redemandera ce qui manque.
            }
            finally
            {
                _stop.Cancel();
                _stream.Dispose();
                receiver.Join();
                sender.Join();
            }
            if (_failure is not null) throw new IOException("Flux interrompu : " + _failure.Message, _failure);
        }

        /// <summary>
        /// Traite les demandes dans l'ordre. Les petits fichiers à venir sont déjà en cours de lecture sur plusieurs
        /// fils : l'antivirus inspecte chaque fichier à l'ouverture, et ces inspections se font ainsi en parallèle.
        /// </summary>
        private void ServeRequests()
        {
            var ahead = new Queue<(FileRequest Request, SmallRead? Read)>();
            long aheadBytes = 0;
            try
            {
                while (true)
                {
                    while (ahead.Count < MaxAheadFiles && aheadBytes < MaxAheadBytes && _requests.TryTake(out var next))
                    {
                        _busy = true;
                        var read = StartReading(next);
                        aheadBytes += read?.ExpectedSize ?? 0;
                        ahead.Enqueue((next, read));
                    }
                    if (ahead.Count == 0)
                    {
                        Submit();
                        _busy = false;
                        if (!_requests.TryTake(out var first, Timeout.Infinite, _stop.Token)) return; // Plus aucune demande.
                        _busy = true;
                        var firstRead = StartReading(first);
                        aheadBytes += firstRead?.ExpectedSize ?? 0;
                        ahead.Enqueue((first, firstRead));
                    }

                    var (request, small) = ahead.Dequeue();
                    if (small is null)
                    {
                        Serve(request);
                    }
                    else
                    {
                        aheadBytes -= small.ExpectedSize;
                        small.Wait(_stop.Token);
                        Emit(request, small);
                    }
                    // Rien en attente d'envoi : ne pas faire patienter l'autre PC pour remplir le tampon.
                    if (_current is { Length: >= 32 * 1024 } && _ready.Count == 0 && !_sending) Submit();
                }
            }
            finally
            {
                foreach (var (_, read) in ahead) read?.Abandon();
            }
        }

        private SmallRead? StartReading(in FileRequest request)
        {
            if (request.HashOnly || request.Offset > 0) return null;
            if (_owner.Manifest.FindSelected(request.FileId) is not var (file, root) || file.Size > _blockSize) return null;
            var read = new SmallRead(_owner, LongPath.Combine(root.BasePath, file.Path), root.BasePath, file.Size, _blockSize);
            _owner._readers.Add(read);
            return read;
        }

        /// <summary>Place dans le tampon d'envoi un petit fichier déjà lu.</summary>
        private void Emit(in FileRequest request, SmallRead read)
        {
            try
            {
                switch (read.Result)
                {
                    case SmallReadResult.Refused:
                        PutError(request.FileId, read.Reason, read.Code);
                        break;
                    case SmallReadResult.TooLarge:
                        // Il a grossi depuis l'analyse.
                        Serve(request);
                        break;
                    case SmallReadResult.Loaded:
                    {
                        int size = (int)read.Stamp.Size;
                        Room(1 + FileHeader.EncodedSize + 5 + size + 38);
                        PutHeader(request.FileId, read.Stamp, 0);
                        if (size > 0)
                        {
                            var buffer = _current!;
                            buffer.Data[buffer.Length] = (byte)LaneOp.Data;
                            BinaryPrimitives.WriteInt32LittleEndian(buffer.Data.AsSpan(buffer.Length + 1), size);
                            read.Data.AsSpan(0, size).CopyTo(buffer.Data.AsSpan(buffer.Length + 5));
                            buffer.Length += 5 + size;
                        }
                        PutEnd(EndStatus.Ok, 0, read.Sha256);
                        break;
                    }
                    default:
                        PutHeader(request.FileId, read.Stamp, 0);
                        PutEnd(read.Result == SmallReadResult.Changed ? EndStatus.Changed : EndStatus.ReadFailed, read.Code, []);
                        break;
                }
            }
            finally
            {
                read.Abandon();
            }
        }

        private static Thread StartThread(ThreadStart work, string name)
        {
            var thread = new Thread(work) { IsBackground = true, Name = name };
            thread.Start();
            return thread;
        }

        private void Break(Exception error)
        {
            if (_stop.IsCancellationRequested) return;
            Interlocked.CompareExchange(ref _failure, error, null);
            _stop.Cancel();
        }

        // ---- Réception des demandes ----

        private void ReceiveRequests()
        {
            try
            {
                var reader = new WireReader(_stream);
                Span<byte> raw = stackalloc byte[FileRequest.EncodedSize];
                while (reader.TryReadOp(out var op))
                {
                    if (op == LaneOp.Goodbye)
                    {
                        _requests.CompleteAdding();
                        return;
                    }
                    if (op != LaneOp.Request) throw new ProtocolException("demande inconnue");
                    reader.ReadExactly(raw[..2]);
                    int count = BinaryPrimitives.ReadUInt16LittleEndian(raw);
                    for (int i = 0; i < count; i++)
                    {
                        reader.ReadExactly(raw);
                        var request = FileRequest.Read(raw);
                        if (request.Offset < 0) throw new ProtocolException("position négative");
                        _requests.Add(request);
                    }
                }
                // Fermeture sans « au revoir » : l'autre PC a coupé, inutile de continuer à lire le disque.
                _stop.Cancel();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            {
                Break(e);
            }
        }

        // ---- Envoi ----

        private void SendBuffers()
        {
            try
            {
                while (true)
                {
                    if (_ready.TryTake(out var buffer, (int)_owner.Options.Heartbeat.TotalMilliseconds, _stop.Token))
                    {
                        _sending = true;
                        _stream.Write(buffer.Data, 0, buffer.Length);
                        _stream.Flush();
                        _sending = false;
                        buffer.Length = 0;
                        _free.Add(buffer);
                    }
                    else if (_ready.IsCompleted)
                    {
                        return;
                    }
                    else if (_busy)
                    {
                        // Lecture longue (disque lent, empreinte d'un gros fichier) : signaler qu'on est toujours là.
                        _stream.WriteByte((byte)LaneOp.Heartbeat);
                        _stream.Flush();
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            {
                Break(e);
            }
        }

        private OutBuffer Room(int bytes)
        {
            if (_current is not null && _current.Length + bytes > _current.Data.Length) Submit();
            return _current ??= _free.Take(_stop.Token);
        }

        /// <summary>Confie le tampon en cours à l'envoi. Chaque tampon contient des messages entiers.</summary>
        private void Submit()
        {
            if (_current is null || _current.Length == 0) return;
            _ready.Add(_current, _stop.Token);
            _current = null;
        }

        private void PutHeader(long fileId, in FileStamp stamp, long offset)
        {
            var buffer = Room(1 + FileHeader.EncodedSize);
            buffer.Data[buffer.Length] = (byte)LaneOp.FileBegin;
            new FileHeader(fileId, stamp.Size, stamp.LastWriteTime, stamp.CreationTime, stamp.Attributes, offset).Write(buffer.Data.AsSpan(buffer.Length + 1));
            buffer.Length += 1 + FileHeader.EncodedSize;
        }

        private void PutEnd(EndStatus status, int code, ReadOnlySpan<byte> sha256)
        {
            var buffer = Room(38);
            var target = buffer.Data.AsSpan(buffer.Length, 38);
            target.Clear();
            target[0] = (byte)LaneOp.FileEnd;
            target[1] = (byte)status;
            BinaryPrimitives.WriteInt32LittleEndian(target[2..], code);
            sha256.CopyTo(target[6..]);
            buffer.Length += 38;
        }

        private void PutError(long fileId, Reason reason, int code)
        {
            var buffer = Room(17);
            var target = buffer.Data.AsSpan(buffer.Length, 17);
            target[0] = (byte)LaneOp.FileError;
            BinaryPrimitives.WriteInt64LittleEndian(target[1..], fileId);
            BinaryPrimitives.WriteInt32LittleEndian(target[9..], (int)reason);
            BinaryPrimitives.WriteInt32LittleEndian(target[13..], code);
            buffer.Length += 17;
        }

        /// <summary>Lit un morceau de fichier directement dans le tampon d'envoi, précédé de sa taille.</summary>
        private int PutData(SafeFileHandle file, long position, int wanted, IncrementalHash? hash)
        {
            var buffer = Room(5 + wanted);
            int start = buffer.Length + 5;
            int read = ReadFully(file, buffer.Data.AsSpan(start, wanted), position);
            if (read == 0) return 0;
            hash?.AppendData(buffer.Data, start, read);
            buffer.Data[buffer.Length] = (byte)LaneOp.Data;
            BinaryPrimitives.WriteInt32LittleEndian(buffer.Data.AsSpan(buffer.Length + 1), read);
            buffer.Length += 5 + read;
            return read;
        }

        // ---- Traitement d'une demande ----

        private void Serve(in FileRequest request)
        {
            if (_owner.Manifest.FindSelected(request.FileId) is not var (file, root))
            {
                PutError(request.FileId, Reason.NotInList, 0);
                return;
            }
            string path = LongPath.Combine(root.BasePath, file.Path);

            var opened = OpenForReading(path, root.BasePath, out bool writerPresent, out var reason, out int error);
            if (opened is null)
            {
                PutError(request.FileId, reason, error);
                return;
            }
            opened.Dispose();

            // Gros fichier : la lecture peut durer, on ne doit pas empêcher l'utilisateur d'enregistrer entre-temps.
            using var shared = SourceFile.OpenShared(path, out error);
            if (shared is null || !SourceFile.TryStamp(shared, out var stamp, out error))
            {
                PutError(request.FileId, IoErrors.ReadReason(error), error);
                return;
            }
            ServeLarge(request, path, shared, stamp, writerPresent);
        }

        private void ServeLarge(in FileRequest request, string path, SafeFileHandle handle, in FileStamp stamp, bool writerPresent)
        {
            // Reprise au milieu seulement si le fichier est resté le même ; sinon on recommence ce fichier.
            long offset = request.HashOnly ? stamp.Size : request.Offset;
            if (!request.HashOnly && offset > 0
                && (stamp.Size != request.ExpectedSize || stamp.LastWriteTime != request.ExpectedWriteTime || offset > stamp.Size)) offset = 0;

            var state = _owner._hashStates.Take(request.FileId, stamp) ?? new HashState(stamp);
            PutHeader(request.FileId, stamp, offset);
            bool finished = false;
            try
            {
                // 1. Rattraper l'empreinte de ce que le nouveau PC possède déjà (après un redémarrage de ce PC).
                if (state.Position < offset)
                {
                    Submit();
                    byte[] scratch = _owner._pool.Rent();
                    try
                    {
                        while (state.Position < offset)
                        {
                            _stop.Token.ThrowIfCancellationRequested();
                            int wanted = (int)Math.Min(_blockSize, offset - state.Position);
                            int read = ReadFully(handle, scratch.AsSpan(0, wanted), state.Position);
                            _owner.BlockRead?.Invoke(path, state.Position + read);
                            if (read != wanted) { Finish(EndStatus.Changed); return; }
                            state.Append(scratch.AsSpan(0, read));
                        }
                    }
                    finally
                    {
                        _owner._pool.Return(scratch);
                    }
                }

                // 2. Renvoyer ce qui avait été lu mais n'est jamais arrivé, puis 3. continuer normalement.
                long position = offset;
                while (position < stamp.Size)
                {
                    bool resend = position < state.Position;
                    int wanted = (int)Math.Min(_blockSize, (resend ? state.Position : stamp.Size) - position);
                    int read = PutData(handle, position, wanted, resend ? null : state.Hash);
                    if (!resend) state.Position += read;
                    position += read;
                    _owner.BlockRead?.Invoke(path, position);
                    if (read != wanted) { Finish(EndStatus.Changed); return; }
                }

                Span<byte> sha = stackalloc byte[SHA256.HashSizeInBytes];
                state.Hash.GetCurrentHash(sha);
                if (IsUnchanged(path, handle, stamp, writerPresent, sha, _owner._pool, _stop.Token)) Finish(EndStatus.Ok, sha);
                else Finish(EndStatus.Changed);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                PutEnd(EndStatus.ReadFailed, IoErrors.CodeOf(e), []);
            }
            finally
            {
                // Coupure ou secteur illisible : garder l'empreinte partielle évite de relire le début au prochain essai.
                if (finished) state.Dispose();
                else _owner._hashStates.Keep(request.FileId, state);
            }

            void Finish(EndStatus status, ReadOnlySpan<byte> sha = default)
            {
                finished = true;
                PutEnd(status, 0, sha);
            }
        }

        public void Dispose()
        {
            foreach (byte[] buffer in _rented) _owner._pool.Return(buffer);
            _requests.Dispose();
            _free.Dispose();
            _ready.Dispose();
            _stop.Dispose();
        }
    }

    private static int ReadFully(SafeFileHandle file, Span<byte> target, long position)
    {
        int total = 0;
        while (total < target.Length)
        {
            int n = RandomAccess.Read(file, target[total..], position + total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    /// <summary>
    /// Ouvre un fichier : d'abord en interdisant toute écriture simultanée ; si un programme écrit déjà dedans, en partage complet.
    /// </summary>
    private static SafeFileHandle? OpenForReading(string path, string root, out bool writerPresent, out Reason reason, out int error)
    {
        reason = Reason.None;
        writerPresent = false;
        var handle = SourceFile.OpenStable(path, out error);
        if (handle is null && error == IoErrors.SharingViolation)
        {
            handle = SourceFile.OpenShared(path, out error);
            writerPresent = true;
        }
        if (handle is null)
        {
            bool diskMissing = error is not (IoErrors.SharingViolation or IoErrors.AccessDenied) && !Directory.Exists(LongPath.Extend(root));
            reason = diskMissing ? Reason.SourceDiskMissing : IoErrors.ReadReason(error);
            return null;
        }
        if (!SourceFile.TryStamp(handle, out var stamp, out error)) reason = IoErrors.ReadReason(error);
        else if (FileAttributesEx.IsOnlineOnly(stamp.Attributes)) reason = Reason.OnlineOnly;
        if (reason == Reason.None) return handle;
        handle.Dispose();
        return null;
    }

    /// <summary>Le fichier est-il resté le même du début à la fin de la lecture ?</summary>
    private static bool IsUnchanged(string path, SafeFileHandle handle, in FileStamp before, bool writerPresent, ReadOnlySpan<byte> sha, BlockPool pool, CancellationToken ct)
    {
        // Rouvrir en interdisant l'écriture : si ça passe, aucun programme n'écrit dedans et ses dates sont à jour.
        using var probe = SourceFile.OpenStable(path, out _);
        if (!SourceFile.TryStamp(probe ?? handle, out var after, out _) || !after.SameContentAs(before)) return false;
        if (probe is not null && !writerPresent && after.ChangeTime == before.ChangeTime) return true;
        // Doute (programme en train d'écrire, date trafiquée…) : seule une seconde lecture fait foi.
        return SecondReadMatches(handle, before, sha, pool, ct);
    }

    private static bool SecondReadMatches(SafeFileHandle handle, in FileStamp before, ReadOnlySpan<byte> sha, BlockPool pool, CancellationToken ct)
    {
        byte[] scratch = pool.Rent();
        try
        {
            int blockSize = pool.BufferSize - BlockPool.Margin;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long position = 0;
            while (position < before.Size)
            {
                ct.ThrowIfCancellationRequested();
                int read = ReadFully(handle, scratch.AsSpan(0, (int)Math.Min(blockSize, before.Size - position)), position);
                if (read == 0) return false;
                hash.AppendData(scratch, 0, read);
                position += read;
            }
            Span<byte> second = stackalloc byte[SHA256.HashSizeInBytes];
            hash.GetHashAndReset(second);
            return second.SequenceEqual(sha) && SourceFile.TryStamp(handle, out var after, out _) && after.SameContentAs(before);
        }
        finally
        {
            pool.Return(scratch);
        }
    }

    private enum SmallReadResult { Loaded, Changed, Failed, Refused, TooLarge }

    /// <summary>Lecture à l'avance d'un petit fichier, faite par un des lecteurs partagés.</summary>
    private sealed class SmallRead(SourceLaneServer owner, string path, string root, long expectedSize, int maxSize)
    {
        private readonly ManualResetEventSlim _done = new();
        private int _users = 2;

        public long ExpectedSize { get; } = expectedSize;
        public SmallReadResult Result { get; private set; } = SmallReadResult.Failed;
        public FileStamp Stamp { get; private set; }
        public byte[] Data { get; private set; } = [];
        public byte[] Sha256 { get; } = new byte[SHA256.HashSizeInBytes];
        public Reason Reason { get; private set; }
        public int Code { get; private set; }

        public void Execute()
        {
            try
            {
                Load();
            }
            catch (Exception e)
            {
                Result = SmallReadResult.Failed;
                Code = IoErrors.CodeOf(e);
            }
            finally
            {
                _done.Set();
                Abandon();
            }
        }

        private void Load()
        {
            using var handle = OpenForReading(path, root, out bool writerPresent, out var reason, out int error);
            if (handle is null)
            {
                Result = SmallReadResult.Refused;
                Reason = reason;
                Code = error;
                return;
            }
            SourceFile.TryStamp(handle, out var stamp, out _);
            Stamp = stamp;
            if (stamp.Size > maxSize)
            {
                Result = SmallReadResult.TooLarge;
                return;
            }
            int size = (int)stamp.Size;
            Data = ArrayPool<byte>.Shared.Rent(Math.Max(size, 1));
            int read = ReadFully(handle, Data.AsSpan(0, size), 0);
            owner.BlockRead?.Invoke(path, read);
            SHA256.HashData(Data.AsSpan(0, size), Sha256);
            bool stable = read == size && (!writerPresent || SecondReadMatches(handle, stamp, Sha256, owner._pool, CancellationToken.None));
            Result = stable ? SmallReadResult.Loaded : SmallReadResult.Changed;
        }

        public void Wait(CancellationToken ct) => _done.Wait(ct);

        /// <summary>Appelé par le lecteur et par le flux quand ils n'en ont plus besoin ; le dernier rend le tampon.</summary>
        public void Abandon()
        {
            if (Interlocked.Decrement(ref _users) != 0) return;
            if (Data.Length > 0) ArrayPool<byte>.Shared.Return(Data);
            Data = [];
            _done.Dispose();
        }
    }

    private sealed class ReaderPool : IDisposable
    {
        private readonly BlockingCollection<SmallRead> _work = new(new ConcurrentQueue<SmallRead>());

        public ReaderPool(int threads)
        {
            for (int i = 0; i < threads; i++)
                new Thread(() => { foreach (var read in _work.GetConsumingEnumerable()) read.Execute(); }) { IsBackground = true, Name = "PC Switch - lecture " + i }.Start();
        }

        public void Add(SmallRead read) => _work.Add(read);

        public void Dispose() => _work.CompleteAdding();
    }

    private SourceManifest Manifest { get; } = manifest;
    private TransferOptions Options { get; } = options;

    /// <summary>Empreinte en cours de calcul d'un gros fichier, avec la position atteinte.</summary>
    private sealed class HashState(FileStamp stamp) : IDisposable
    {
        public FileStamp Stamp { get; } = stamp;
        public IncrementalHash Hash { get; } = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public long Position { get; set; }

        public void Append(ReadOnlySpan<byte> data)
        {
            Hash.AppendData(data);
            Position += data.Length;
        }

        public void Dispose() => Hash.Dispose();
    }

    /// <summary>Empreintes partielles gardées en mémoire le temps d'une coupure réseau.</summary>
    private sealed class HashStateCache
    {
        private const int MaxKept = 16;
        private readonly Dictionary<long, HashState> _states = [];
        private readonly Queue<long> _order = new();
        private readonly Lock _gate = new();

        public HashState? Take(long fileId, in FileStamp stamp)
        {
            lock (_gate)
            {
                if (!_states.Remove(fileId, out var state)) return null;
                if (state.Stamp == stamp) return state;
                state.Dispose();
                return null;
            }
        }

        public void Keep(long fileId, HashState state)
        {
            lock (_gate)
            {
                if (_states.Remove(fileId, out var previous)) previous.Dispose();
                _states[fileId] = state;
                _order.Enqueue(fileId);
                while (_states.Count > MaxKept && _order.TryDequeue(out long oldest))
                    if (_states.Remove(oldest, out var dropped)) dropped.Dispose();
            }
        }
    }
}

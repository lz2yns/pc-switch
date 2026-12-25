using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;

namespace PcSwitch.Core.Engine;

/// <summary>Partie du moteur qui dialogue avec l'ancien PC sur chaque flux.</summary>
public sealed partial class ReceiverEngine
{
    /// <summary>Un fichier sur lequel le flux casse à répétition sans avancer finit en erreur, pour ne pas bloquer le reste.</summary>
    private const int MaxStalls = 25;

    private void LaneLoop(int index, ILaneSource source, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_queue.AllDone)
        {
            if (index >= _targetLanes)
            {
                ct.WaitHandle.WaitOne(250);
                continue;
            }
            Stream? stream = null;
            try
            {
                stream = source.Open(ct);
                using var cut = ct.Register(stream.Dispose);
                Interlocked.Increment(ref _activeLanes);
                try
                {
                    new Lane(this, index, stream, ct).Run();
                }
                finally
                {
                    Interlocked.Decrement(ref _activeLanes);
                }
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (LaneRestartException)
            {
            }
            catch (Exception e)
            {
                Log.Write($"Flux {index} interrompu", e);
                ct.WaitHandle.WaitOne(_options.ReconnectDelay);
            }
            finally
            {
                stream?.Dispose();
            }
        }
    }

    /// <summary>Prépare la demande d'un fichier ; null si l'ancien PC n'a pas à être sollicité.</summary>
    private FileRequest? Prepare(FileEntry entry, CancellationToken ct)
    {
        if (!_partials.TryGetValue(entry.Id, out var partial))
        {
            if (!PathGuard.TryValidate(entry.Path, out string safe, out string problem))
            {
                Fail(entry, Reason.UnsafePath, problem);
                return null;
            }
            if (entry.State == FileState.InProgress) partial = TryReopen(entry);
            if (partial is null)
            {
                // Même taille déjà présente : comparer les empreintes avant de transférer des Go pour rien.
                bool compareFirst = entry.Size > _options.BlockSize && entry.Sha256 is null && SameSizeAlreadyThere(entry, safe);
                return new FileRequest(entry.Id, compareFirst, 0, 0, 0);
            }
        }

        if (partial.Failure is { } failure)
        {
            WriteTrouble(entry, failure);
            return null;
        }
        _reserved.TryAdd(partial.FinalPath, entry.Id);
        bool allReceived = partial.AllReceived;
        if (allReceived) HoldFinishingSlot(partial, ct);
        partial.StartVerification(LargeVerified, _stop.Token);
        return allReceived ? null : new FileRequest(entry.Id, false, partial.Written, entry.Size, entry.LastWriteTime);
    }

    /// <summary>Après un redémarrage : rouvre le fichier partiel au dernier bloc validé.</summary>
    private PartialFile? TryReopen(FileEntry entry)
    {
        PartialFile? partial = null;
        if (entry.Destination is not null && entry.Validated > 0)
        {
            string final = _directories.FullPath(entry.RootId, entry.Destination);
            partial = PartialFile.Reopen(entry, PartialPathFor(entry, final), final, _fs, _journal, _options, _pool);
        }
        if (partial is not null)
        {
            _partials[entry.Id] = partial;
            return partial;
        }
        _meter.Partial(-entry.Validated);
        entry.State = FileState.Pending;
        entry.Validated = 0;
        entry.Destination = null;
        _journal.SaveReset(entry);
        return null;
    }

    /// <summary>Limite le nombre de gros fichiers en fin de vérification : un disque lent freine la réception, pas l'inverse.</summary>
    private void HoldFinishingSlot(PartialFile partial, CancellationToken ct)
    {
        _finishingSlots.Wait(ct);
        partial.HoldsSlot = true;
    }

    /// <summary>Les informations du fichier au moment de sa lecture remplacent celles de l'analyse.</summary>
    private void Refresh(FileEntry entry, in FileHeader header)
    {
        if (header.Size != entry.Size) _meter.SizeChanged(header.Size - entry.Size);
        entry.Size = header.Size;
        entry.LastWriteTime = header.LastWriteTime;
        entry.CreationTime = header.CreationTime;
        entry.Attributes = header.Attributes;
    }

    private PartialFile OpenPartial(FileEntry entry, in FileHeader header, CancellationToken ct)
    {
        if (_partials.TryGetValue(entry.Id, out var existing))
        {
            if (header.Offset == existing.Written && header.Size == entry.Size && header.LastWriteTime == entry.LastWriteTime) return existing;
            // L'original a changé depuis la coupure : ce fichier recommence, avec son nouveau contenu.
            DropPartial(entry);
        }
        if (header.Offset != 0) throw new ProtocolException("position inattendue");

        Refresh(entry, header);
        entry.Validated = 0;
        ChooseDestination(entry, null, out string final, ct);
        string folder = Path.GetDirectoryName(final)!;
        if (_options.FreeSpaceFloor > 0 && _fs.GetFreeBytes(folder) - entry.Size < _options.FreeSpaceFloor)
            throw new WindowsIoException(IoErrors.DiskFull, "Pas assez de place pour ce fichier", final);
        var partial = PartialFile.Create(entry, PartialPathFor(entry, final), final, _fs, _journal, _options, _pool);
        _partials[entry.Id] = partial;
        partial.StartVerification(LargeVerified, _stop.Token);
        return partial;
    }

    /// <summary>L'ancien PC a donné l'empreinte d'un fichier dont une version de même taille existe déjà ici.</summary>
    private void CompareWithExisting(FileEntry entry, byte[] sha256) => RunInBackground(() =>
    {
        try
        {
            if (ChooseDestination(entry, sha256, out _, _stop.Token))
            {
                entry.Sha256 = sha256;
                entry.State = FileState.Identical;
                _commits.Add(new CommitItem { Entry = entry });
                return;
            }
            // Différent : il sera copié à côté, sous un autre nom.
            ReleaseName(entry);
            entry.Destination = null;
            entry.Sha256 = sha256;
            _queue.Return(entry);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            WriteTrouble(entry, e);
        }
    });

    private sealed class Lane(ReceiverEngine engine, int index, Stream stream, CancellationToken ct)
    {
        private sealed class Asked(FileEntry entry, bool hashOnly, long expected)
        {
            public readonly FileEntry Entry = entry;
            public readonly bool HashOnly = hashOnly;
            public long Expected = expected;
        }

        private readonly WireReader _reader = new(stream);
        private readonly Queue<Asked> _asked = new();
        private readonly byte[] _small = new byte[64];
        private long _pendingBytes;

        public void Run()
        {
            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    AskForMore();
                    if (_asked.Count > 0)
                    {
                        ReceiveNext();
                    }
                    else if (engine._queue.AllDone || index >= engine._targetLanes)
                    {
                        stream.WriteByte((byte)LaneOp.Goodbye);
                        stream.Flush();
                        return;
                    }
                    else
                    {
                        engine._queue.WaitForChange(250);
                    }
                }
            }
            catch (Exception e) when (e is not LaneRestartException && !ct.IsCancellationRequested)
            {
                NoteStall(e);
                throw;
            }
            finally
            {
                // Rien n'est perdu : ce qui était demandé et pas reçu sera redemandé.
                foreach (var asked in _asked) engine._queue.Return(asked.Entry);
            }
        }

        private void NoteStall(Exception cause)
        {
            if (!_asked.TryPeek(out var head)) return;
            var entry = head.Entry;
            long position = engine._partials.TryGetValue(entry.Id, out var partial) ? partial.Written : 0;
            entry.Stalls = position == entry.StalledAt ? entry.Stalls + 1 : 1;
            entry.StalledAt = position;
            if (entry.Stalls < MaxStalls) return;
            _asked.Dequeue();
            engine.DropPartial(entry);
            engine.Fail(entry, Reason.ReadError, "Échecs répétés : " + cause.Message);
        }

        private void AskForMore()
        {
            var options = engine._options;
            if (index >= engine._targetLanes) return;
            if (_asked.Count > options.WindowFiles / 2 || _pendingBytes > options.WindowBytes / 2) return;

            List<FileRequest>? batch = null;
            while (_asked.Count < options.WindowFiles && _pendingBytes < options.WindowBytes)
            {
                var entry = engine._queue.TryTake(preferLarge: index == 0);
                if (entry is null) break;
                FileRequest? request;
                try
                {
                    request = engine.Prepare(entry, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    engine.WriteTrouble(entry, e);
                    continue;
                }
                if (request is not { } wanted) continue;
                long expected = wanted.HashOnly ? 0 : entry.Size - wanted.Offset;
                _asked.Enqueue(new Asked(entry, wanted.HashOnly, expected));
                _pendingBytes += expected;
                (batch ??= []).Add(wanted);
            }
            if (batch is not null) Send(batch);
        }

        private void Send(List<FileRequest> batch)
        {
            byte[] message = new byte[3 + batch.Count * FileRequest.EncodedSize];
            message[0] = (byte)LaneOp.Request;
            BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(1), (ushort)batch.Count);
            for (int i = 0; i < batch.Count; i++) batch[i].Write(message.AsSpan(3 + i * FileRequest.EncodedSize));
            stream.Write(message, 0, message.Length);
            stream.Flush();
        }

        private LaneOp NextOp()
        {
            while (true)
            {
                if (!_reader.TryReadOp(out var op)) throw new EndOfStreamException("L'ancien PC a fermé la connexion.");
                if (op != LaneOp.Heartbeat) return op;
            }
        }

        private void Pop()
        {
            var asked = _asked.Dequeue();
            _pendingBytes -= asked.Expected;
        }

        private void ReceiveNext()
        {
            var asked = _asked.Peek();
            var entry = asked.Entry;
            var op = NextOp();
            if (op == LaneOp.FileError)
            {
                var raw = _small.AsSpan(0, 16);
                _reader.ReadExactly(raw);
                CheckId(BinaryPrimitives.ReadInt64LittleEndian(raw), entry);
                var reason = (Reason)BinaryPrimitives.ReadInt32LittleEndian(raw[8..]);
                int code = BinaryPrimitives.ReadInt32LittleEndian(raw[12..]);
                Pop();
                engine.DropPartial(entry);
                engine.SourceTrouble(entry, reason is Reason.None || !Enum.IsDefined(reason) ? Reason.ReadError : reason, code);
                return;
            }
            if (op != LaneOp.FileBegin) throw new ProtocolException("début de fichier attendu");
            _reader.ReadExactly(_small.AsSpan(0, FileHeader.EncodedSize));
            var header = FileHeader.Read(_small);
            CheckId(header.FileId, entry);
            if (header.Size < 0 || header.Offset < 0 || header.Offset > header.Size) throw new ProtocolException("taille ou position impossible");
            engine._meter.CurrentFile = entry.Path;

            if (asked.HashOnly) ReceiveHash(entry, header);
            else if (header.Size <= engine._options.BlockSize) ReceiveSmall(entry, header);
            else ReceiveLarge(asked, header);
        }

        private static void CheckId(long received, FileEntry expected)
        {
            if (received != expected.Id) throw new ProtocolException("fichier inattendu");
        }

        private (EndStatus Status, int Code, byte[] Sha256) ReadEnd()
        {
            var raw = _small.AsSpan(0, 37);
            _reader.ReadExactly(raw);
            return ((EndStatus)raw[0], BinaryPrimitives.ReadInt32LittleEndian(raw[1..]), raw.Slice(5, SHA256.HashSizeInBytes).ToArray());
        }

        private int ReadDataLength()
        {
            int length = _reader.ReadInt32();
            return length > 0 && length <= engine._options.BlockSize ? length : throw new ProtocolException("taille de bloc impossible");
        }

        private void ReceiveHash(FileEntry entry, in FileHeader header)
        {
            if (NextOp() != LaneOp.FileEnd) throw new ProtocolException("empreinte attendue");
            var (status, code, sha) = ReadEnd();
            Pop();
            engine.Refresh(entry, header);
            if (status == EndStatus.Ok) engine.CompareWithExisting(entry, sha);
            else engine.SourceTrouble(entry, status == EndStatus.Changed ? Reason.KeepsChanging : IoErrors.ReadReason(code), code);
        }

        private void ReceiveSmall(FileEntry entry, in FileHeader header)
        {
            if (header.Offset != 0) throw new ProtocolException("position inattendue");
            engine.DropPartial(entry);
            engine.Refresh(entry, header);
            int size = (int)header.Size;
            byte[] data = ArrayPool<byte>.Shared.Rent(Math.Max(size, 1));
            bool handedOver = false;
            try
            {
                int received = 0;
                LaneOp op;
                while ((op = NextOp()) == LaneOp.Data)
                {
                    int length = ReadDataLength();
                    if (received + length > size) throw new ProtocolException("plus de données que prévu");
                    _reader.ReadExactly(data.AsSpan(received, length));
                    received += length;
                    engine._meter.Received(length);
                }
                if (op != LaneOp.FileEnd) throw new ProtocolException("fin de fichier attendue");
                var (status, code, sha) = ReadEnd();
                Pop();
                if (status == EndStatus.Ok && received == size)
                {
                    try
                    {
                        engine._smallJobs.Add(new SmallJob(entry, data, size, sha), size, ct);
                        handedOver = true;
                    }
                    catch (OperationCanceledException)
                    {
                        // Arrêt demandé : le journal le considère toujours comme à copier.
                        throw;
                    }
                    return;
                }
                engine.SourceTrouble(entry, status == EndStatus.ReadFailed ? IoErrors.ReadReason(code) : Reason.KeepsChanging, code);
            }
            finally
            {
                if (!handedOver) ArrayPool<byte>.Shared.Return(data);
            }
        }

        private void ReceiveLarge(Asked asked, FileHeader header)
        {
            var entry = asked.Entry;
            PartialFile partial;
            try
            {
                partial = engine.OpenPartial(entry, header, ct);
            }
            catch (Exception e) when (e is not (ProtocolException or OperationCanceledException))
            {
                GiveUp(entry, e);
                throw new LaneRestartException();
            }

            while (true)
            {
                var op = NextOp();
                if (op == LaneOp.Data)
                {
                    int length = ReadDataLength();
                    byte[] block = engine._pool.Rent();
                    try
                    {
                        _reader.ReadExactly(block.AsSpan(0, length));
                        engine._meter.Received(length);
                        try
                        {
                            partial.Append(block.AsSpan(0, length), ct);
                        }
                        catch (Exception e) when (e is not (ProtocolException or OperationCanceledException))
                        {
                            GiveUp(entry, e);
                            throw new LaneRestartException();
                        }
                    }
                    finally
                    {
                        engine._pool.Return(block);
                    }
                    engine._meter.Partial(length);
                    asked.Expected -= length;
                    _pendingBytes -= length;
                    AskForMore();
                    continue;
                }
                if (op != LaneOp.FileEnd) throw new ProtocolException("fin de fichier attendue");
                break;
            }

            var (status, code, sha) = ReadEnd();
            Pop();
            switch (status)
            {
                case EndStatus.Ok when partial.Written == entry.Size:
                    engine.HoldFinishingSlot(partial, ct);
                    try
                    {
                        partial.Complete(sha);
                    }
                    catch (Exception e)
                    {
                        engine.WriteTrouble(entry, e);
                    }
                    break;
                case EndStatus.ReadFailed:
                    // Garder ce qui est déjà arrivé : le prochain essai repartira de l'endroit illisible.
                    if (++entry.Attempts < engine._options.MaxAttempts)
                    {
                        engine._queue.Delay(entry, engine._options.RetryDelay * entry.Attempts);
                        break;
                    }
                    engine.DropPartial(entry);
                    engine.SourceFailure(entry, IoErrors.ReadReason(code), code);
                    break;
                default:
                    engine.DropPartial(entry);
                    engine.RetryOrFail(entry, Reason.KeepsChanging, null);
                    break;
            }
        }

        /// <summary>
        /// L'écriture a échoué alors que l'ancien PC continue d'envoyer : on traite le problème du fichier,
        /// puis on rouvre un flux neuf plutôt que de recevoir des Go inutiles.
        /// </summary>
        private void GiveUp(FileEntry entry, Exception error)
        {
            Pop();
            engine.WriteTrouble(entry, error);
        }
    }
}

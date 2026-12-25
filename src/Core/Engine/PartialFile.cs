using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;

namespace PcSwitch.Core.Engine;

/// <summary>
/// Gros fichier en cours de réception. Les blocs reçus sont écrits à la suite ; en parallèle, une relecture
/// du disque calcule l'empreinte de ce qui est réellement écrit. Un bloc est « validé » dans le journal
/// seulement une fois relu puis forcé sur le disque.
/// <para>Un seul responsable à la fois : tant que la réception dure, c'est le flux qui décide du sort du fichier ;
/// après <see cref="Complete"/>, c'est la relecture. Une erreur de relecture survenue avant est gardée pour le flux.</para>
/// </summary>
internal sealed class PartialFile : IDisposable
{
    private readonly DestinationFileSystem _fs;
    private readonly TransferJournal _journal;
    private readonly TransferOptions _options;
    private readonly BlockPool _pool;
    private readonly SafeFileHandle _handle;
    private readonly SemaphoreSlim _news = new(0);
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly object _progress = new();
    private long _written, _verified, _checkpointed;
    private long _lastCheckpoint = Environment.TickCount64;
    private volatile byte[]? _expected;
    private volatile Exception? _failure;
    private volatile bool _abandoned, _settled;

    private PartialFile(FileEntry entry, string partialPath, string finalPath, SafeFileHandle handle,
        DestinationFileSystem fs, TransferJournal journal, TransferOptions options, BlockPool pool)
    {
        Entry = entry;
        PartialPath = partialPath;
        FinalPath = finalPath;
        _handle = handle;
        _fs = fs;
        _journal = journal;
        _options = options;
        _pool = pool;
    }

    public FileEntry Entry { get; }
    public string PartialPath { get; }
    public string FinalPath { get; }

    /// <summary>Octets reçus et écrits à la suite : c'est de là que repart une reprise.</summary>
    public long Written => Interlocked.Read(ref _written);

    /// <summary>Tout est arrivé, empreinte comprise : il ne reste qu'à finir la relecture.</summary>
    public bool AllReceived => _expected is not null && Written == Entry.Size;

    /// <summary>Erreur de relecture survenue pendant la réception : au flux d'en tirer les conséquences.</summary>
    public Exception? Failure => _failure;

    /// <summary>Compte parmi les gros fichiers en fin de vérification.</summary>
    public bool HoldsSlot { get; set; }

    private Task? _verification;

    public static PartialFile Create(FileEntry entry, string partialPath, string finalPath,
        DestinationFileSystem fs, TransferJournal journal, TransferOptions options, BlockPool pool)
    {
        var handle = fs.CreatePartial(partialPath);
        try
        {
            fs.Reserve(handle, entry.Size);
        }
        catch
        {
            handle.Dispose();
            fs.DeletePartial(partialPath);
            throw;
        }
        return new PartialFile(entry, partialPath, finalPath, handle, fs, journal, options, pool);
    }

    /// <summary>Rouvre un fichier partiel après un redémarrage, au dernier bloc validé. Null si c'est impossible.</summary>
    public static PartialFile? Reopen(FileEntry entry, string partialPath, string finalPath,
        DestinationFileSystem fs, TransferJournal journal, TransferOptions options, BlockPool pool)
    {
        var handle = fs.OpenPartial(partialPath);
        if (handle is null) return null;
        try
        {
            if (fs.GetLength(handle) < entry.Validated)
            {
                handle.Dispose();
                return null;
            }
            // Ce qui dépasse le dernier bloc validé n'est pas fiable : on l'enlève.
            fs.SetLength(handle, entry.Validated);
            fs.Reserve(handle, entry.Size);
            return new PartialFile(entry, partialPath, finalPath, handle, fs, journal, options, pool)
            {
                // La relecture repart du début : l'empreinte porte toujours sur le fichier entier.
                _written = entry.Validated,
                _checkpointed = entry.Validated,
            };
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Ajoute des octets à la suite. Appelé par un seul flux à la fois.</summary>
    public void Append(ReadOnlySpan<byte> data, CancellationToken ct)
    {
        long position = Written;
        if (position + data.Length > Entry.Size) throw new ProtocolException("plus de données que prévu");
        WaitForVerifier(ct);
        _fs.Write(_handle, data, position);
        Interlocked.Add(ref _written, data.Length);
        _news.Release();
    }

    /// <summary>La relecture ne doit pas prendre trop de retard : c'est ce retard qui serait à refaire après une coupure.</summary>
    private void WaitForVerifier(CancellationToken ct)
    {
        lock (_progress)
        {
            // Rattrapage après un redémarrage : ce qui est déjà validé n'est pas du retard.
            while (_failure is null && Written - Math.Max(Interlocked.Read(ref _verified), Interlocked.Read(ref _checkpointed)) > _options.MaxUnverifiedBytes)
            {
                ct.ThrowIfCancellationRequested();
                Monitor.Wait(_progress, 200);
            }
        }
        if (_failure is { } failure) ExceptionDispatchInfo.Throw(failure);
    }

    /// <summary>L'ancien PC a tout envoyé et donne son empreinte : la relecture devient responsable du fichier.</summary>
    public void Complete(byte[] sha256)
    {
        lock (_progress)
        {
            if (_failure is { } failure) ExceptionDispatchInfo.Throw(failure);
            _expected = sha256;
        }
        _news.Release();
    }

    /// <summary>
    /// Démarre (ou reprend) la relecture en arrière-plan. <paramref name="done"/> reçoit le résultat :
    /// true si l'empreinte est la bonne, false sinon, ou l'erreur rencontrée.
    /// </summary>
    public void StartVerification(Action<PartialFile, bool, Exception?> done, CancellationToken ct) => _verification ??= Task.Run(async () =>
    {
        bool matches = false;
        Exception? failure = null;
        try
        {
            matches = await VerifyAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return; // Pause ou abandon : rien à conclure.
        }
        catch (Exception e)
        {
            failure = e;
        }
        lock (_progress)
        {
            if (_expected is null)
            {
                _failure = failure;
                Monitor.PulseAll(_progress);
                return;
            }
            _settled = true;
        }
        done(this, matches, failure);
    }, CancellationToken.None);

    private async Task<bool> VerifyAsync(CancellationToken ct)
    {
        byte[] buffer = _pool.Rent();
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (_abandoned) throw new OperationCanceledException();
                bool complete = _expected is not null;
                long available = Written - _verified;
                if (available >= _options.BlockSize || (complete && available > 0))
                {
                    VerifyNext(buffer, available);
                    if (_verified - _checkpointed >= _options.CheckpointBytes
                        || (_verified > _checkpointed && Environment.TickCount64 - _lastCheckpoint >= _options.CheckpointInterval.TotalMilliseconds)) SaveCheckpoint();
                    continue;
                }
                if (complete) break;
                await _news.WaitAsync(ct).ConfigureAwait(false);
            }

            byte[] actual = _hash.GetCurrentHash();
            if (_verified != Entry.Size || !CryptographicOperations.FixedTimeEquals(actual, _expected!)) return false;
            _fs.SetMetadata(_handle, Entry.CreationTime, Entry.LastWriteTime, Entry.Attributes);
            _fs.Flush(_handle);
            Entry.Validated = _verified;
            Entry.Sha256 = actual;
            return true;
        }
        finally
        {
            _pool.Return(buffer);
        }
    }

    private void VerifyNext(byte[] buffer, long available)
    {
        int wanted = (int)Math.Min(_options.BlockSize, available);
        ReadBack(buffer.AsSpan(0, wanted), _verified);
        _hash.AppendData(buffer, 0, wanted);
        lock (_progress)
        {
            _verified += wanted;
            Monitor.PulseAll(_progress);
        }
    }

    private void ReadBack(Span<byte> target, long position)
    {
        while (!target.IsEmpty)
        {
            int read = _fs.Read(_handle, target, position);
            if (read == 0) throw new IOException("Le fichier en cours de copie est plus court que prévu.");
            target = target[read..];
            position += read;
        }
    }

    private void SaveCheckpoint()
    {
        // L'ordre compte : d'abord les données sur le disque, ensuite seulement le journal.
        _fs.Flush(_handle);
        Entry.Validated = Math.Max(_verified, Entry.Validated);
        _journal.SaveValidated(Entry);
        _checkpointed = _verified;
        _lastCheckpoint = Environment.TickCount64;
    }

    /// <summary>Attend la fin de la relecture (terminée ou interrompue).</summary>
    public void WaitForVerification()
    {
        _verification?.Wait();
        _verification = null;
        // Un nouvel essai repartira exactement de la dernière position relue.
        _failure = null;
        _settled = false;
    }

    /// <summary>
    /// Relit ce qui reste à relire et enregistre un dernier point de reprise. Le fichier reste ouvert :
    /// une reprise dans la même session continue sans rien relire.
    /// </summary>
    public void Suspend()
    {
        WaitForVerification();
        byte[] buffer = _pool.Rent();
        try
        {
            // Après un redémarrage, la relecture du début peut être loin du compte : inutile de la finir pour une pause.
            if (_verified >= _checkpointed)
                while (_verified < Written) VerifyNext(buffer, Written - _verified);
        }
        finally
        {
            _pool.Return(buffer);
        }
        if (_verified > _checkpointed) SaveCheckpoint();
    }

    /// <summary>Renonce à ce fichier : arrête la relecture, sans verdict, puis ferme le fichier.</summary>
    public void Abandon()
    {
        _abandoned = true;
        _news.Release();
        if (!_settled) _verification?.Wait();
        Dispose();
    }

    public void Dispose()
    {
        _handle.Dispose();
        _hash.Dispose();
        _news.Dispose();
    }
}

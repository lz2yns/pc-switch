using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using PcSwitch.Core;

namespace PcSwitch.Network.Sessions;

/// <summary>
/// Conversation entre les deux applications. Un signe de vie part au moins toutes les 2 secondes ;
/// sans aucune nouvelle pendant 30 secondes, la liaison est considérée comme perdue.
/// Les envois passent par une file : un réseau lent ne fige jamais l'écran.
/// </summary>
public sealed class ControlChannel : IDisposable
{
    private enum Frame : byte { Alive = 0, Message = 1, Files = 2, Directories = 3, Skipped = 4, Filler = 5 }

    private const int MaxFrame = 8 * 1024 * 1024;
    private const int FillerSize = 256 * 1024;

    /// <summary>Pages de liste en attente d'envoi : au-delà, celui qui les prépare patiente (borne la mémoire).</summary>
    private const int MaxHeavyFrames = 6;

    private readonly SecureStream _stream;
    private readonly SessionTimings _timings;
    private readonly BlockingCollection<(byte[] Data, bool Heavy)> _outbox = new(new ConcurrentQueue<(byte[], bool)>());
    private readonly SemaphoreSlim _heavySlots = new(MaxHeavyFrames);
    private readonly CancellationTokenSource _closing = new();
    private readonly Timer _watchdog;
    private readonly Lock _starting = new();
    private Thread? _reader, _writer;
    private long _lastReceived = Environment.TickCount64;
    private volatile bool _dispatching;
    private int _closed;
    private long _fillerBytes, _fillerStart, _fillerLast;

    public ControlChannel(PeerConnection connection, SessionTimings timings)
    {
        Connection = connection;
        _stream = connection.Stream;
        _timings = timings;
        _watchdog = new Timer(_ => CheckSilence());
    }

    public PeerConnection Connection { get; }

    public event Action<Message>? Received;
    public event Action<IReadOnlyList<ManifestFile>>? FilesReceived;
    public event Action<IReadOnlyList<ManifestDirectory>>? DirectoriesReceived;
    public event Action<IReadOnlyList<SkippedItem>>? SkippedReceived;

    /// <summary>Déclenché une seule fois, quelle que soit la raison.</summary>
    public event Action<ControlChannel>? Closed;

    public bool IsOpen => Volatile.Read(ref _closed) == 0;

    /// <summary>
    /// Moment du dernier signe de vie reçu ailleurs que sur cette liaison (contenu des fichiers). Un Wi-Fi saturé peut retarder
    /// longtemps les messages alors que les fichiers arrivent : ce n'est pas une coupure.
    /// </summary>
    public Func<long>? OtherSigns { get; set; }

    /// <summary>Temps écoulé depuis le dernier signe de vie de l'autre PC.</summary>
    public TimeSpan SilentFor
    {
        get
        {
            // Le traitement d'un message peut durer (écriture de la liste) : ce n'est pas un silence de l'autre PC.
            if (_dispatching) return TimeSpan.Zero;
            long last = Math.Max(Interlocked.Read(ref _lastReceived), OtherSigns?.Invoke() ?? 0);
            return TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - last));
        }
    }

    /// <summary>Annulé dès que la liaison est perdue.</summary>
    public CancellationToken Lost => _closing.Token;

    /// <summary>À appeler une fois les abonnements en place. Sans effet la deuxième fois, ou si la liaison est déjà fermée.</summary>
    public void Start()
    {
        // L'autre PC peut répondre, et même dire adieu, avant la fin de cette méthode : celui qui ferme attend qu'elle soit finie.
        lock (_starting)
        {
            if (_writer is not null || !IsOpen) return;
            var period = TimeSpan.FromMilliseconds(Math.Clamp(_timings.SilenceLimit.TotalMilliseconds / 10, 20, 1000));
            _watchdog.Change(period, period);
            _writer = new Thread(WriteLoop) { IsBackground = true, Name = "PC Switch - messages envoyés" };
            _reader = new Thread(ReadLoop) { IsBackground = true, Name = "PC Switch - messages reçus" };
            _writer.Start();
            _reader.Start();
        }
    }

    // ---- Envoi ----

    /// <summary>Met un message en file. Faux si la liaison est perdue (elle sera rétablie, et l'état renvoyé).</summary>
    public bool Send(Message message) => Enqueue(Frame.Message, message.Encode(), heavy: false);
    public bool Send(IReadOnlyList<ManifestFile> files) => Enqueue(Frame.Files, ListEncoding.Encode(files), heavy: true);
    public bool Send(IReadOnlyList<ManifestDirectory> directories) => Enqueue(Frame.Directories, ListEncoding.Encode(directories), heavy: true);
    public bool Send(IReadOnlyList<SkippedItem> skipped) => Enqueue(Frame.Skipped, ListEncoding.Encode(skipped), heavy: true);

    private bool Enqueue(Frame kind, ReadOnlySpan<byte> payload, bool heavy)
    {
        byte[] frame = new byte[5 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
        frame[4] = (byte)kind;
        payload.CopyTo(frame.AsSpan(5));
        try
        {
            if (heavy) _heavySlots.Wait(_closing.Token);
            if (!IsOpen) return false;
            _outbox.Add((frame, heavy));
            return true;
        }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException)
        {
            return false;
        }
    }

    private void WriteLoop()
    {
        byte[] alive = [0, 0, 0, 0, (byte)Frame.Alive];
        try
        {
            while (!_outbox.IsCompleted)
            {
                if (_outbox.TryTake(out var item, (int)_timings.PingEvery.TotalMilliseconds, _closing.Token))
                {
                    _stream.Write(item.Data, 0, item.Data.Length);
                    if (item.Heavy) _heavySlots.Release();
                }
                else if (!_outbox.IsAddingCompleted)
                {
                    _stream.Write(alive, 0, alive.Length);
                }
            }
            _stream.EndOfSending();
        }
        catch (Exception e)
        {
            Close(e is OperationCanceledException ? null : e);
        }
    }

    /// <summary>Envoie ce qui attend encore, laisse l'autre PC le lire, puis ferme.</summary>
    public void CloseGently(TimeSpan limit)
    {
        // La liaison vient peut-être d'être établie : sans cela, ce qui attend (l'adieu) ne partirait pas.
        Start();
        _outbox.CompleteAdding();
        var watch = Stopwatch.StartNew();
        _writer?.Join(limit);
        if (Thread.CurrentThread != _reader) _reader?.Join(limit > watch.Elapsed ? limit - watch.Elapsed : TimeSpan.Zero);
        Close(null);
    }

    // ---- Réception ----

    private void CheckSilence()
    {
        if (SilentFor is var silence && silence > _timings.SilenceLimit) Close(new TimeoutException($"Plus de nouvelles de l'autre PC depuis {silence.TotalSeconds:0} s."));
    }

    private void Heard() => Interlocked.Exchange(ref _lastReceived, Environment.TickCount64);

    private void ReadLoop()
    {
        byte[] header = new byte[5];
        try
        {
            while (IsOpen)
            {
                _stream.ReadExactly(header, 0, header.Length);
                int length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length is < 0 or > MaxFrame) throw new IOException("Message trop long.");
                byte[] payload = new byte[length];
                for (int read = 0; read < length;)
                {
                    int n = _stream.Read(payload, read, length - read);
                    if (n <= 0) throw new EndOfStreamException();
                    read += n;
                    Heard();
                }
                Heard();
                _dispatching = true;
                try
                {
                    Dispatch((Frame)header[4], payload);
                }
                finally
                {
                    Heard();
                    _dispatching = false;
                }
            }
        }
        catch (Exception e)
        {
            Close(e);
        }
    }

    private void Dispatch(Frame kind, byte[] payload)
    {
        switch (kind)
        {
            case Frame.Alive:
                break;
            case Frame.Message:
                Received?.Invoke(Message.Decode(payload));
                break;
            case Frame.Files:
                FilesReceived?.Invoke(ListEncoding.DecodeFiles(payload));
                break;
            case Frame.Directories:
                DirectoriesReceived?.Invoke(ListEncoding.DecodeDirectories(payload));
                break;
            case Frame.Skipped:
                SkippedReceived?.Invoke(ListEncoding.DecodeSkipped(payload));
                break;
            case Frame.Filler:
                CountFiller(payload.Length);
                break;
            default:
                throw new IOException("Message inconnu.");
        }
    }

    // ---- Mesure de la vitesse du réseau ----

    /// <summary>Envoie des données sans intérêt pendant un court instant ; l'autre PC répond avec la vitesse constatée.</summary>
    public bool SendFiller(TimeSpan duration)
    {
        byte[] noise = new byte[FillerSize];
        Random.Shared.NextBytes(noise);
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < duration)
            if (!Enqueue(Frame.Filler, noise, heavy: true)) return false;
        return Enqueue(Frame.Filler, [], heavy: true);
    }

    private void CountFiller(int length)
    {
        long now = Stopwatch.GetTimestamp();
        if (length == 0)
        {
            double seconds = Stopwatch.GetElapsedTime(_fillerStart, _fillerLast).TotalSeconds;
            Send(new SpeedTestResult(_fillerBytes > 0 && seconds > 0 ? _fillerBytes / seconds : 0));
            _fillerBytes = 0;
            _fillerStart = 0;
            return;
        }
        // Le premier morceau démarre le chronomètre et n'est pas compté.
        if (_fillerStart == 0) _fillerStart = now;
        else _fillerBytes += length;
        _fillerLast = now;
    }

    private void Close(Exception? cause)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        if (cause is not null) Log.Write("Liaison avec l'autre PC interrompue", cause);
        lock (_starting) _watchdog.Dispose();
        _stream.Dispose();
        _closing.Cancel();
        Closed?.Invoke(this);
    }

    public void Dispose() => Close(null);
}

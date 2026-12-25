using System.Collections.Concurrent;

namespace PcSwitch.Core.Engine;

/// <summary>
/// Réserve de tampons d'un bloc, réutilisés pendant tout le transfert. La mémoire consommée dépend
/// du nombre de flux, jamais de la taille des fichiers.
/// </summary>
internal sealed class BlockPool(int blockSize)
{
    /// <summary>Place en plus du bloc, pour les en-têtes et quelques petits fichiers.</summary>
    public const int Margin = 64 * 1024;

    private const int MaxKept = 24;
    private readonly ConcurrentBag<byte[]> _free = [];

    public int BufferSize { get; } = blockSize + Margin;

    public byte[] Rent() => _free.TryTake(out byte[]? buffer) ? buffer : GC.AllocateUninitializedArray<byte>(BufferSize);

    public void Return(byte[] buffer)
    {
        if (buffer.Length == BufferSize && _free.Count < MaxKept) _free.Add(buffer);
    }
}

namespace PcSwitch.Core.Engine;

/// <summary>Relie le moteur à des dossiers du même PC : mêmes échanges qu'en réseau, mais en mémoire.</summary>
public sealed class LocalLaneSource(SourceLaneServer server) : ILaneSource
{
    public Stream Open(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (near, far) = MemoryDuplex.Create();
        var thread = new Thread(() =>
        {
            try
            {
                server.Run(far, ct);
            }
            catch (IOException e)
            {
                Log.Write("Flux local", e);
            }
        }) { IsBackground = true, Name = "PC Switch - source locale" };
        thread.Start();
        return near;
    }

    public void SetTarget(int lanes) { }
}

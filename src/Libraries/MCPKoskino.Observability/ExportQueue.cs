using System.Threading.Channels;

namespace MCPKoskino.Observability;

// Each destination has an independent reader. Neither slow stdout nor a stalled collector
// can block requests or consume unbounded memory. Discard rather than retry stale events.
internal sealed class ExportQueue<T> : IDisposable
{
    private readonly Channel<T> channel = Channel.CreateBounded<T>(new BoundedChannelOptions(512)
    {
        SingleReader = true
    });
    private readonly Action<int> lost;
    private readonly Task worker;
    private long deadline = long.MaxValue;

    internal ExportQueue(Action<T[], int> export, int batchSize, Action<int> lost)
    {
        this.lost = lost;
        worker = Task.Run(async () =>
        {
            var batch = new T[batchSize];
            while (await channel.Reader.WaitToReadAsync())
            {
                var count = 0;
                while (count < batch.Length && channel.Reader.TryRead(out var item))
                    batch[count++] = item;
                try
                {
                    if (Environment.TickCount64 < Volatile.Read(ref deadline))
                        export(batch, count);
                    else
                        lost(count);
                }
                catch (Exception)
                {
                    // Exporter exceptions can contain collector credentials and raw network data.
                    lost(count);
                }
                Array.Clear(batch, 0, count);
            }
        });
    }

    internal void Write(T item)
    {
        if (!channel.Writer.TryWrite(item))
            lost(1);
    }

    public void Dispose()
    {
        Volatile.Write(ref deadline, Environment.TickCount64 + 1000);
        channel.Writer.TryComplete();
        worker.Wait(TimeSpan.FromSeconds(2));
    }
}

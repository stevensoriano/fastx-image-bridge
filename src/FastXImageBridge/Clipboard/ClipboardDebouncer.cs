namespace FastXImageBridge.Clipboard;

internal sealed class ClipboardDebouncer : IDisposable
{
    internal const int QuietPeriodMilliseconds = 100;

    private readonly System.Windows.Forms.Timer timer;
    private readonly Action callback;
    private bool disposed;

    internal ClipboardDebouncer(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        this.callback = callback;
        timer = new System.Windows.Forms.Timer
        {
            Interval = QuietPeriodMilliseconds,
        };
        timer.Tick += OnTick;
    }

    internal void Signal()
    {
        if (disposed)
        {
            return;
        }

        timer.Stop();
        timer.Start();
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        timer.Stop();
        timer.Tick -= OnTick;
        timer.Dispose();
    }

    private void OnTick(object? sender, EventArgs eventArgs)
    {
        timer.Stop();
        if (!disposed)
        {
            callback();
        }
    }
}

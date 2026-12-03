namespace InkvoltPrint.Core.Suite;

/// <summary>
/// Writes the settings file off the caller's thread (the UI thread, which saves on every choice): one write at a time, the newest
/// contents winning. A write asked for while another is on its way replaces any still waiting, so a burst of saves is at most two
/// writes and the file never goes back to older contents. <see cref="Flush"/> waits for everything asked for before it (exit,
/// signing out). A failed write is logged, never thrown: the file is a copy of what the app holds in memory.
/// </summary>
/// <param name="write">Puts the contents on disk (on a worker thread, never two at once).</param>
public sealed class StateFileWriter(Action<string> write, Action<string> log)
{
    private readonly Lock _gate = new();
    private string? _waiting;
    private bool _writing;
    private Task _running = Task.CompletedTask;

    /// <summary>Asks for <paramref name="contents"/> to be written; returns at once.</summary>
    public void Write(string contents)
    {
        lock (_gate)
        {
            _waiting = contents;
            if (_writing) return; // the write on its way takes it next
            _writing = true;
            _running = Task.Run(Drain);
        }
    }

    /// <summary>Waits until what was asked for so far is written (or failed), at most <paramref name="timeout"/>. False: still writing.</summary>
    public bool Flush(TimeSpan timeout)
    {
        Task running;
        lock (_gate) running = _running;
        return running.Wait(timeout);
    }

    private void Drain()
    {
        while (true)
        {
            string next;
            lock (_gate)
            {
                if (_waiting is null)
                {
                    _writing = false;
                    return;
                }
                next = _waiting;
                _waiting = null;
            }
            try
            {
                write(next);
            }
            catch (Exception ex)
            {
                log($"State not saved: {ex.Message}");
            }
        }
    }
}

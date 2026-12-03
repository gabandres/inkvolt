using InkvoltPrint.Core.Suite;

namespace InkvoltPrint.Tests;

/// <summary>
/// The settings file written off the UI thread (<see cref="StateFileWriter"/>): one write at a time, the newest contents winning,
/// everything asked for on disk after a flush, a failure logged and never thrown.
/// </summary>
public class StateFileWriterTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public void A_write_returns_before_the_file_is_written_and_a_flush_waits_for_it()
    {
        using var gate = new ManualResetEventSlim();
        var written = new List<string>();
        var writer = new StateFileWriter(text =>
        {
            gate.Wait(Limit);
            lock (written) written.Add(text);
        }, _ => { });

        writer.Write("a"); // the disk is slow: the caller (the UI thread) doesn't wait for it
        lock (written) Assert.Empty(written);
        gate.Set();

        Assert.True(writer.Flush(Limit));
        Assert.Equal(["a"], written);
    }

    [Fact]
    public void Writes_asked_for_while_one_is_on_its_way_are_one_write_of_the_newest()
    {
        using var first = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var written = new List<string>();
        var running = 0;
        var overlapped = false;
        var writer = new StateFileWriter(text =>
        {
            if (Interlocked.Increment(ref running) > 1) overlapped = true;
            first.Set();
            release.Wait(Limit);
            lock (written) written.Add(text);
            Interlocked.Decrement(ref running);
        }, _ => { });

        writer.Write("1");
        Assert.True(first.Wait(Limit)); // "1" is being written
        writer.Write("2");
        writer.Write("3");
        writer.Write("4");
        release.Set();

        Assert.True(writer.Flush(Limit));
        Assert.Equal(["1", "4"], written); // "2" and "3" were never the newest by the time the file was free
        Assert.False(overlapped);
    }

    [Fact]
    public void A_failed_write_is_logged_and_the_next_still_goes()
    {
        var logged = new List<string>();
        var written = new List<string>();
        var writer = new StateFileWriter(text =>
        {
            if (text == "bad") throw new IOException("disk full");
            written.Add(text);
        }, message => { lock (logged) logged.Add(message); });

        writer.Write("bad");
        Assert.True(writer.Flush(Limit));
        writer.Write("good");
        Assert.True(writer.Flush(Limit));

        Assert.Equal(["good"], written);
        Assert.Contains(logged, m => m.Contains("disk full", StringComparison.Ordinal));
    }

    [Fact]
    public void A_flush_with_nothing_asked_for_returns_at_once_and_one_too_slow_says_so()
    {
        Assert.True(new StateFileWriter(_ => { }, _ => { }).Flush(TimeSpan.Zero));

        using var never = new ManualResetEventSlim();
        var stuck = new StateFileWriter(_ => never.Wait(Limit), _ => { });
        stuck.Write("x");
        Assert.False(stuck.Flush(TimeSpan.FromMilliseconds(50))); // exit goes on: the file is a copy of what's in memory
        never.Set();
        Assert.True(stuck.Flush(Limit));
    }
}

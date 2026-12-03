using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Interop;
using System.Windows.Threading;
using InkvoltPrint.App.ViewModels;
using InkvoltPrint.Core.Imaging;

namespace InkvoltPrint.App;

/// <summary>
/// Unsaved scans survive a crash, a killed process or Windows signing out: every few seconds each printer's unsaved pages
/// are copied to disk in the background (<see cref="ScanRecoveryStore"/>; a page once, its review edits in the list), a
/// scan saved or cleared is forgotten, and a clean exit removes them all. Pages a run left are put back, as they were, in
/// the Scan tab of the printer they were scanned on once its scanner is there (another printer's after a minute when
/// that printer is no longer listed), with the printer shown.
/// </summary>
internal sealed class ScanKeeper : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3), WaitForPrinter = TimeSpan.FromMinutes(1);

    private readonly MainViewModel _vm;
    private readonly string _root;
    private readonly DispatcherTimer _timer;
    private readonly DateTime _started = DateTime.UtcNow;
    private readonly ConditionalWeakTable<ScanPageViewModel, string> _files = [];
    private readonly Dictionary<string, string> _kept = []; // printer id → what its list says, to write only changes
    private readonly List<LeftOverScan> _pending;
    private ScanRecoveryStore? _store;
    private Task _queue = Task.CompletedTask; // store work in order, off the UI thread
    private bool _ended;

    public ScanKeeper(MainViewModel vm, string root)
    {
        _vm = vm;
        _root = root;
        try
        {
            ScanRecoveryStore.DiscardEmpty(root);
            _pending = [.. ScanRecoveryStore.FindLeftOver(root)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Looking for unsaved scans failed: {ex.Message}");
            _pending = [];
        }
        if (_pending.Count > 0) Log.Write($"Unsaved scans left by an earlier run: {_pending.Count}");
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = Interval };
        _timer.Tick += (_, _) =>
        {
            RestorePending();
            Keep();
        };
        _timer.Start();
    }

    /// <summary>Copies what changed since the last pass. <paramref name="wait"/>: finish before returning.</summary>
    public void Keep(bool wait = false)
    {
        if (_ended) return;
        var listed = new HashSet<string>();
        foreach (var printer in _vm.Printers)
        {
            listed.Add(printer.Uuid);
            if (printer.Scan is not { HasUnsavedPages: true } scan)
            {
                if (_kept.Remove(printer.Uuid)) Forget(printer.Uuid);
                continue;
            }
            if (Write(printer, scan) is { } write) Enqueue(write);
        }
        foreach (var gone in _kept.Keys.Where(id => !listed.Contains(id)).ToList())
        {
            _kept.Remove(gone);
            Forget(gone);
        }
        if (wait) _queue.Wait(TimeSpan.FromSeconds(10));
    }

    /// <summary>The store work that writes a printer's unsaved scan as it is now; null when it hasn't changed since the last pass.</summary>
    private Action<ScanRecoveryStore>? Write(PrinterViewModel printer, ScanViewModel scan)
    {
        // The store writes each page its folder doesn't have, which is also every page again after a save forgot them all.
        var jpegs = new Dictionary<string, byte[]>();
        var pages = scan.Pages.Select(p =>
        {
            var name = _files.GetValue(p, _ => ScanRecoveryStore.NewPageName());
            jpegs[name] = p.Original;
            return new KeptPage(name, p.Dpi, p.Ocr, p.Edits.QuarterTurns, p.Edits.Deskew, p.Edits.Crop, p.IsSkipped, p.StartsFile, p.Edits.Filters, p.OcrLanguage, p.OneBit,
                p.Edits.Drop?.Hex);
        }).ToList();
        var says = string.Join("|", pages);
        if (_kept.TryGetValue(printer.Uuid, out var before) && before == says) return null;
        _kept[printer.Uuid] = says;
        var kept = new KeptScan(printer.Uuid, printer.Name, DateTime.UtcNow, pages);
        return store => store.Keep(kept, name => jpegs[name]);
    }

    private void Forget(string printerId) => Enqueue(store => store.Forget(printerId));

    /// <summary>
    /// Left-over scans go back into a Scan tab once one can take them (its scanner connected; not scanning, saving or clearing),
    /// never while a dialog is open: pages put back under a Save or Discard question would be saved as untouched or discarded.
    /// </summary>
    private void RestorePending()
    {
        if (_pending.Count == 0 || _restoring || ComponentDispatcher.IsThreadModal) return;
        if (_pending.FirstOrDefault(left => Target(left) is not null) is { } next) _ = RestoreAsync(next); // one at a time: the next tick takes the next
    }

    /// <summary>The printer whose Scan tab takes <paramref name="left"/>'s pages now; null: not yet.</summary>
    private PrinterViewModel? Target(LeftOverScan left)
    {
        var own = _vm.Printers.FirstOrDefault(p => p.Uuid == left.Scan.PrinterId);
        var target = own ?? (DateTime.UtcNow - _started > WaitForPrinter ? _vm.Printers.FirstOrDefault(p => p.Scan is not null) : null);
        return target?.Scan is { TakesRestoredPages: true } ? target : null;
    }

    private bool _restoring;

    /// <summary>
    /// The pages are read and decoded for their thumbnails on a worker (on the UI thread a feeder's worth held the window up for
    /// seconds as it started), then put back if a Scan tab still takes them; if none does by then (a scan started meanwhile, a
    /// dialog opened), a later tick tries again.
    /// </summary>
    private async Task RestoreAsync(LeftOverScan left)
    {
        _restoring = true;
        try
        {
            List<ScanPageViewModel> pages;
            try
            {
                pages = await Task.Run(() => left.Scan.Pages.Select(p => new ScanPageViewModel(File.ReadAllBytes(left.PagePath(p)), p)).ToList());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Write($"Unsaved scan couldn't be read back: {ex.Message}");
                _pending.Remove(left);
                return;
            }
            catch (Exception ex) // a page that can't be shown: not put back, and the copy stays for the next start
            {
                Log.Write($"Unsaved scan couldn't be put back: {ex}");
                _pending.Remove(left);
                return;
            }
            if (_ended || ComponentDispatcher.IsThreadModal || Target(left) is not { Scan: { } scan } target) return;
            try
            {
                scan.Restore(pages);
            }
            catch (Exception ex) // not put back: the copy stays for the next start
            {
                Log.Write($"Unsaved scan couldn't be put back: {ex}");
                _pending.Remove(left);
                return;
            }
            _pending.Remove(left);
            _vm.ShowPrinter(target);
            target.SelectedSection = PrinterViewModel.ScanSection;
            Log.Write($"Restored {pages.Count} unsaved scanned pages");
            // This run keeps its own copy first, so a crash right now still finds the pages; one that couldn't be written
            // (the store threw) leaves the old copy for the next start.
            var write = Write(target, scan);
            Enqueue(store =>
            {
                write?.Invoke(store);
                ScanRecoveryStore.Remove(left);
            });
        }
        finally
        {
            _restoring = false;
        }
    }

    private void Enqueue(Action<ScanRecoveryStore> work)
    {
        _queue = _queue.ContinueWith(_ =>
        {
            try
            {
                _store ??= ScanRecoveryStore.Start(_root);
                work(_store);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Write($"Keeping unsaved scans on disk failed: {ex.Message}");
            }
        }, TaskScheduler.Default);
    }

    /// <summary>Windows is signing out: the scans are written now and stay for the next start, unasked.</summary>
    public void KeepForNextStart()
    {
        if (_ended) return;
        Keep(wait: true);
        _ended = true;
        _timer.Stop();
        _queue.Wait(TimeSpan.FromSeconds(10));
        _store?.KeepForNextStart();
    }

    /// <summary>A clean exit: scans were saved, or the user chose to close without them.</summary>
    public void Dispose()
    {
        if (_ended) return;
        _ended = true;
        _timer.Stop();
        _queue.Wait(TimeSpan.FromSeconds(10));
        _store?.Dispose();
    }
}

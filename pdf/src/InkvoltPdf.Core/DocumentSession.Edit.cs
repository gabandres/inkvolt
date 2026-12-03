namespace InkvoltPdf.Core;

/// <summary>How an edit transaction ended (see <see cref="DocumentSession.EditAsync"/>).</summary>
public enum EditOutcome
{
    /// <summary>Committed as one undo step.</summary>
    Done,
    /// <summary>The edit returned the bytes it was given: nothing to commit, no undo step.</summary>
    NoChange,
    /// <summary>Another edit (or its questions) holds the document: try again once it is done.</summary>
    Busy,
    /// <summary>The user said no to a question (password, signatures), or cancelled a long edit: nothing changed.</summary>
    Declined,
    /// <summary>The edit threw (see <see cref="EditResult.Error"/>), the document isn't a PDF, or it was closed meanwhile.</summary>
    Failed,
}

/// <summary>What <see cref="DocumentSession.EditAsync"/> did.</summary>
/// <param name="StepId">The undo step a <see cref="EditOutcome.Done"/> edit made (compare with <see cref="DocumentSession.UndoStepId"/>).</param>
/// <param name="RemovedItemKept">See <see cref="SignedEditReport.RemovedItemKept"/>: the removed item can still be recovered from the signed revision.</param>
/// <param name="Error">Why a <see cref="EditOutcome.Failed"/> edit failed, when it threw.</param>
public readonly record struct EditResult(EditOutcome Outcome, long StepId = 0, bool RemovedItemKept = false, Exception? Error = null);

/// <summary>One edit for <see cref="DocumentSession.EditAsync"/>.</summary>
public sealed record EditRequest
{
    /// <param name="label">Names the undo step ("Rotate pages"), and the questions asked about it.</param>
    /// <param name="edit">The edited bytes from the document's bytes and password; runs on a worker thread, and again after
    /// a question was answered (a password, a rewrite allowed). Returning the same array means nothing changed. What it
    /// changed is <see cref="Change"/>.</param>
    public EditRequest(string label, Func<byte[], string?, byte[]> edit)
    {
        Label = label;
        _bytes = edit;
    }

    /// <summary>An edit that says what it changed as it runs (the pages it found it had to touch, say): <see cref="Change"/> isn't used.</summary>
    /// <param name="edit">As the constructor's, with what it changed.</param>
    public static EditRequest Saying(string label, Func<byte[], string?, Edited> edit) => new(label, edit);

    private EditRequest(string label, Func<byte[], string?, Edited> edit)
    {
        Label = label;
        _edited = edit;
    }

    private readonly Func<byte[], string?, byte[]>? _bytes;
    private readonly Func<byte[], string?, Edited>? _edited;

    public string Label { get; init; }

    /// <summary>Runs the edit (see the constructors): its bytes and what it changed.</summary>
    internal Edited Run(byte[] data, string? password) => _edited is { } edited ? edited(data, password) : new Edited(_bytes!(data, password), Change);

    /// <summary>
    /// What an edit given as bytes changes (<see cref="DocumentChange"/>): kept with its undo step and told to
    /// <see cref="DocumentSession.ContentChanged"/>'s handlers, which reload only that (<see cref="ContentRefresh"/>).
    /// Unless the edit's kind declares it, everything.
    /// </summary>
    public DocumentChange Change { get; init; } = DocumentChange.Everything;

    /// <summary>The caller already told the user the edit breaks the signatures (redaction): don't ask again.</summary>
    public bool SignaturesWarned { get; init; }

    /// <summary>The edit changes the protection (protect, unprotect): the passwords that open the result.</summary>
    public (string? Password, string? OpenPassword)? NewPasswords { get; init; }
}

/// <summary>The open password an edit of an AES-256 document needs, or the choice to save it without one.</summary>
public sealed record OpenPasswordAnswer(string? Password, bool DropIt);

/// <summary>
/// The questions an edit transaction asks the user. Each is asked on the thread that called
/// <see cref="DocumentSession.EditAsync"/>, at most once per answer it needs; a "no" (false, null) declines the edit.
/// The app's adapter shows dialogs; tests answer from a script.
/// </summary>
public interface IEditPrompts
{
    /// <summary>Before the first edit of an encrypted signed document (always rewritten): any change invalidates its signatures.</summary>
    bool ConfirmSignedEdit();

    /// <summary>An AES-256 document opened with its permissions password: its open password (checked against
    /// <paramref name="data"/>), or the choice to save without one. Null declines.</summary>
    OpenPasswordAnswer? AskOpenPassword(byte[] data);

    /// <summary>The document opened for viewing without its permissions (owner) password: ask for it.
    /// <paramref name="wrong"/>: the one tried was wrong. Null declines.</summary>
    string? AskOwnerPassword(bool wrong);

    /// <summary>The edit can't be appended to the signed file: saving it rewrites the file and invalidates
    /// <paramref name="signatures"/> signatures. <paramref name="reason"/> says why, for the log.</summary>
    bool ConfirmSignatureRewrite(string label, int signatures, string reason);

    /// <summary>The edit alters what intact signatures signed (they would show as invalid afterwards).</summary>
    bool ConfirmBreakingEdit(string label, IReadOnlyList<SignatureInfo> broken);
}

/// <summary>Why <see cref="DocumentSession.ContentChanged"/> was raised.</summary>
public enum ContentChange
{
    Edit,
    Undo,
    Redo,
    Reload,
}

/// <param name="change">Why.</param>
/// <param name="what">What changed: the edit's declared change, undone or redone the same; everything for a reload.</param>
public sealed class ContentChangedEventArgs(ContentChange change, DocumentChange what) : EventArgs
{
    public ContentChange Change { get; } = change;

    /// <summary>What changed in the document (<see cref="DocumentChange"/>).</summary>
    public DocumentChange What { get; } = what;

    /// <summary>What each view of the document reloads (<see cref="ContentRefresh.For"/>).</summary>
    public Refresh Refresh { get; } = ContentRefresh.For(what);

    /// <summary>The pages are as they were (count, order, sizes): the page views keep their layout, an open field editor can stay.</summary>
    public bool SamePages => !What.Has(DocumentParts.PageStructure);

    /// <summary>Undo or redo: the same page positions may now hold different pages.</summary>
    public bool SteppedHistory => Change is ContentChange.Undo or ContentChange.Redo;
}

public sealed partial class DocumentSession
{
    private bool _editing;
    private bool _signedEditAccepted;

    /// <summary>
    /// The document had valid-looking signatures when it was opened (or last reloaded). Set by whoever verified them
    /// (verifying takes a while, so it isn't done here); edits then check which signatures they would break.
    /// </summary>
    public bool SignedOnOpen { get; set; }

    /// <summary>
    /// The pages the document's view shows and the scale it draws them at (the app's page view; null: none). An edit's,
    /// undo's or redo's engine asks for their checks before it is shown (<see cref="PdfEngine.CheckShown"/>).
    /// </summary>
    public Func<(IReadOnlyList<int> Pages, ViewScale View)?>? Shown { get; set; }

    /// <summary>An edit is running (its questions included): another one now returns <see cref="EditOutcome.Busy"/>.</summary>
    public bool IsEditing => _editing;

    /// <summary>
    /// Edits of a signed document are appended after the signed bytes (incremental update), which keeps the signatures
    /// valid. An encrypted signed document is always rewritten: that is said once, before its first edit. Any other edit
    /// that can't be appended stops with <see cref="SignaturesWouldBreakException"/> and asks before it is redone as a
    /// rewrite. Redaction warns on its own (<see cref="EditRequest.SignaturesWarned"/>).
    /// </summary>
    private bool NeedsSignedWarning => SignedOnOpen && !_signedEditAccepted && Engine.IsEncrypted;

    /// <summary>
    /// The edit transaction: runs <paramref name="request"/>'s edit on a worker thread and commits it as one undo step.
    /// On the way it keeps an encrypted document's protection (<see cref="KeptProtection"/>) and a signed document's
    /// signatures where it can (<see cref="SignedEdits"/>), asking <paramref name="prompts"/> what only the user can
    /// answer: the permissions or open password an edit needs (then the same edit runs again with it), whether to rewrite
    /// a signed file, whether to break signatures. A password that worked is used for later edits too.
    /// Never throws for a failed edit: see <see cref="EditResult.Error"/>.
    /// </summary>
    /// <param name="working">Called once the up-front question (a signed encrypted file) is answered and the edit starts:
    /// the app shows its progress from then on.</param>
    public async Task<EditResult> EditAsync(EditRequest request, IEditPrompts prompts, Action? working = null)
    {
        if (!IsPdf || _disposed) return new(EditOutcome.Failed);
        if (_editing) return new(EditOutcome.Busy);
        _editing = true;
        PageChecks.Prestart(); // the new bytes' pages are checked as the edit commits: a check process ready for them
        try
        {
            if (NeedsSignedWarning)
            {
                if (!prompts.ConfirmSignedEdit()) return new(EditOutcome.Declined);
                _signedEditAccepted = true;
                if (_disposed) return new(EditOutcome.Failed);
            }
            working?.Invoke();
            return await RunEdit(request, prompts);
        }
        finally
        {
            _editing = false;
        }
    }

    private async Task<EditResult> RunEdit(EditRequest request, IEditPrompts prompts)
    {
        var label = request.Label;
        PdfEngine? engine = null; // the result's, opened on the edit's worker; disposed unless committed
        try
        {
            var data = Data;
            var password = Password;
            byte[] result;
            SignedEditReport report;
            var declared = DocumentChange.Everything;
            var rewrite = _signedEditAccepted; // already accepted that edits break the signatures (encrypted signed file)
            // An encrypted document keeps its protection through the edit; AES-256 opened with the owner password needs
            // its open password for that (asked once, see KeptProtection).
            var openPassword = OpenPassword;
            var dropOpenPassword = false;
            while (true)
            {
                try
                {
                    var (allowRewrite, open, drop, pw) = (rewrite, openPassword, dropOpenPassword, password);
                    // The engine on the result is opened (its page sizes read) on the same worker: the UI thread only swaps it in.
                    var enginePassword = request.NewPasswords is { } given ? given.Password : pw;
                    var current = Engine;
                    var shown = Shown?.Invoke();
                    var change = DocumentChange.Everything;
                    (result, report, engine) = await Task.Run(() =>
                    {
                        var (edited, said) = KeptProtection.Run(open, drop, () => SignedEdits.Run(() =>
                        {
                            var run = request.Run(data, pw);
                            change = run.Change;
                            return run.Data;
                        }, allowRewrite));
                        if (ReferenceEquals(edited, data)) return (edited, said, (PdfEngine?)null);
                        // Pages kept as they were: their sizes are taken from the engine shown, each read again as it loads.
                        var opened = PdfEngine.Open(edited, FileType, enginePassword, change.Has(DocumentParts.PageStructure) ? null : current);
                        if (shown is { } s) opened.CheckShown(s.Pages, change, s.View); // checked while the edit is committed
                        return (edited, said, opened);
                    });
                    // A protection change is one too, whatever the edit said (the passwords that open the result differ).
                    declared = request.NewPasswords is null ? change : change.With(DocumentChange.Of(DocumentParts.Protection, []));
                    break;
                }
                catch (OpenPasswordUnknownException) when (!_disposed)
                {
                    switch (prompts.AskOpenPassword(data))
                    {
                        case null:
                            return new(EditOutcome.Declined);
                        case { DropIt: true }:
                            dropOpenPassword = true;
                            break;
                        case { Password: var given }:
                            openPassword = given;
                            break;
                    }
                }
                catch (OwnerPasswordRequiredException ex) when (!_disposed)
                {
                    // Opened for viewing without the permissions password: ask for it and try the same edit again.
                    if (prompts.AskOwnerPassword(ex.WrongPassword) is not { } owner) return new(EditOutcome.Declined);
                    password = owner;
                }
                catch (SignaturesWouldBreakException ex) when (!_disposed && !rewrite)
                {
                    // The edit can't be appended to the signed file: say so before anything is committed, then redo it as a rewrite.
                    if (!prompts.ConfirmSignatureRewrite(label, ex.SignatureCount, ex.Reason)) return new(EditOutcome.Declined);
                    rewrite = true;
                }
            }
            if (_disposed) return new(EditOutcome.Failed);
            if (password is not null && password != Password) UsePassword(password); // only once it worked
            if (openPassword != OpenPassword) UseOpenPassword(openPassword);
            if (ReferenceEquals(result, data)) return new(EditOutcome.NoChange);
            // Signed document: an edit a signature doesn't allow (a page change, or one that couldn't be appended and
            // rewrites the file) shows that signature as invalid from then on. Say so before it happens.
            if (SignedOnOpen && !request.SignaturesWarned && !rewrite)
            {
                var pw = password;
                var broken = await Task.Run(() => Signatures.BrokenByEdits(Signatures.Verify(data, pw, null, RepairedLength), result, pw));
                if (_disposed) return new(EditOutcome.Failed);
                if (broken.Count > 0 && !prompts.ConfirmBreakingEdit(label, broken)) return new(EditOutcome.Declined);
            }
            var committed = engine;
            engine = null; // the session's from here on
            var id = request.NewPasswords is { } np
                ? Commit(result, label, np.Password, np.OpenPassword, declared, committed)
                : Commit(result, label, Password, dropOpenPassword ? null : OpenPassword, declared, committed);
            return new(EditOutcome.Done, id, report.RemovedItemKept);
        }
        catch (OperationCanceledException)
        {
            return new(EditOutcome.Declined); // the user cancelled a long edit (e.g. text recognition): nothing changed
        }
        catch (Exception ex) // the caller reports it; never lose it
        {
            return new(EditOutcome.Failed, Error: ex);
        }
        finally
        {
            engine?.Dispose(); // opened for an edit that wasn't committed
        }
    }
}

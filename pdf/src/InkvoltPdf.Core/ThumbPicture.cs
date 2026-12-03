namespace InkvoltPdf.Core;

/// <summary>What a page thumbnail does after a change to the document (<see cref="ThumbPicture.Changed"/>).</summary>
public enum ThumbStep
{
    /// <summary>Its picture is the document's still.</summary>
    None,
    /// <summary>Ask for its picture now (the old one shows until the new one lands).</summary>
    Ask,
    /// <summary>No picture: tell a list item showing it, which then asks (<see cref="ThumbPicture.Shown"/>).</summary>
    Notify,
}

/// <summary>
/// When a page thumbnail asks for its picture. A list item reading it asks once; a change that draws its page anew makes the
/// picture it shows old, and it keeps asking at each change until a new one lands: the next change clears the render queue,
/// so the job asked for may never come back. A render that failed is asked again once at once when an old picture shows,
/// otherwise when a list item binds to it again (never a retry loop).
/// </summary>
public sealed class ThumbPicture
{
    private bool _requested, _hasPicture, _old, _retried;

    /// <summary>A list item reads the picture: true when it should be asked for now.</summary>
    public bool Shown()
    {
        if (_requested) return false;
        _requested = true;
        return true;
    }

    /// <summary>The picture asked for landed: it is the document's.</summary>
    public void Landed()
    {
        _requested = _hasPicture = true;
        _old = _retried = false;
    }

    /// <summary>The picture was dropped (too many kept): asked again when a list item binds to it.</summary>
    public void Released() => _requested = _hasPicture = _old = _retried = false;

    /// <summary>The render failed or was interrupted: true when a list item showing it should be told now (it then asks again).</summary>
    public bool Failed()
    {
        _requested = false;
        if (!_old || _retried) return false;
        _retried = true;
        return true;
    }

    /// <summary>The document changed; <paramref name="drawnAnew"/>: the change drew this page anew.</summary>
    public ThumbStep Changed(bool drawnAnew)
    {
        if (!_hasPicture)
        {
            _requested = false;
            return ThumbStep.Notify;
        }
        if (drawnAnew) _old = true;
        if (!_old) return ThumbStep.None;
        _requested = true;
        _retried = false;
        return ThumbStep.Ask;
    }
}

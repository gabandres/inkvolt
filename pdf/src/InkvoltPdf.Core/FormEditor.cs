using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace InkvoltPdf.Core;

public enum FormFieldKind { Text, CheckBox, Radio, Choice, PushButton, Signature }

/// <summary>One clickable widget of a form field, positioned in page space (points, top-left origin, rotation applied).</summary>
/// <param name="Options">Choice fields: the export values (what goes into the value).</param>
/// <param name="TabOrder">Position of the widget in fill order (0-based, across the document); the list from
/// <see cref="FormEditor.Read"/> is sorted by it.</param>
/// <param name="OptionLabels">Choice fields: the display text of each option, parallel to <paramref name="Options"/>.</param>
/// <param name="MultiSelect">List box allowing several selections; its value is the selected export values joined by '\n'.</param>
/// <param name="NoToggleToOff">Radio group that can't be switched back to "nothing selected".</param>
/// <param name="Password">Text field whose value should be masked.</param>
/// <param name="DisplayValue">The value as the field's format script shows it ("$1,234.50"), or null when it has none.</param>
/// <param name="Calculated">The field's value is computed from other fields (filled in by <see cref="FormEditor.SetValues"/>).</param>
/// <param name="Signed">Signature field whose /V holds a signature dictionary.</param>
/// <param name="Triggers">Which actions the widget (or its field) carries: mouse, focus and keystroke triggers.</param>
/// <param name="AnnotIndex">Position of the widget in its page's /Annots (identifies it for <see cref="FormEditor.RunAction"/>).</param>
public sealed record FormWidget(
    string FieldName,
    FormFieldKind Kind,
    int PageIndex,
    RectD Rect,
    string? OnState,
    bool Multiline,
    bool ReadOnly,
    bool Editable,
    int MaxLength,
    IReadOnlyList<string> Options,
    string Value,
    int TabOrder,
    IReadOnlyList<string>? OptionLabels = null,
    bool MultiSelect = false,
    bool NoToggleToOff = false,
    bool Password = false,
    string? DisplayValue = null,
    bool Calculated = false,
    bool Signed = false,
    FormTriggers Triggers = FormTriggers.None,
    int AnnotIndex = -1)
{
    /// <summary>
    /// What tells this widget apart across reads of the document (<see cref="WidgetKey"/>). Compare widgets by it, never
    /// with == (which compares every field, the rect exactly).
    /// </summary>
    public WidgetKey Key => new(PageIndex, FieldName, ReadingOrder.Hundredths(Rect.X), ReadingOrder.Hundredths(Rect.Y),
        ReadingOrder.Hundredths(Rect.Width), ReadingOrder.Hundredths(Rect.Height));
}

/// <summary>
/// A widget as another read of the document has it: the same field on the same page in the same place, to a hundredth of
/// a point (<see cref="ReadingOrder.Hundredths"/>). Filling saves the file again, and the numbers it writes back can lose
/// their last digits (a rect's 106.456001 comes back as 106.456; a page 841.90002 high as 841.9, moving every place
/// measured from the top).
/// </summary>
public readonly record struct WidgetKey(int Page, string Name, long X, long Y, long Width, long Height);

/// <summary>
/// The natural reading order of things on a page (fields, links): rows a few points high, top to bottom, then left to
/// right. Coordinates are taken to a hundredth of a point first (<see cref="Hundredths"/>), so a value that lost its last
/// digits in a save stays in its row (15.00001 and 15 were rows apart: 6-point rows meet at 15).
/// </summary>
public static class ReadingOrder
{
    /// <summary>
    /// <paramref name="v"/> in whole hundredths of a point, its edges three quarters of the way between two (at …0075),
    /// never at a midpoint: a value saved with three decimals or fewer is at least 0.0005 from an edge, far more than a save
    /// changes it (106.455001 and 106.45499, either side of the midpoint 106.455, rounded to 106.46 and 106.45). Equal
    /// keys, so a set or dictionary of them finds a widget; a tolerance (|Δ| ≤ 0.01) can't be hashed or chained.
    /// </summary>
    public static long Hundredths(double v) => double.IsFinite(v) ? (long)Math.Floor(Math.Clamp(v, -1e12, 1e12) * 100 + 0.25) : 0;

    /// <summary>
    /// The 6-point band <paramref name="v"/> (a distance from the top, or from the left for columns) is in: bands meet at
    /// 3, 9, 15… in whole hundredths (<see cref="Hundredths"/>), so their edges are …0075 too, never a midpoint.
    /// </summary>
    public static double Band(double v) => Math.Floor((Hundredths(v) + 300) / 600.0);

    /// <summary>The sort key of a rect in reading order: its row, then where it starts.</summary>
    public static (double Row, double X) Key(RectD r) => (Band(r.Y), Hundredths(r.X));
}

/// <summary>A value a field's keystroke or validate script refused, and the message it gave (or a generic one).</summary>
public sealed record FieldRejection(string FieldName, string Message);

/// <summary>
/// What <see cref="FormEditor.Fill"/> did: the new document, the values the form's scripts refused (those fields kept
/// their old value), app.alert messages raised by the scripts, and script log lines (console.println, errors).
/// </summary>
/// <param name="FocusField">A script asked to move the focus to this field (field.setFocus).</param>
public sealed record FormFillResult(byte[] Data, IReadOnlyList<FieldRejection> Rejected, IReadOnlyList<string> Alerts, IReadOnlyList<string> Log, string? FocusField = null)
{
    /// <summary>What the fill changed: field values on the pages of the widgets it wrote (any page when a script changed more).</summary>
    public DocumentChange Change { get; init; } = DocumentChange.FieldValues();

    /// <summary>The bytes and the change, for an edit transaction (<see cref="EditRequest"/>).</summary>
    public Edited Edited => new(Data, Change);
}

/// <summary>
/// Reads and fills AcroForm fields (text, check boxes, radio buttons, combo/list boxes). Values are written in place,
/// and every text/choice widget that changes gets a freshly generated appearance stream (fonts from the form's /DR,
/// or an embedded Unicode font for other scripts), so viewers that ignore NeedAppearances (Preview, iOS, print
/// pipelines) still show the values; NeedAppearances is set too. The form's JavaScript (keystroke, validate, calculate
/// and format actions, plus document-level scripts) runs in a sandbox (see <see cref="JsFormHost"/>), with the parsed
/// <see cref="FormScripts"/> fast paths as fallback. Hybrid AcroForm+XFA forms lose their XFA when filled; XFA-only forms
/// (no AcroForm widgets) are not fillable: check <see cref="HasXfa"/>.
/// </summary>
public static partial class FormEditor
{
    private const int FfReadOnly = 1, FfRequired = 2, FfMultiline = 1 << 12, FfPassword = 1 << 13, FfNoToggleToOff = 1 << 14, FfRadio = 1 << 15,
        FfPushButton = 1 << 16, FfCombo = 1 << 17, FfEdit = 1 << 18, FfMultiSelect = 1 << 21, FfComb = 1 << 24, FfRadiosInUnison = 1 << 25;
    private const int AnnotHidden = 2, AnnotPrint = 4, AnnotNoView = 32, AnnotReadOnly = 64;

    internal sealed record Field(PdfDictionary Dict, string Name, string Type, int Flags, List<PdfDictionary> Widgets);

    public static IReadOnlyList<FormWidget> Read(byte[] data, string? password)
    {
        using var doc = Open(data, password, PdfDocumentOpenMode.Import);
        return ReadWidgets(doc);
    }

    /// <summary>
    /// Whether the document carries an XFA form, and whether it is XFA-only (no AcroForm widgets to fill, or a dynamic
    /// form that needs an XFA renderer): such forms can't be filled here.
    /// </summary>
    public static (bool HasXfa, bool XfaOnly) HasXfa(byte[] data, string? password)
    {
        using var doc = Open(data, password, PdfDocumentOpenMode.Import);
        return HasXfa(doc);
    }

    /// <summary>The same, of a document read for import (one read shared by several readers: <see cref="DocumentReads"/>).</summary>
    internal static (bool HasXfa, bool XfaOnly) HasXfa(PdfDocument doc)
    {
        var catalog = doc.Internals.Catalog;
        var acro = PdfObj.Dict(catalog.Elements["/AcroForm"]);
        if (acro?.Elements.ContainsKey("/XFA") != true) return (false, false);
        var dynamic = PdfObj.Resolve(catalog.Elements["/NeedsRendering"]) is PdfBoolean { Value: true };
        var fields = new List<Field>();
        Collect(doc, acro, fields);
        var hasWidgets = fields.Any(f => f.Widgets.Count > 0);
        return (true, dynamic || !hasWidgets);
    }

    /// <summary>
    /// Sets field values by full field name. Check boxes take "On"/"Off" (or their export value); radio groups take the
    /// chosen state; choice fields take an export value (or its display text); multi-select list boxes take the selected
    /// export values joined by '\n'. Afterwards the form's calculations run (in /CO order) and their results are written.
    /// </summary>
    public static byte[] SetValues(byte[] data, string? password, IReadOnlyDictionary<string, string> values) =>
        Fill(data, password, values).Data;

    /// <summary>
    /// <see cref="SetValues"/> that runs the form's JavaScript and reports what it said: each text/choice value first
    /// goes through the field's keystroke (commit) and validate scripts, which may reject it (the field keeps its old
    /// value; see <see cref="FormFillResult.Rejected"/>) or adjust it; then the calculate scripts run in /CO order and
    /// format scripts produce the appearances. app.alert texts come back in <see cref="FormFillResult.Alerts"/>. When
    /// every value was rejected and nothing else changed, <see cref="FormFillResult.Data"/> is <paramref name="data"/>
    /// itself.
    /// </summary>
    public static FormFillResult Fill(byte[] data, string? password, IReadOnlyDictionary<string, string> values) => Fill(data, password, values, null);

    /// <summary>
    /// <see cref="Fill(byte[], string?, IReadOnlyDictionary{string, string})"/> with a UI host: app.alert and app.response
    /// become modal dialogs (rate-limited), and outward actions the scripts take (submitForm, launchURL, mailDoc...) go
    /// through <paramref name="host"/>, which asks the user first.
    /// </summary>
    public static FormFillResult Fill(byte[] data, string? password, IReadOnlyDictionary<string, string> values, IFormActionHost? host)
    {
        using var doc = Open(data, password, PdfDocumentOpenMode.Modify);
        var acro = PdfObj.Dict(doc.Internals.Catalog.Elements["/AcroForm"]);
        var fields = new List<Field>();
        Collect(doc, acro, fields);
        if (fields.Count == 0) throw new InvalidOperationException(PdfStrings.Form_NoFillableForm);
        // Widgets without an appearance of their own are drawn from the form's state (its fonts, its field list, whether it
        // asks for appearances), which a fill can change: their pages may draw differently too (see the Change below).
        var bare = fields.SelectMany(f => f.Widgets).Where(w => PdfObj.Dict(w.Elements["/AP"])?.Elements["/N"] is null).ToList();
        var askedBefore = PdfObj.Resolve(acro?.Elements["/NeedAppearances"]) is PdfBoolean { Value: true };
        var runner = new FormActionRunner(doc, acro, fields, host, data);
        var js = runner.Js;
        var rejected = new List<FieldRejection>();
        var alerts = new List<string>();

        var dirty = new List<Field>();
        var changed = false;
        foreach (var f in fields)
        {
            if (!values.TryGetValue(f.Name, out var value) || (f.Flags & FfReadOnly) != 0) continue;
            if (f.Type is "/Tx" or "/Ch" && value != ValueOf(f.Dict, f.Type))
            {
                if (Commit(js, f, value, alerts) is { } verdict)
                {
                    if (verdict.Rejection is { } why)
                    {
                        rejected.Add(new FieldRejection(f.Name, why));
                        continue;
                    }
                    value = verdict.Value;
                }
            }
            changed = true;
            switch (f.Type)
            {
                case "/Tx":
                    f.Dict.Elements["/V"] = PdfObj.MakeString(value);
                    f.Dict.Elements.Remove("/RV"); // rich text would override the plain value in Acrobat
                    dirty.Add(f);
                    break;
                case "/Ch":
                    SetChoice(doc, f, value);
                    dirty.Add(f);
                    break;
                case "/Btn" when (f.Flags & FfPushButton) == 0:
                    SetButton(f, value);
                    dirty.Add(f);
                    break;
            }
        }
        if (!changed && rejected.Count > 0 && js.Touched.Count == 0 && !runner.Changed)
        {
            runner.RunDeferred(data);
            return new FormFillResult(data, rejected, [.. runner.Notices, .. alerts], js.Log, runner.FocusField) { Change = DocumentChange.Nothing };
        }

        // A hybrid form's XFA would keep showing the old values in Acrobat; the AcroForm is now the truth.
        acro?.Elements.Remove("/XFA");

        foreach (var f in Calculate(doc, acro, fields, js, alerts))
            if (!dirty.Contains(f)) dirty.Add(f);
        foreach (var f in js.Touched)
            if (!dirty.Contains(f)) dirty.Add(f);

        FinishAppearances(doc, acro, fields, dirty, js);
        // The pages that may draw differently: those of the widgets written, of every widget when the form asked viewers to
        // make the appearances (before, when each is made again, or after, when viewers make them all), and of the widgets
        // drawn from the form's state. A script that changed more than values (a field hidden, a reset): any page.
        var askedAfter = PdfObj.Resolve(acro?.Elements["/NeedAppearances"]) is PdfBoolean { Value: true };
        var drawn = askedBefore || askedAfter ? fields.SelectMany(f => f.Widgets) : dirty.SelectMany(f => f.Widgets).Concat(bare);
        var change = DocumentChange.FieldValues(runner.Changed ? null : WidgetPages(doc, drawn));
        var saved = PdfObj.Save(doc);
        runner.RunDeferred(saved);
        return new FormFillResult(saved, rejected, [.. runner.Notices, .. alerts], js.Log, runner.FocusField) { Change = change };
    }

    /// <summary>The pages <paramref name="widgets"/> are on (through the pages' /Annots); null when one isn't on any page's list.</summary>
    internal static IEnumerable<int>? WidgetPages(PdfDocument doc, IEnumerable<PdfDictionary> widgets)
    {
        var wanted = new HashSet<PdfDictionary>(widgets, ReferenceEqualityComparer.Instance);
        if (wanted.Count == 0) return [];
        var pages = new SortedSet<int>();
        var found = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        for (var p = 0; p < doc.PageCount; p++)
        {
            if (PdfObj.Array(doc.Pages[p].Elements["/Annots"]) is not { } annots) continue;
            foreach (var a in annots.Elements.Select(PdfObj.Dict).OfType<PdfDictionary>())
                if (wanted.Contains(a))
                {
                    pages.Add(p);
                    found.Add(a);
                }
        }
        return found.Count == wanted.Count ? pages : null;
    }

    /// <summary>
    /// The keystroke (commit) and validate scripts of a text/choice field for a new value: null when the field has none
    /// (or they couldn't run), else the value to store (keystroke scripts may rewrite it) or why it was refused.
    /// </summary>
    private static (string Value, string? Rejection)? Commit(JsFormHost js, Field f, string value, List<string> alerts)
    {
        var ran = false;
        foreach (var (key, name) in new[] { ("/K", "Keystroke"), ("/V", "Validate") })
        {
            if (ActionScript(f, key) is not { } script || js.Run(name, f, script, value, willCommit: true) is not { } r) continue;
            ran = true;
            if (!r.Rc)
            {
                // A message the user already saw in a dialog isn't repeated (empty reason).
                var why = r.Alerts.Count > 0 ? string.Join("\n", r.Alerts) : r.Shown > 0 ? "" : Loc.Format(PdfStrings.Form_ValueNotValid, f.Name);
                return (value, why);
            }
            alerts.AddRange(r.Alerts);
            if (key == "/K" && r.Value is { } adjusted) value = adjusted;
        }
        return ran ? (value, null) : null;
    }

    private static void SetChoice(PdfDocument doc, Field f, string value)
    {
        var (exports, labels) = ReadOptions(Inherited(f.Dict, "/Opt"));
        var multi = (f.Flags & FfMultiSelect) != 0;
        var parts = multi ? value.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList() : value.Length == 0 ? [] : [value];
        // Accept display text too: map it to its export value.
        for (var i = 0; i < parts.Count; i++)
            if (!exports.Contains(parts[i]) && labels.IndexOf(parts[i]) is var li and >= 0) parts[i] = exports[li];
        if (!multi && parts.Count > 1) parts = [parts[0]];
        parts = [.. parts.Distinct().OrderBy(p => exports.IndexOf(p) is var i and >= 0 ? i : int.MaxValue)]; // option order

        if (parts.Count == 0) f.Dict.Elements.Remove("/V");
        else if (parts.Count == 1) f.Dict.Elements["/V"] = PdfObj.MakeString(parts[0]);
        else f.Dict.Elements["/V"] = new PdfArray(doc, [.. parts.Select(p => (PdfItem)PdfObj.MakeString(p))]);

        var indices = parts.Select(p => exports.IndexOf(p)).Where(i => i >= 0).Distinct().Order().ToList();
        if (indices.Count > 0 && indices.Count == parts.Count)
            f.Dict.Elements["/I"] = new PdfArray(doc, [.. indices.Select(i => (PdfItem)new PdfInteger(i))]);
        else f.Dict.Elements.Remove("/I"); // selected indices would contradict a custom value

        // Widgets that carry their own /I or /V (pdflib writes them) would keep showing the old choice in pdf.js: they
        // inherit the field's instead.
        foreach (var w in f.Widgets)
            if (!ReferenceEquals(w, f.Dict))
            {
                w.Elements.Remove("/I");
                w.Elements.Remove("/V");
            }
    }

    /// <summary>
    /// A check box / radio field's /Opt: the export value of each widget, by its position among the field's widgets
    /// (Acrobat writes it, with states named "0", "1"..., when export values aren't plain ASCII or repeat); null when absent.
    /// </summary>
    private static List<string>? ButtonOptions(Field f)
    {
        if (f.Type != "/Btn" || PdfObj.Array(Inherited(f.Dict, "/Opt")) is not { Elements.Count: > 0 } arr) return null;
        return [.. arr.Elements.Select(e => PdfObj.Str(e) ?? "")];
    }

    /// <summary>What a check box / radio value means outside the PDF (scripts, submits, exported data): its on state,
    /// or with /Opt the export value of the widget having that state. "Off" stays "Off".</summary>
    internal static string ButtonExport(Field f, string state)
    {
        if (state is "Off" or "" || ButtonOptions(f) is not { } opt) return state;
        for (var i = 0; i < f.Widgets.Count && i < opt.Count; i++)
            if (OnStateOf(f.Widgets[i]) == state) return opt[i];
        return int.TryParse(state, System.Globalization.NumberStyles.None, PdfObj.Inv, out var k) && k < opt.Count ? opt[k] : state;
    }

    /// <summary>The on state a check box / radio value stands for: a state name as is, or an /Opt export value mapped to
    /// the state of the (first) widget carrying it.</summary>
    private static string ButtonState(Field f, string value)
    {
        if (value is "Off" or "") return value;
        var states = f.Widgets.Select(OnStateOf).ToList();
        if (states.Contains(value) || ButtonOptions(f) is not { } opt || opt.IndexOf(value) is not (var i and >= 0)) return value;
        return i < states.Count && states[i] is { } s ? s : i.ToString(PdfObj.Inv);
    }

    /// <summary>A field's value as scripts and exported data see it (check boxes and radios through their /Opt).</summary>
    private static string ExportValueOf(Field f) => f.Type == "/Btn" ? ButtonExport(f, ValueOf(f.Dict, f.Type)) : ValueOf(f.Dict, f.Type);

    private static void SetButton(Field f, string value)
    {
        value = ButtonState(f, value);
        var radio = (f.Flags & FfRadio) != 0;
        var off = value is "Off" or "";
        if (off && radio && (f.Flags & FfNoToggleToOff) != 0) return; // the group must keep a selection
        var states = f.Widgets.Select(OnStateOf).ToList();
        var on = off ? null : states.FirstOrDefault(s => s == value) ?? (value == "On" ? states.FirstOrDefault(s => s is not null) : null);
        f.Dict.Elements["/V"] = new PdfName("/" + (on ?? "Off"));
        // Radios sharing an on-state turn on together only with RadiosInUnison; otherwise just the first one.
        var unison = !radio || (f.Flags & FfRadiosInUnison) != 0;
        var turnedOn = false;
        foreach (var w in f.Widgets)
        {
            var isOn = on is not null && OnStateOf(w) == on && (unison || !turnedOn);
            turnedOn |= isOn;
            w.Elements["/AS"] = new PdfName("/" + (isOn ? on : "Off"));
        }
    }

    /// <summary>Runs the form's calculate scripts (in /CO order) and returns the fields whose value changed.</summary>
    /// <summary>
    /// Runs the form's calculate scripts (in /CO order) and returns the fields whose value changed. Each runs in the
    /// JavaScript sandbox; when it can't, the parsed fast path (<see cref="FormScripts.ParseCalculation"/>) stands in.
    /// </summary>
    private static List<Field> Calculate(PdfDocument doc, PdfDictionary? acro, List<Field> fields, JsFormHost js, List<string> alerts)
    {
        var changed = new List<Field>();
        var calcs = new List<(Field Field, string Script)>();
        var byDict = new Dictionary<PdfDictionary, Field>(ReferenceEqualityComparer.Instance);
        foreach (var f in fields) byDict.TryAdd(f.Dict, f);
        var order = new List<Field>();
        if (PdfObj.Array(acro?.Elements["/CO"]) is { } co)
            foreach (var item in co.Elements)
                if (PdfObj.Dict(item) is { } d && byDict.TryGetValue(d, out var f) && !order.Contains(f)) order.Add(f);
        if (order.Count == 0) order = fields;
        foreach (var f in order)
            if (ActionScript(f, "/C") is { } script && !string.IsNullOrWhiteSpace(script)) calcs.Add((f, script));
        if (calcs.Count == 0) return changed;

        IReadOnlyList<string> ValuesOf(string name) =>
            [.. fields.Where(f => f.Name == name || f.Name.StartsWith(name + ".", StringComparison.Ordinal)).Select(ExportValueOf)];

        foreach (var (f, script) in calcs)
        {
            if (f.Type is not ("/Tx" or "/Ch")) continue;
            var current = ValueOf(f.Dict, f.Type);
            string text;
            if (js.Run("Calculate", f, script, current) is { } r)
            {
                alerts.AddRange(r.Alerts);
                if (!r.Rc || r.Value is null) continue;
                text = r.Value;
            }
            else
            {
                if (FormScripts.ParseCalculation(script)?.Evaluate(ValuesOf) is not { } result || double.IsNaN(result) || double.IsInfinity(result)) continue;
                text = FormScripts.NumberToValue(result);
            }
            if (ValueOf(f.Dict, f.Type) == text) continue;
            if (f.Type == "/Ch") SetChoice(doc, f, text);
            else
            {
                f.Dict.Elements["/V"] = PdfObj.MakeString(text);
                f.Dict.Elements.Remove("/RV");
            }
            changed.Add(f);
        }
        return changed;
    }

    /// <summary>The JavaScript of a field's additional action (/AA /C calculate, /F format, ...), if any.</summary>
    private static string? ActionScript(Field f, string key)
    {
        foreach (var holder in f.Widgets.Prepend(f.Dict))
        {
            if (PdfObj.Dict(PdfObj.Dict(holder.Elements["/AA"])?.Elements[key]) is not { } action) continue;
            if (PdfObj.Name(action.Elements["/S"]) != "JavaScript") continue;
            return PdfObj.Text(action.Elements["/JS"]);
        }
        return null;
    }

    private static string ValueOf(PdfDictionary field, string type) => PdfObj.Resolve(Inherited(field, "/V")) switch
    {
        PdfString s => s.Value,
        PdfName n => n.Value.TrimStart('/'),
        PdfArray arr => string.Join('\n', arr.Elements.Select(PdfObj.Str).OfType<string>()),
        PdfInteger i => i.Value.ToString(PdfObj.Inv),
        PdfReal r => FormScripts.NumberToValue(r.Value),
        _ => type == "/Btn" ? "Off" : "",
    };

    /// <summary>
    /// The text a field's format script (/AA /F) shows for a raw value, and the text color it asked for (red negatives):
    /// through the JavaScript sandbox when there is one, else (or when the script fails) the parsed fast path.
    /// </summary>
    private static (string Text, double[]? Color) Display(Field f, string raw, JsFormHost? js)
    {
        if (ActionScript(f, "/F") is not { } script) return (raw, null);
        if (js?.Run("Format", f, script, raw) is { Value: { } shown } r) return (shown, r.TextColor);
        if (FormScripts.ParseFormat(script) is { } fmt && FormScripts.Format(fmt, raw) is var (text, red)) return (text, red ? [1, 0, 0] : null);
        return (raw, null);
    }

    /// <summary>
    /// After values changed: every changed field gets appearance streams that show its value (text and choice faces drawn
    /// from it, through its format script; check boxes and radio buttons on and off faces, made when a widget has a single
    /// face or none). /NeedAppearances is set only when some appearance couldn't be built, since pdf.js, poppler and
    /// others then redraw every field themselves (losing formats and list or check box looks). A form whose producer
    /// asked for it gets all its fields' appearances built here once, so it keeps working without it.
    /// </summary>
    internal static void FinishAppearances(PdfDocument doc, PdfDictionary? acro, List<Field> fields, List<Field> dirty, JsFormHost? js)
    {
        var complete = true;
        foreach (var f in dirty) complete &= BuildAppearance(doc, acro, f, js);
        if (acro is null) return;
        var producerAsked = PdfObj.Resolve(acro.Elements["/NeedAppearances"]) is PdfBoolean { Value: true };
        if (producerAsked)
            foreach (var f in fields)
                if (!dirty.Contains(f)) complete &= BuildAppearance(doc, acro, f, js);
        if (complete) acro.Elements.Remove("/NeedAppearances");
        else acro.Elements["/NeedAppearances"] = new PdfBoolean(true);
        if (dirty.Count > 0 || producerAsked) EnsureDefaultFonts(doc, acro);
    }

    /// <summary>Builds what a field needs to show its value by itself; false when some widget still has no appearance.</summary>
    private static bool BuildAppearance(PdfDocument doc, PdfDictionary? acro, Field f, JsFormHost? js)
    {
        // A kid widget without /Parent (the field lists it in /Kids): MuPDF doesn't take it for the field's widget and
        // shows none of its value (qpdf's form-document-defaults).
        foreach (var w in f.Widgets)
            if (!ReferenceEquals(w, f.Dict) && !w.Elements.ContainsKey("/Parent") && f.Dict.Reference is { } field)
                w.Elements["/Parent"] = field;
        switch (f.Type)
        {
            case "/Tx" or "/Ch":
                return WriteAppearances(doc, acro, f, js);
            case "/Btn" when (f.Flags & FfPushButton) == 0:
                EnsureStateFaces(doc, f);
                return f.Widgets.All(HasStateFace);
            default:
                return f.Widgets.All(w => PdfObj.Dict(w.Elements["/AP"])?.Elements["/N"] is not null);
        }
    }

    /// <summary>A check box or radio widget whose normal appearance is a state dictionary holding the state it shows.</summary>
    private static bool HasStateFace(PdfDictionary w)
    {
        if (PdfObj.Dict(PdfObj.Dict(w.Elements["/AP"])?.Elements["/N"]) is not { Stream: null } states) return false;
        var shown = PdfObj.Name(w.Elements["/AS"]);
        return shown is null or "Off" || states.Elements.ContainsKey("/" + shown);
    }

    /// <summary>
    /// Gives each check box or radio widget faces it can show on and off with: only a face that is missing or empty is
    /// drawn, in its /MK's style (border, background, the /CA symbol; the default tick or dot without one), and every face
    /// that draws something is kept. A single face is kept as "on" (an "off" drawn from /MK's border and background, empty
    /// without them); a state dictionary whose on face is missing or empty (pdfTeX writes an empty dictionary) gets a new
    /// one. Without that, its /AS can't switch what it shows.
    /// </summary>
    private static void EnsureStateFaces(PdfDocument doc, Field f)
    {
        var radio = (f.Flags & FfRadio) != 0;
        for (var i = 0; i < f.Widgets.Count; i++)
        {
            var w = f.Widgets[i];
            var ap = PdfObj.Dict(w.Elements["/AP"]);
            var normal = PdfObj.Dict(ap?.Elements["/N"]);
            var state = OnStateOf(w) ?? "Yes";
            if (normal is { Stream: null } && DrawsSomething(normal.Elements["/" + state])) continue;
            var shown = PdfObj.Name(w.Elements["/AS"]);
            var single = normal is { Stream: not null } && DrawsSomething(normal) ? normal : null;
            var down = PdfObj.Dict(ap?.Elements["/D"]);
            Redraw(w, state);
            if (PdfObj.Dict(w.Elements["/AP"]) is { } drawn && !ReferenceEquals(drawn, ap))
            {
                // The faces that drew something stay: the single face as "on", a state dictionary's others, the down faces.
                if (single is not null && PdfObj.Dict(drawn.Elements["/N"]) is { } on) on.Elements["/" + state] = single.Reference is { } r ? r : single;
                foreach (var (key, old) in new[] { ("/N", normal), ("/D", down) })
                    if (old is { Stream: null } && PdfObj.Dict(drawn.Elements[key]) is { } faces)
                        foreach (var (face, value) in KeptFaces(old, state))
                            if (DrawsSomething(value)) faces.Elements[face] = value;
                if (single is not null && down is null) drawn.Elements.Remove("/D"); // it had no down look: none is added
                if (ap?.Elements["/R"] is { } rollover) drawn.Elements["/R"] = rollover;
            }
            else if (single is not null && ap is not null)
            {
                // Nothing to draw in (no usable /Rect): the single face as "on" and an empty "off".
                var bbox = PdfObj.Array(single.Elements["/BBox"]);
                var off = PdfObj.FormXObject(doc, [], 0, 0, bbox is null ? 1 : PdfObj.Num(bbox, 2), bbox is null ? 1 : PdfObj.Num(bbox, 3), null);
                var states = new PdfDictionary(doc);
                states.Elements["/" + state] = single.Reference is { } r ? r : single;
                states.Elements["/Off"] = off.Reference!;
                ap.Elements["/N"] = states;
            }
            else continue; // no face and nothing to draw one in: NeedAppearances covers it
            w.Elements["/AS"] = new PdfName("/" + (shown == state ? state : "Off"));
        }

        void Redraw(PdfDictionary w, string state)
        {
            var da = DefaultAppearance.Parse(PdfObj.Str(w.Elements["/DA"]) ?? PdfObj.Str(Inherited(f.Dict, "/DA")) ?? "/ZaDb 0 Tf 0 g");
            var c = da.Color.C;
            var mark = c.Length switch
            {
                3 => new AnnotColor(c[0], c[1], c[2]),
                4 => new AnnotColor((1 - c[0]) * (1 - c[3]), (1 - c[1]) * (1 - c[3]), (1 - c[2]) * (1 - c[3])),
                _ => new AnnotColor(c[0], c[0], c[0]),
            };
            FormDesign.ButtonFaces(doc, w, radio, state, mark);
        }
    }

    /// <summary>
    /// The most faces of a state dictionary kept when a widget is drawn again: a real one has an on and an off. One dictionary
    /// of thousands shared by thousands of widgets would be looked through and copied for each.
    /// </summary>
    private const int MaxKeptFaces = 16;

    /// <summary>The faces of a state dictionary that may be kept: /Off and the on state wherever they are listed, then others up to <see cref="MaxKeptFaces"/>.</summary>
    private static IEnumerable<KeyValuePair<string, PdfItem?>> KeptFaces(PdfDictionary states, string on)
    {
        string[] first = ["/Off", "/" + on];
        foreach (var key in first)
            if (states.Elements.ContainsKey(key)) yield return new(key, states.Elements[key]);
        foreach (var entry in states.Elements.Where(e => !first.Contains(e.Key)).Take(MaxKeptFaces - first.Length))
            yield return new(entry.Key, entry.Value);
    }

    /// <summary>
    /// True when an appearance is a stream with something in it (not a dictionary, not empty), told cheaply: its length,
    /// else its first byte that isn't white space, in the bytes as written or (filtered) the first few KB decoded.
    /// </summary>
    private static bool DrawsSomething(PdfItem? face)
    {
        if (PdfObj.Dict(face) is not { Stream: not null } d) return false;
        var raw = d.Stream.Value;
        if (raw.Length == 0) return false;
        if (d.Elements["/Filter"] is null) return Visible(raw);
        try
        {
            return Visible(PdfObj.StreamBytes(d, 4096));
        }
        catch (Exception ex) when (ex is StreamTooLargeException or IOException or InvalidDataException or InvalidOperationException)
        {
            return true; // more than a few KB, or can't tell: keep it
        }

        static bool Visible(ReadOnlySpan<byte> bytes) => bytes.IndexOfAnyExcept(" \n\r\t\f\0"u8) >= 0;
    }

    /// <summary>
    /// Generates the normal appearance of text and choice fields whose widgets lack one, or of all of them when the form
    /// asks viewers to (/NeedAppearances), e.g. before the fields are flattened into the page.
    /// </summary>
    internal static void EnsureAppearances(PdfDocument doc, PdfDictionary acro)
    {
        var all = PdfObj.Resolve(acro.Elements["/NeedAppearances"]) is PdfBoolean { Value: true };
        var fields = new List<Field>();
        Collect(doc, acro, fields);
        foreach (var f in fields)
            if (f.Type is "/Tx" or "/Ch" && (all || f.Widgets.Any(w => PdfObj.Dict(w.Elements["/AP"])?.Elements["/N"] is null)))
                WriteAppearances(doc, acro, f);
    }

    /// <summary>
    /// Generates the normal appearance of every widget of a text or choice field from its current value. False when a
    /// widget's couldn't be built (no usable /Rect).
    /// </summary>
    internal static bool WriteAppearances(PdfDocument doc, PdfDictionary? acro, Field f, JsFormHost? js = null)
    {
        if (f.Type is not ("/Tx" or "/Ch")) return true;
        var complete = true;
        var raw = ValueOf(f.Dict, f.Type);
        var (exports, labels) = ReadOptions(Inherited(f.Dict, "/Opt"));
        var listBox = f.Type == "/Ch" && (f.Flags & FfCombo) == 0;
        var (text, color) = f.Type == "/Tx" ? Display(f, raw, js) : (raw, null);
        // A comb field shows its value in its cells: when the format adds separators that don't fit (an SSN's dashes in nine
        // cells), the value as typed, not the formatted text cut to MaxLen ("123-45-67").
        var comb = f.Type == "/Tx" && (f.Flags & FfComb) != 0 && (f.Flags & (FfMultiline | FfPassword)) == 0;
        var maxLen = PdfObj.Int(Inherited(f.Dict, "/MaxLen")) ?? 0;
        if (comb && maxLen > 0 && TrueTypeFont.CodePoints(text).Count() > maxLen) text = raw;
        if (f.Type == "/Ch" && !listBox && exports.IndexOf(raw) is var ci and >= 0) text = labels[ci];

        var selected = new HashSet<int>();
        if (listBox)
        {
            foreach (var part in raw.Split('\n'))
                if (exports.IndexOf(part) is var i and >= 0) selected.Add(i);
        }
        var topIndex = PdfObj.Int(Inherited(f.Dict, "/TI")) ?? 0;
        if (listBox && selected.Count > 0 && topIndex > selected.Min()) topIndex = selected.Min();
        var drFonts = PdfObj.Dict(PdfObj.Dict(acro?.Elements["/DR"])?.Elements["/Font"]);

        foreach (var w in f.Widgets)
        {
            var da = PdfObj.Str(w.Elements["/DA"]) ?? PdfObj.Str(Inherited(f.Dict, "/DA")) ?? PdfObj.Str(acro?.Elements["/DA"]) ?? "/Helv 0 Tf 0 g";
            var fontName = DefaultAppearance.Parse(da).FontName;
            var baseFont = PdfObj.Dict(drFonts?.Elements[fontName]) is { } drFont ? PdfObj.NameOf(drFont, "/BaseFont") : null;
            var q = PdfObj.Int(w.Elements["/Q"]) ?? PdfObj.Int(Inherited(f.Dict, "/Q")) ?? PdfObj.Int(acro?.Elements["/Q"]) ?? 0;
            var look = new FieldLook
            {
                Da = da,
                DrBaseFont = string.IsNullOrEmpty(baseFont) ? null : baseFont,
                Quadding = q,
                Multiline = f.Type == "/Tx" && (f.Flags & FfMultiline) != 0,
                Comb = comb,
                Password = f.Type == "/Tx" && (f.Flags & FfPassword) != 0,
                MaxLen = maxLen,
                Text = text,
                ListBox = listBox,
                Items = labels,
                Selected = selected,
                TopIndex = topIndex,
                ColorOverride = color is { Length: > 0 } c ? new PdfColorValue(c) : null,
            };
            if (FieldAppearance.Build(doc, w, look) is not { } ap)
            {
                complete = false;
                continue;
            }
            var apDict = new PdfDictionary(doc);
            apDict.Elements["/N"] = ap.Reference!;
            w.Elements["/AP"] = apDict;
        }
        return complete;
    }

    /// <summary>
    /// With NeedAppearances, viewers redraw every field (check boxes too) from the form's default resources;
    /// make sure the fonts they look for (Helvetica for text, ZapfDingbats for check marks) are there.
    /// </summary>
    internal static void EnsureDefaultFonts(PdfDocument doc, PdfDictionary acro)
    {
        if (PdfObj.Dict(acro.Elements["/DR"]) is not { } dr)
        {
            dr = new PdfDictionary(doc);
            acro.Elements["/DR"] = dr;
        }
        if (PdfObj.Dict(dr.Elements["/Font"]) is not { } fonts)
        {
            fonts = new PdfDictionary(doc);
            dr.Elements["/Font"] = fonts;
        }
        foreach (var (key, name) in new[] { ("/Helv", "Helvetica"), ("/ZaDb", "ZapfDingbats") })
            if (!fonts.Elements.ContainsKey(key)) fonts.Elements[key] = FontResources.Standard(doc, name);
        if (!acro.Elements.ContainsKey("/DA")) acro.Elements["/DA"] = new PdfString("/Helv 0 Tf 0 g");
    }

    internal static IReadOnlyList<FormWidget> ReadWidgets(PdfDocument doc)
    {
        var acro = PdfObj.Dict(doc.Internals.Catalog.Elements["/AcroForm"]);
        var fields = new List<Field>();
        Collect(doc, acro, fields);
        if (fields.Count == 0) return [];

        // Which pages each widget sits on, and where in their /Annots (/P is optional and often wrong). A widget listed
        // by several pages is shown on each, as pdf.js and Acrobat show it (qpdf's form-fields-and-annotations-shared).
        var placesOf = new Dictionary<PdfDictionary, List<(int Page, int Index)>>(ReferenceEqualityComparer.Instance);
        var tabs = new string?[doc.PageCount];
        for (var i = 0; i < doc.PageCount; i++)
        {
            tabs[i] = PdfObj.Name(doc.Pages[i].Elements["/Tabs"]);
            if (PdfObj.Array(doc.Pages[i].Elements["/Annots"]) is not { } annots) continue;
            for (var k = 0; k < annots.Elements.Count; k++)
            {
                if (PdfObj.Dict(annots.Elements[k]) is not { } a) continue;
                if (!placesOf.TryGetValue(a, out var places)) placesOf[a] = places = [];
                if (places.Count == 0 || places[^1].Page != i) places.Add((i, k));
            }
        }
        var structOrder = tabs.Any(t => t == "S") ? StructureOrder(doc) : null;
        var calculated = CalculatedFields(fields);
        JsFormHost? js = null; // created on the first format script

        var result = new List<(FormWidget W, PdfDictionary Annot, int Index)>();
        foreach (var f in fields)
        {
            var kind = f.Type switch
            {
                "/Tx" => FormFieldKind.Text,
                "/Ch" => FormFieldKind.Choice,
                "/Sig" => FormFieldKind.Signature,
                "/Btn" when (f.Flags & FfPushButton) != 0 => FormFieldKind.PushButton,
                "/Btn" when (f.Flags & FfRadio) != 0 => FormFieldKind.Radio,
                "/Btn" => FormFieldKind.CheckBox,
                _ => (FormFieldKind?)null,
            };
            if (kind is null) continue;

            var (options, labels) = ReadOptions(Inherited(f.Dict, "/Opt"));
            var multi = kind == FormFieldKind.Choice && (f.Flags & FfMultiSelect) != 0;
            var value = PdfObj.Resolve(Inherited(f.Dict, "/V")) switch
            {
                PdfString s => s.Value,
                PdfName n => n.Value.TrimStart('/'),
                PdfArray arr when multi => string.Join('\n', arr.Elements.Select(PdfObj.Str).OfType<string>()),
                PdfArray arr when arr.Elements.Count > 0 && PdfObj.Resolve(arr.Elements[0]) is PdfString s0 => s0.Value,
                PdfInteger n => n.Value.ToString(PdfObj.Inv),
                PdfReal r => FormScripts.NumberToValue(r.Value),
                null when kind == FormFieldKind.Choice && PdfObj.Array(Inherited(f.Dict, "/I")) is { } sel =>
                    string.Join('\n', sel.Elements.Select(e => PdfObj.Int(e) ?? -1).Where(i => i >= 0 && i < options.Count).Select(i => options[i]).Take(multi ? int.MaxValue : 1)),
                _ => kind is FormFieldKind.CheckBox or FormFieldKind.Radio ? "Off" : "",
            };
            var maxLen = PdfObj.Int(Inherited(f.Dict, "/MaxLen")) ?? 0;
            string? display = null;
            if (kind == FormFieldKind.Text && ActionScript(f, "/F") is not null)
                display = Display(f, value, js ??= new JsFormHost(doc, fields, readOnly: true)).Text;

            foreach (var w in f.Widgets)
            foreach (var (page, index) in placesOf.GetValueOrDefault(w) ?? [])
            {
                if (PdfObj.Array(w.Elements["/Rect"]) is not { Elements.Count: >= 4 } r) continue;
                var rect = ToPageSpace(doc.Pages[page], PdfObj.Num(r, 0), PdfObj.Num(r, 1), PdfObj.Num(r, 2), PdfObj.Num(r, 3));
                if (rect.IsEmpty) continue;
                var annotFlags = PdfObj.Int(w.Elements["/F"]) ?? 0;
                if ((annotFlags & (AnnotHidden | AnnotNoView)) != 0) continue;
                var signed = kind == FormFieldKind.Signature && PdfObj.Dict(Inherited(f.Dict, "/V")) is not null;
                result.Add((new FormWidget(f.Name, kind.Value, page, rect, OnStateOf(w),
                    (f.Flags & FfMultiline) != 0, (f.Flags & FfReadOnly) != 0 || (annotFlags & AnnotReadOnly) != 0,
                    kind == FormFieldKind.Choice && (f.Flags & FfCombo) != 0 && (f.Flags & FfEdit) != 0,
                    maxLen, options, value, 0,
                    labels.SequenceEqual(options) ? null : labels, multi,
                    kind == FormFieldKind.Radio && (f.Flags & FfNoToggleToOff) != 0,
                    kind == FormFieldKind.Text && (f.Flags & FfPassword) != 0,
                    display, calculated.Contains(f), signed, TriggersOf(f, w), index), w, index));
            }
        }

        // Fill order, page by page: the page's /Tabs when it asks for structure (/S), annotation (/A, /W) or column (/C)
        // order; otherwise (and for /R) the natural reading order: top-to-bottom, then left-to-right, rows within a few
        // points counting as one line.
        var ordered = new List<FormWidget>();
        foreach (var group in result.GroupBy(x => x.W.PageIndex).OrderBy(g => g.Key))
        {
            var tab = tabs[group.Key];
            IEnumerable<(FormWidget W, PdfDictionary Annot, int Index)> items = tab switch
            {
                "S" => group.OrderBy(x => structOrder!.TryGetValue(x.Annot, out var s) ? s : int.MaxValue).ThenBy(x => x.Index),
                "A" or "W" => group.OrderBy(x => x.Index),
                "C" => group.OrderBy(x => ReadingOrder.Band(x.W.Rect.X)).ThenBy(x => ReadingOrder.Hundredths(x.W.Rect.Y)),
                _ => group.OrderBy(x => ReadingOrder.Key(x.W.Rect)),
            };
            ordered.AddRange(items.Select(x => x.W));
        }
        return [.. ordered.Select((w, i) => w with { TabOrder = i })];
    }

    private static HashSet<Field> CalculatedFields(List<Field> fields)
    {
        var set = new HashSet<Field>();
        foreach (var f in fields)
            if (!string.IsNullOrWhiteSpace(ActionScript(f, "/C"))) set.Add(f);
        return set;
    }

    /// <summary>Order in which annotations appear in the structure tree (OBJR references), for /Tabs /S.</summary>
    private static Dictionary<PdfDictionary, int> StructureOrder(PdfDocument doc)
    {
        var order = new Dictionary<PdfDictionary, int>(ReferenceEqualityComparer.Instance);
        var seen = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance);
        void Visit(PdfItem? item, int depth)
        {
            if (depth > 64) return;
            switch (PdfObj.Resolve(item))
            {
                case PdfArray arr:
                    foreach (var e in arr.Elements) Visit(e, depth + 1);
                    break;
                case PdfDictionary d when seen.Add(d):
                    if (PdfObj.NameOf(d, "/Type") == "/OBJR")
                    {
                        if (PdfObj.Dict(d.Elements["/Obj"]) is { } target) order.TryAdd(target, order.Count);
                    }
                    else Visit(d.Elements["/K"], depth + 1);
                    break;
            }
        }
        Visit(PdfObj.Dict(doc.Internals.Catalog.Elements["/StructTreeRoot"])?.Elements["/K"], 0);
        return order;
    }

    /// <summary>
    /// Empties every field that has one of <paramref name="widgets"/> (and every field sharing its value through a
    /// parent): /V, /RV and /I go, check boxes and radios turn off on all their widgets, and text and choice widgets get
    /// fresh (empty) appearances on every page, so the value survives nowhere. Used by redaction. True if any field changed.
    /// </summary>
    internal static bool ClearFields(PdfDocument doc, IReadOnlySet<PdfDictionary> widgets)
    {
        var acro = PdfObj.Dict(doc.Internals.Catalog.Elements["/AcroForm"]);
        var fields = new List<Field>();
        Collect(doc, acro, fields);

        static IEnumerable<PdfDictionary> Chain(PdfDictionary d)
        {
            var guard = 0;
            for (var n = d; n is not null && guard++ < 64; n = PdfObj.Dict(n.Elements["/Parent"])) yield return n;
        }

        // Where the values live: the hit fields, and any ancestor whose /V they inherit.
        var holders = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        foreach (var f in fields.Where(f => f.Widgets.Any(widgets.Contains)))
            foreach (var n in Chain(f.Dict))
                if (n == f.Dict || n.Elements.ContainsKey("/V")) holders.Add(n);
        if (holders.Count == 0) return false;

        var cleared = fields.Where(f => Chain(f.Dict).Any(holders.Contains)).ToList();
        foreach (var n in holders.Concat(cleared.SelectMany(f => f.Widgets)))
            foreach (var key in new[] { "/V", "/RV", "/I" }) n.Elements.Remove(key);
        foreach (var f in cleared)
        {
            switch (f.Type)
            {
                case "/Btn" when (f.Flags & FfPushButton) == 0:
                    f.Dict.Elements["/V"] = new PdfName("/Off");
                    foreach (var w in f.Widgets)
                        if (w.Elements.ContainsKey("/AS") || w.Elements.ContainsKey("/AP")) w.Elements["/AS"] = new PdfName("/Off");
                    break;
                case "/Tx" or "/Ch":
                    foreach (var w in f.Widgets) w.Elements.Remove("/AP"); // a widget whose appearance can't be rebuilt shows nothing
                    WriteAppearances(doc, acro, f);
                    break;
            }
        }
        // XFA datasets keep their own copy of every value.
        acro?.Elements.Remove("/XFA");
        return true;
    }

    internal static void Collect(PdfDocument doc, PdfDictionary? acro, List<Field> into)
    {
        var seen = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        // The page each widget is on (its first, through /Annots, else its /P): a widget left without a name is named after it.
        var pageOf = new Dictionary<PdfDictionary, int>(ReferenceEqualityComparer.Instance);
        var pageIndex = new Dictionary<PdfDictionary, int>(ReferenceEqualityComparer.Instance);
        for (var p = 0; p < doc.PageCount; p++)
        {
            pageIndex.TryAdd(doc.Pages[p], p);
            if (PdfObj.Array(doc.Pages[p].Elements["/Annots"]) is not { } annots) continue;
            foreach (var a in annots.Elements.Select(PdfObj.Dict).OfType<PdfDictionary>()) pageOf.TryAdd(a, p);
        }
        int PageOf(PdfDictionary w) =>
            pageOf.TryGetValue(w, out var p) ? p : PdfObj.Dict(w.Elements["/P"]) is { } page && pageIndex.TryGetValue(page, out p) ? p : 0;

        // A widget without a name listed in /Fields itself (its parent left out) is a widget of its /Parent field: below.
        var loose = new List<(PdfDictionary Widget, int Page)>();
        if (PdfObj.Array(acro?.Elements["/Fields"]) is { } top)
            foreach (var item in top.Elements)
                if (PdfObj.Dict(item) is { } d)
                {
                    if (IsNamelessKid(d)) loose.Add((d, PageOf(d)));
                    else Walk(d, null, into, seen, 0);
                }

        // Some producers leave /Fields empty (or incomplete) and attach widgets only to pages. Viewers still treat
        // those as fields, so pick up every widget not reached above.
        for (var p = 0; p < doc.PageCount; p++)
        {
            if (PdfObj.Array(doc.Pages[p].Elements["/Annots"]) is not { } annots) continue;
            foreach (var a in annots.Elements.Select(PdfObj.Dict).OfType<PdfDictionary>())
                if (!seen.Contains(a) && PdfObj.NameOf(a, "/Subtype") == "/Widget") loose.Add((a, p));
        }

        var unnamed = 0;
        // Every field collected, by its dictionary: kept up to date as walks add fields (indexed: how many of into it holds).
        var byDict = new Dictionary<PdfDictionary, Field>(ReferenceEqualityComparer.Instance);
        var indexed = 0;
        foreach (var (a, p) in loose)
        {
            if (seen.Contains(a)) continue;
            // A widget without a name belongs to its /Parent field, as Acrobat reads it, even when the parent's /Kids
            // leaves it out (pdf.js's opt_demo, qpdf's form-errors): walk the parent's tree if nothing reached it yet.
            if (IsNamelessKid(a) && PdfObj.Dict(a.Elements["/Parent"]) is { } parent)
            {
                if (!seen.Contains(parent))
                {
                    var ancestor = parent;
                    var climb = 0;
                    while (PdfObj.Dict(ancestor.Elements["/Parent"]) is { } up && !seen.Contains(up) && climb++ < 64) ancestor = up;
                    Walk(ancestor, null, into, seen, 0);
                    if (seen.Contains(a)) continue; // the parent's /Kids lists it: the walk made it one of its widgets
                }
                for (; indexed < into.Count; indexed++) byDict.TryAdd(into[indexed].Dict, into[indexed]);
                if (byDict.TryGetValue(parent, out var owner))
                {
                    owner.Widgets.Add(a);
                    seen.Add(a);
                    continue;
                }
            }
            var root = a;
            var guard = 0;
            while (PdfObj.Dict(root.Elements["/Parent"]) is { } up && !seen.Contains(up) && guard++ < 64) root = up;
            if (seen.Contains(root)) continue;
            var name = root.Elements.ContainsKey("/T") ? null : $"field{++unnamed}_p{p + 1}";
            Walk(root, name, into, seen, 0);
        }
    }

    /// <summary>A widget with no name of its own under a /Parent field: one of that field's widgets.</summary>
    private static bool IsNamelessKid(PdfDictionary d) =>
        !d.Elements.ContainsKey("/T") && d.Elements.ContainsKey("/Parent") && IsWidget(d);

    private static bool IsWidget(PdfDictionary d) => PdfObj.NameOf(d, "/Subtype") == "/Widget" || d.Elements.ContainsKey("/Rect");

    private static void Walk(PdfDictionary node, string? parentName, List<Field> into, HashSet<PdfDictionary> seen, int depth)
    {
        if (!seen.Add(node) || depth > 64) return; // malformed files can contain cycles
        var partial = PdfObj.Str(node.Elements["/T"]);
        var name = partial is null ? parentName ?? "" : parentName is null ? partial : $"{parentName}.{partial}";

        var kids = PdfObj.Array(node.Elements["/Kids"])?.Elements.Select(PdfObj.Dict).OfType<PdfDictionary>().ToList() ?? [];
        var fieldKids = kids.Where(k => k.Elements.ContainsKey("/T")).ToList();
        if (fieldKids.Count > 0)
        {
            foreach (var k in fieldKids) Walk(k, name, into, seen, depth + 1);
            // Kids without a name next to named ones are this field's own widgets (qpdf's form-document-defaults; pdf.js
            // reads them so).
            kids = kids.Where(k => !k.Elements.ContainsKey("/T") && IsWidget(k)).ToList();
            if (kids.Count == 0) return;
        }

        // Terminal field: its widgets are the kids without names, or the field dictionary itself.
        var widgets = kids.Count > 0 ? kids : node.Elements.ContainsKey("/Rect") ? [node] : [];
        foreach (var w in widgets) seen.Add(w);
        var type = PdfObj.Resolve(Inherited(node, "/FT")) is PdfName ft ? ft.Value : "";
        var flags = PdfObj.Int(Inherited(node, "/Ff")) ?? 0;
        if (name.Length > 0 && type.Length > 0) into.Add(new Field(node, name, type, flags, widgets));
    }

    internal static PdfItem? Inherited(PdfDictionary node, string key)
    {
        var guard = 0;
        for (var d = node; d is not null && guard++ < 64; d = PdfObj.Dict(d.Elements["/Parent"]))
            if (d.Elements.ContainsKey(key)) return d.Elements[key];
        return null;
    }

    /// <summary>
    /// The state a check box or radio widget shows when on: a name in its normal (else down) appearance dictionary, else
    /// its /AS. A single appearance stream is no state dictionary (its keys are /BBox, /Resources …): such a widget, or one
    /// without any appearance, gets its position as the name when the field has an /Opt (Acrobat's "0", "1" …), else
    /// "Yes". Null for widgets of other fields.
    /// </summary>
    internal static string? OnStateOf(PdfDictionary widget)
    {
        var ap = PdfObj.Dict(widget.Elements["/AP"]);
        foreach (var key in new[] { "/N", "/D" })
            if (PdfObj.Dict(ap?.Elements[key]) is { Stream: null } states
                && states.Elements.Keys.Select(k => k.TrimStart('/')).FirstOrDefault(k => k != "Off") is { } state)
                return state;
        if (PdfObj.Name(widget.Elements["/AS"]) is { } shown && shown != "Off") return shown;
        var flags = PdfObj.Int(Inherited(widget, "/Ff")) ?? 0;
        if (PdfObj.Name(Inherited(widget, "/FT")) != "Btn" || (flags & FfPushButton) != 0) return null;
        if (PdfObj.Array(Inherited(widget, "/Opt")) is { Elements.Count: > 0 })
        {
            var kids = PdfObj.Array(PdfObj.Dict(widget.Elements["/Parent"])?.Elements["/Kids"]);
            var index = kids?.Elements.Select(PdfObj.Dict).ToList().FindIndex(k => ReferenceEquals(k, widget)) ?? -1;
            return Math.Max(0, index).ToString(PdfObj.Inv);
        }
        return "Yes";
    }

    /// <summary>Export values and display labels of a choice field's /Opt (plain strings or [export display] pairs).</summary>
    internal static (List<string> Exports, List<string> Labels) ReadOptions(PdfItem? opt)
    {
        var exports = new List<string>();
        var labels = new List<string>();
        if (PdfObj.Array(opt) is not { } arr) return (exports, labels);
        foreach (var e in arr.Elements)
        {
            switch (PdfObj.Resolve(e))
            {
                case PdfString s:
                    exports.Add(s.Value);
                    labels.Add(s.Value);
                    break;
                case PdfArray pair when pair.Elements.Count > 0 && PdfObj.Str(pair.Elements[0]) is { } export:
                    exports.Add(export);
                    labels.Add(pair.Elements.Count > 1 && PdfObj.Str(pair.Elements[1]) is { } label ? label : export);
                    break;
            }
        }
        return (exports, labels);
    }

    /// <summary>Maps a PDF-space rectangle to our page space: crop box origin, rotation applied, y down.</summary>
    internal static RectD ToPageSpace(PdfPage page, double x1, double y1, double x2, double y2)
    {
        var a = PdfObj.ToPage(page, x1, y1);
        var b = PdfObj.ToPage(page, x2, y2);
        return RectD.FromEdges(a.X, a.Y, b.X, b.Y);
    }

    /// <summary>Opens the form; for editing, an encrypted form whose permissions allow filling needs no owner password.</summary>
    private static PdfDocument Open(byte[] data, string? password, PdfDocumentOpenMode mode) =>
        PdfObj.Open(data, password, mode, PdfStrings.Form_CantRead, UserEdit.FillForms);
}

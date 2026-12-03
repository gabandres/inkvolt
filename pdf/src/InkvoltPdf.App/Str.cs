using System.Windows.Markup;

namespace InkvoltPdf.App;

/// <summary>
/// The interface text a XAML attribute shows: <c>{loc:Str Key}</c> is <c>Strings.Key</c> in the language picked at start-up
/// (<see cref="AppLanguage"/>). It reads the resource by its name. <c>{x:Static loc:Strings.Key}</c> found the property by
/// reflection, and the first lookup of each name went through Strings' 3,900 properties: about 100 ms of the first
/// document tab's construction, on the UI thread. <c>LocalizationTests</c> checks that every key the XAML names exists.
/// </summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class Str(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => Strings.ResourceManager.GetString(key, Strings.Culture) ?? key;
}

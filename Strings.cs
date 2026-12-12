using System;
using System.Windows.Markup;

namespace Ember;

/// `{e:Tr 'Some text'}` in XAML.
public sealed class Tr(string text) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider services) => L.T(text);
}

using System.Windows.Data;
using System.Windows.Markup;
using MiniDesk.Core.Localization;
namespace MiniDesk.App.Localization;
[MarkupExtensionReturnType(typeof(string))]
public sealed class TrExtension(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider provider)=>new Binding($"[{key}]"){Source=Text.Current,Mode=BindingMode.OneWay}.ProvideValue(provider);
}

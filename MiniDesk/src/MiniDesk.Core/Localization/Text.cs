using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
namespace MiniDesk.Core.Localization;
public sealed class Text : INotifyPropertyChanged
{
    public static Text Current {get;}=new();
    public static string T(string key)=>Current[key];
    public static string F(string key,params object?[] values)=>string.Format(CultureInfo.CurrentCulture,T(key),values);
    readonly Dictionary<string,Dictionary<string,string>> catalogs=[];
    public string Language {get;private set;}="zh-CN";
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? LanguageChanged;
    public Text()
    {
        foreach(string language in new[]{"zh-CN","ja-JP","en-US"})
        {using var stream=typeof(Text).Assembly.GetManifestResourceStream($"MiniDesk.Core.Localization.{language}.json")??throw new InvalidOperationException("Missing language resource");catalogs[language]=JsonSerializer.Deserialize<Dictionary<string,string>>(stream)!;}
    }
    public string this[string key]=>catalogs[Language].GetValueOrDefault(key)??catalogs["en-US"].GetValueOrDefault(key)??key;
    public IReadOnlyDictionary<string,string> Catalog(string language)=>catalogs[language];
    public void Change(string language)
    {
        Language=catalogs.ContainsKey(language)?language:"en-US";var culture=CultureInfo.GetCultureInfo(Language);
        CultureInfo.CurrentCulture=culture;CultureInfo.CurrentUICulture=culture;CultureInfo.DefaultThreadCurrentCulture=culture;CultureInfo.DefaultThreadCurrentUICulture=culture;
        PropertyChanged?.Invoke(this,new("Item[]"));PropertyChanged?.Invoke(this,new(nameof(Language)));LanguageChanged?.Invoke();
    }
    public static string Error(Exception error)=>F(error is OperationCanceledException?"Cancelled":error is TimeoutException?"TimedOut":error is System.ComponentModel.Win32Exception w && w.NativeErrorCode==5?"AccessDenied":"OperationFailed",error.Message);
}

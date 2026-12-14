using System.Text;
using System.Threading.Channels;
namespace MiniDesk.Core;
public sealed class FileLog : IAsyncDisposable
{
    public event Action<LogEntry>? EntryWritten;
    public string MinimumLevel {get;set;}="Info";public int MaxLogFiles {get;set;}=10;
    public string DirectoryPath {get;}
    public string? LastWriteError {get;private set;}
    readonly Channel<(LogEntry? Entry,TaskCompletionSource? Barrier)> queue=Channel.CreateBounded<(LogEntry?,TaskCompletionSource?)>(new BoundedChannelOptions(1024){SingleReader=true,FullMode=BoundedChannelFullMode.Wait});
    readonly Task writer;
    public FileLog(string? directory=null)
    {DirectoryPath=directory??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MiniDesk","Logs");writer=Task.Run(WriteLoop);}
    public void Write(string message)=>Write(message.Contains("Exception",StringComparison.OrdinalIgnoreCase)||message.Contains("failed",StringComparison.OrdinalIgnoreCase)?"Error":"Info","Session",message);
    public void Write(string level,string module,string message,int? code=null)
    {
        static int Rank(string value)=>value switch {"Debug"=>0,"Info"=>1,"Warning"=>2,"Error"=>3,_=>1};
        if(Rank(level)<Rank(MinimumLevel))return;
        var entry=new LogEntry(DateTimeOffset.Now,level,module,message,code);
        queue.Writer.TryWrite((entry,null));EntryWritten?.Invoke(entry);
    }
    async Task WriteLoop()
    {
        DateOnly? pruned=null;
        await foreach(var item in queue.Reader.ReadAllAsync())
        {
            try
            {
                if(item.Entry is {} entry)
                {
                    Directory.CreateDirectory(DirectoryPath);
                    await File.AppendAllTextAsync(Path.Combine(DirectoryPath,$"{entry.Time:yyyy-MM-dd}.log"),$"{entry.Time:O} [{entry.Level}] [{entry.Module}] {entry.Message} {(entry.ErrorCode.HasValue?$"Error={entry.ErrorCode}":"")}{Environment.NewLine}");
                    var day=DateOnly.FromDateTime(DateTime.Now);
                    if(pruned!=day)
                    {
                        pruned=day;
                        foreach(string path in Directory.EnumerateFiles(DirectoryPath,"????-??-??.log").OrderByDescending(Path.GetFileName).Skip(Math.Clamp(MaxLogFiles,1,100)))try {File.Delete(path);}catch(IOException){}catch(UnauthorizedAccessException){}
                    }
                }
                item.Barrier?.TrySetResult();
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException){LastWriteError=e.Message;item.Barrier?.TrySetResult();}
        }
    }
    public async Task FlushAsync(CancellationToken token=default)
    {var barrier=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);try {await queue.Writer.WriteAsync((null,barrier),token);await barrier.Task.WaitAsync(token);}catch(ChannelClosedException){await writer.WaitAsync(token);}}
    public async ValueTask DisposeAsync(){queue.Writer.TryComplete();await writer;}
}
public record LogEntry(DateTimeOffset Time,string Level,string Module,string Message,int? ErrorCode);

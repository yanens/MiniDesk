using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
namespace MiniDesk.Windows.Shell;
public sealed class SingleInstanceGate : IDisposable
{
    readonly Mutex mutex;
    readonly CancellationTokenSource lifetime=new();
    Task? listener;
    public bool IsPrimary {get;}
    public string ActivationPipe {get;}
    public SingleInstanceGate(string scope="MiniDesk.Main")
    {
        if(scope.Length>80||scope.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c!='.'&&c!='-'))throw new ArgumentException("Invalid instance scope",nameof(scope));
        using var identity=WindowsIdentity.GetCurrent();string hash=Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity.User!.Value)))[..24];
        ActivationPipe=(scope=="MiniDesk.Main"?"MiniDeskActivation":scope+".Activation")+"-"+hash;mutex=new Mutex(false,@"Global\"+scope+"."+hash);
        try {IsPrimary=mutex.WaitOne(0);}catch(AbandonedMutexException){IsPrimary=true;}
    }
    public void Listen(Action activate,Action<string> log)
    {
        if(!IsPrimary)throw new InvalidOperationException("Not the primary instance");
        listener=Task.Run(async()=>
        {
            while(!lifetime.IsCancellationRequested)
            {
                try
                {
                    await using var pipe=new NamedPipeServerStream(ActivationPipe,PipeDirection.In,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly,64,64);
                    await pipe.WaitForConnectionAsync(lifetime.Token);using var timeout=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);timeout.CancelAfter(TimeSpan.FromSeconds(2));
                    byte[] data=new byte[4];await pipe.ReadExactlyAsync(data,timeout.Token);if(data.AsSpan().SequenceEqual("SHOW"u8))activate();
                }
                catch(OperationCanceledException) when(lifetime.IsCancellationRequested){break;}
                catch(Exception e){log($"Activation IPC {e.GetType().Name}: {e.Message}");await Task.Delay(200,lifetime.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);}
            }
        });
    }
    public async Task<bool> ActivateExistingAsync()
    {
        try {await using var pipe=new NamedPipeClientStream(".",ActivationPipe,PipeDirection.Out,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(3));await pipe.ConnectAsync(timeout.Token);await pipe.WriteAsync("SHOW"u8.ToArray(),timeout.Token);return true;}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or OperationCanceledException){return false;}
    }
    public void Dispose(){lifetime.Cancel();if(IsPrimary)mutex.ReleaseMutex();mutex.Dispose();if(listener!=null)_=listener.ContinueWith(_=>lifetime.Dispose(),TaskScheduler.Default);else lifetime.Dispose();}
}

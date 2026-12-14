using System.Diagnostics;
namespace MiniDesk.Core.Monitoring;
public sealed class ProcessSampler
{
    readonly Dictionary<(int,long),(TimeSpan Cpu,long Timestamp)> previous=[];
    public double Sample(int pid,long start,TimeSpan cpu,long timestamp)
    {
        var key=(pid,start); double percent=0;
        if(previous.TryGetValue(key,out var old) && timestamp>old.Timestamp)
            percent=Math.Clamp((cpu-old.Cpu).TotalSeconds/((double)(timestamp-old.Timestamp)/Stopwatch.Frequency)/Environment.ProcessorCount*100,0,100);
        previous[key]=(cpu,timestamp); return percent;
    }
    public void Retain(IEnumerable<(int,long)> keys) { var set=keys.ToHashSet(); foreach(var key in previous.Keys.Where(k=>!set.Contains(k)).ToArray()) previous.Remove(key); }
}

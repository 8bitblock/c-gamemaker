namespace TrainerStudio.Core;

public sealed class TargetLease : IDisposable
{
    private readonly FileStream file;
    public int ProcessId { get; }
    public long StartTimeUtcTicks { get; }
    private TargetLease(FileStream file, ProcessEntry target) { this.file = file; ProcessId = target.ProcessId; StartTimeUtcTicks = target.StartTimeUtcTicks; }
    public static TargetLease Acquire(ProcessEntry target) => Acquire(target, "");
    public static TargetLease AcquireWorker(ProcessEntry target) => Acquire(target, ".worker");
    private static TargetLease Acquire(ProcessEntry target, string scope)
    {
        if (target.ProcessId <= 0 || target.StartTimeUtcTicks <= 0) throw new ArgumentException("The target process identity is incomplete.");
        string directory = Path.Combine(TrainerDataPaths.Root, "leases"); Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"{target.ProcessId}-{target.StartTimeUtcTicks}{scope}.lock");
        if ((File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw new IOException("The target lease path is a filesystem link.");
        try { return new(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None), target); }
        catch (IOException ex) { throw new InvalidOperationException("This process is already attached in Trainer Maker or another Trainer Launcher session. Detach it there first.", ex); }
    }
    public bool Matches(ProcessEntry target) => target.ProcessId == ProcessId && target.StartTimeUtcTicks == StartTimeUtcTicks;
    public void Dispose() => file.Dispose();
}

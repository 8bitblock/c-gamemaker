using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.CodeAnalysis.Scripting.Hosting;
using TrainerStudio.Core;
using TrainerStudio.Scripting;

namespace TrainerStudio.ScriptWorker;

internal sealed class CompiledScript(Script<object> script, ScriptCompileResult result, InteractiveAssemblyLoader? loader)
{
    private int owners = 1;
    internal Script<object> Script { get; } = script;
    internal ScriptCompileResult Result { get; } = result;
    internal void Retain() => Interlocked.Increment(ref owners);
    internal void Release() { if (Interlocked.Decrement(ref owners) == 0) loader?.Dispose(); }
}

internal sealed class ScriptCompilationLease(CompiledScript compiled) : IDisposable
{
    private CompiledScript? owned = compiled;
    public Script<object> Script => (owned ?? throw new ObjectDisposedException(nameof(ScriptCompilationLease))).Script;
    public ScriptCompileResult Result => (owned ?? throw new ObjectDisposedException(nameof(ScriptCompilationLease))).Result;
    public void Dispose() => Interlocked.Exchange(ref owned, null)?.Release();
}

/// <summary>Reuses compilations, never execution state or globals, within one worker.</summary>
internal sealed class ScriptCompilationCache(ScriptOptions options, Type globalsType, int maximumEntries = 16, int maximumSourceBytes = 4 * 1024 * 1024) : IDisposable
{
    private sealed record Entry(string Key, int Bytes, CompiledScript Compilation);
    private readonly object gate = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> entries = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> recent = new();
    private int sourceBytes;
    private bool disposed;
    internal int CompilationCount { get; private set; }
    internal int Count { get { lock (gate) return entries.Count; } }
    internal int SourceBytes { get { lock (gate) return sourceBytes; } }

    public ScriptCompilationLease GetOrCompile(string code, ScriptAssetContext? assets = null)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("Enter C# script code first.");
        if (code.Length > 1_000_000) throw new ArgumentException("Script source exceeds the 1 MB limit.");
        // Identity resolution verifies selected dependency bytes on every request.
        // Untracked #r/#load directives return null and retain normal compilation.
        string? key = ScriptAssetResolvers.CacheIdentity(code, assets);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (key is not null && entries.TryGetValue(key, out var existing))
            {
                recent.Remove(existing); recent.AddFirst(existing);
                existing.Value.Compilation.Retain();
                return new(existing.Value.Compilation);
            }
            var loader = ScriptAssetResolvers.CreateLoader(assets, code) ?? new InteractiveAssemblyLoader();
            CompiledScript compiled;
            try
            {
                var script = CSharpScript.Create(code, ScriptAssetResolvers.Apply(options, assets), globalsType, loader);
                CompilationCount++;
                var diagnostics = script.Compile().Where(item => item.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning).Select(item =>
                {
                    var point = item.Location.GetLineSpan().StartLinePosition;
                    return new ScriptDiagnostic(item.Severity.ToString(), item.GetMessage(), point.Line + 1, point.Character + 1);
                }).ToArray();
                compiled = new(script, new(!diagnostics.Any(item => item.Severity == "Error"), diagnostics), loader);
            }
            catch { loader?.Dispose(); throw; }
            int bytes = Encoding.UTF8.GetByteCount(code);
            if (key is not null && maximumEntries > 0 && bytes <= maximumSourceBytes)
            {
                compiled.Retain(); // The cache and the current request own independent lifetimes.
                var item = recent.AddFirst(new Entry(key, bytes, compiled));
                entries.Add(key, item); sourceBytes += bytes;
                while (entries.Count > maximumEntries || sourceBytes > maximumSourceBytes)
                {
                    var oldest = recent.Last!;
                    sourceBytes -= oldest.Value.Bytes; entries.Remove(oldest.Value.Key); recent.RemoveLast();
                    oldest.Value.Compilation.Release();
                }
            }
            return new(compiled);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            foreach (var entry in recent) entry.Compilation.Release();
            recent.Clear(); entries.Clear(); sourceBytes = 0;
        }
    }
}

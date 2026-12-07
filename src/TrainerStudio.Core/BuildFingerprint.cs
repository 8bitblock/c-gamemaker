using System.Security.Cryptography;

namespace TrainerStudio.Core;

public static class BuildFingerprint
{
    public static Task<string> ComputeAsync(string executablePath) => Task.Run(() => Compute(executablePath));

    internal static string Compute(string executablePath)
    {
        if (!File.Exists(executablePath)) throw new FileNotFoundException("The target executable no longer exists.", executablePath);
        // Preserve the original executable + optional same-name DLL bytes and
        // order for ordinary native/managed games and their accepted builds.
        var paths = new List<string> { executablePath };
        string companion = Path.ChangeExtension(executablePath, ".dll");
        if (File.Exists(companion)) paths.Add(companion);

        // Unity's small player executable can stay identical across game updates.
        // An IL2CPP installation also binds the native game code and Unity runtime.
        string directory = Path.GetDirectoryName(Path.GetFullPath(executablePath))!;
        string unityPlayer = Path.Combine(directory, "UnityPlayer.dll");
        string gameAssembly = Path.Combine(directory, "GameAssembly.dll");
        if (File.Exists(unityPlayer) && File.Exists(gameAssembly))
        {
            paths.Add(unityPlayer);
            paths.Add(gameAssembly);
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        foreach (string path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // Once selected, every module is required. A disappearing module
            // must fail instead of producing an incomplete accepted fingerprint.
            using var stream = File.OpenRead(path);
            int count;
            while ((count = stream.Read(buffer, 0, buffer.Length)) > 0) hash.AppendData(buffer, 0, count);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

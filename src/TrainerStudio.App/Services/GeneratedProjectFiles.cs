using System.IO;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Keeps generated runtime binaries and their editable/debugging companions in the project.</summary>
public static class GeneratedProjectFiles
{
    public static async Task<IReadOnlyList<ProjectFile>> ImportAsync(string directory, string root, Guid projectId)
    {
        var files = new List<ProjectFile>();
        foreach (string path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
        {
            string relative = "helpers/" + Path.GetFileName(directory) + "/" + Path.GetRelativePath(directory, path).Replace('\\', '/');
            files.Add(await ProjectFileStore.ImportAsync(path, root, projectId, relative,
                builderOnly: !Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase)));
        }
        return files;
    }

    public static void Merge(GameProfile profile, IEnumerable<ProjectFile> files)
    {
        foreach (var file in files)
        {
            int index = profile.Files.FindIndex(previous => previous.RelativePath.Equals(file.RelativePath, StringComparison.OrdinalIgnoreCase));
            if (index < 0) profile.Files.Add(file);
            else profile.Files[index] = file with { Id = profile.Files[index].Id, IncludeInNextBuild = profile.Files[index].IncludeInNextBuild };
        }
    }
}

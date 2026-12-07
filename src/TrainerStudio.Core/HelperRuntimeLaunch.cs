using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace TrainerStudio.Core;

public sealed class HelperRuntimeRegistration
{
    public string ExecutablePath { get; set; } = "";
    public HelperRuntimeKind Runtime { get; set; }
    public string BootstrapPath { get; set; } = "";
    public string BootstrapSha256 { get; set; } = "";
    public string InstallationRoot { get; set; } = "";
    public string BindingId { get; set; } = "";
    public IReadOnlyList<HelperRuntimeProviderFile> Files { get; set; } = [];
}

public static class HelperRuntimeLaunch
{
    public const string ClrFrameworkBootstrap = "TrainerStudio.HelperRuntime.ClrFramework.dll";
    public const string ClrFrameworkDirectory = "TrainerStudio.HelperRuntime/ClrFramework";
    public const string ClrFrameworkManagerType = "TrainerStudio.HelperRuntime.ClrFramework.GameAppDomainManager";
    public static string RegistrationPath(string executablePath) => Path.Combine(TrainerDataPaths.Root, "helper-runtime", "registrations",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(executablePath).ToUpperInvariant()))) + ".json");

    public static void Apply(ProcessStartInfo start, string executablePath)
    {
        string registrationPath = RegistrationPath(executablePath);
        if (!File.Exists(registrationPath)) return;
        var registration = JsonSerializer.Deserialize<HelperRuntimeRegistration>(File.ReadAllText(registrationPath), JsonDefaults.Options)
            ?? throw new InvalidDataException("The helper runtime registration is unreadable. Open Runtime setup.");
        if (!string.Equals(registration.ExecutablePath, Path.GetFullPath(executablePath), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The runtime registration belongs to another game.");
        if (registration.Runtime == HelperRuntimeKind.ClrFramework)
        {
            ApplyClrFramework(start, executablePath, registration);
            return;
        }
        if (registration.Runtime != HelperRuntimeKind.Barotrauma) return;
        if (!Path.IsPathFullyQualified(registration.BootstrapPath) || registration.BootstrapPath.Contains(Path.PathSeparator) || !HelperRuntimeValidation.IsHash(registration.BootstrapSha256))
            throw new InvalidDataException("The runtime bootstrap registration is invalid.");
        using (var file = File.OpenRead(registration.BootstrapPath))
            if (!Convert.ToHexString(SHA256.HashData(file)).Equals(registration.BootstrapSha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The helper runtime bootstrap changed. Open Runtime setup.");
        using (var file = File.OpenRead(Path.Combine(Path.GetDirectoryName(executablePath)!, "Barotrauma.dll")))
            if (!HelperRuntimeValidation.IsSupportedBarotraumaAssembly(Convert.ToHexString(SHA256.HashData(file)))) throw new InvalidOperationException("The helper runtime requires an exactly verified Barotrauma 1.13.4.0 or 1.13.5.0 build.");
        // Extended.Tools already forwards inherited hooks to its Barotrauma child.
        // The hook's executable guard leaves the launcher process unchanged.
        start.UseShellExecute = false;
        string? inherited = start.Environment.TryGetValue("DOTNET_STARTUP_HOOKS", out var existing) ? existing : null;
        var hooks = (inherited ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (!hooks.Contains(registration.BootstrapPath, StringComparer.OrdinalIgnoreCase)) hooks.Add(registration.BootstrapPath);
        start.Environment["DOTNET_STARTUP_HOOKS"] = string.Join(Path.PathSeparator, hooks);
    }

    public static void VerifyClrFrameworkTarget(string executablePath)
    {
        // The build itself is pinned by the helper catalog's module hashes, which the provider
        // verifies against the game folder. This only refuses executables that are not Terraria.
        TerrariaExecutable.Verify(executablePath);
        string config = executablePath + ".config";
        if (File.Exists(config))
        {
            var document = XDocument.Load(config);
            if (document.Descendants().Any(element => element.Name.LocalName is "appDomainManagerAssembly" or "appDomainManagerType"))
                throw new InvalidOperationException("The game already configures an AppDomainManager. Its configuration was preserved; review the existing runtime before setting up this helper.");
        }
    }

    private static void ApplyClrFramework(ProcessStartInfo start, string executablePath, HelperRuntimeRegistration registration)
    {
        VerifyClrFrameworkTarget(executablePath);
        string executable = Path.GetFullPath(executablePath), gameRoot = Path.GetDirectoryName(executable)!;
        if (!Path.IsPathFullyQualified(start.FileName) || !Path.GetFullPath(start.FileName).Equals(executable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The CLR helper must launch the project's original game executable directly. Set Launch executable to the same path as Target executable.");
        if (!Path.GetFullPath(registration.InstallationRoot).Equals(gameRoot, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFullPath(registration.BootstrapPath).Equals(Path.Combine(gameRoot, ClrFrameworkBootstrap), StringComparison.OrdinalIgnoreCase) ||
            !HelperRuntimeValidation.IsHash(registration.BootstrapSha256) || !HelperRuntimeValidation.IsHash(registration.BindingId))
            throw new InvalidDataException("The CLR runtime registration has invalid paths or identities. Open Runtime setup.");
        var expected = HelperRuntimeProviderStore.RequiredFiles("ClrFramework").Select(name => name == ClrFrameworkBootstrap ? name : ClrFrameworkDirectory + "/" + name)
            .Append(ClrFrameworkDirectory + "/bindings/" + registration.BindingId + ".runtime.json").ToHashSet(StringComparer.Ordinal);
        if (registration.Files is null || registration.Files.Count != expected.Count ||
            !expected.SetEquals(registration.Files.Select(file => file.RelativePath)) ||
            registration.Files.Any(file => !HelperRuntimeValidation.IsHash(file.Sha256) || file.Size is < 1 or > ProjectFileStore.MaximumFileBytes))
            throw new InvalidDataException("The CLR helper installation is incomplete. Open Runtime setup to restore its exact files.");
        foreach (var required in registration.Files)
        {
            string path = AdapterAssetStore.AssetPath(gameRoot, required.RelativePath);
            using var file = File.OpenRead(path);
            if (file.Length != required.Size || !Convert.ToHexString(SHA256.HashData(file)).Equals(required.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A CLR helper runtime file changed: " + required.RelativePath + ". Open Runtime setup.");
        }
        if (!registration.Files.Single(file => file.RelativePath == ClrFrameworkBootstrap).Sha256.Equals(registration.BootstrapSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The CLR bootstrap identity differs from its installation manifest.");
        string assembly = AssemblyName.GetAssemblyName(registration.BootstrapPath).FullName!;
        RequireEnvironment("APPDOMAIN_MANAGER_ASM", assembly);
        RequireEnvironment("APPDOMAIN_MANAGER_TYPE", ClrFrameworkManagerType);
        string runtimeRoot = Path.Combine(gameRoot, ClrFrameworkDirectory.Replace('/', Path.DirectorySeparatorChar));
        RequireEnvironment("TRAINER_STUDIO_CLR_RUNTIME_ROOT", runtimeRoot);
        start.UseShellExecute = false;
        start.Environment["APPDOMAIN_MANAGER_ASM"] = assembly;
        start.Environment["APPDOMAIN_MANAGER_TYPE"] = ClrFrameworkManagerType;
        start.Environment["TRAINER_STUDIO_CLR_RUNTIME_ROOT"] = runtimeRoot;

        void RequireEnvironment(string key, string value)
        {
            if (start.Environment.TryGetValue(key, out var existing) && !string.IsNullOrEmpty(existing) && !existing.Equals(value, StringComparison.Ordinal))
                throw new InvalidOperationException("An inherited " + key + " setting conflicts with this game's helper. Its value was preserved.");
        }
    }
}

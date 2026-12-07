namespace TrainerStudio.Core;

/// <summary>Offline IL2CPP metadata recovery. These records never identify a live object.</summary>
public sealed record Il2CppRecoveryRequest(string BinaryPath, string MetadataPath, string UnityVersion,
    int? TypeIndex = null, string? ExpectedBinarySha256 = null, string? ExpectedMetadataSha256 = null);
public sealed record Il2CppRecoveryResponse(bool Success, string? Error,
    Il2CppRecoveryCatalog? Catalog = null, Il2CppRecoveredType? Type = null);
public sealed record Il2CppRecoveryCatalog(string BinarySha256, string MetadataSha256, string UnityVersion,
    int MetadataVersion, IReadOnlyList<Il2CppRecoveryImage> Images,
    IReadOnlyList<Il2CppRecoveryTypeSummary> Types, IReadOnlyList<string> Warnings);
public sealed record Il2CppRecoveryImage(int Index, string Name);
public sealed record Il2CppRecoveryTypeSummary(int Index, int ImageIndex, string Namespace, string Name, string FullName);
public sealed record Il2CppRecoveredType(int Index, string FullName, string ImageName,
    IReadOnlyList<Il2CppRecoveredField> Fields, IReadOnlyList<Il2CppRecoveredMethod> Methods,
    IReadOnlyList<string> Warnings);
public sealed record Il2CppRecoveredField(int Index, string Name, string TypeName, int? Offset,
    bool IsStatic, bool IsReadOnly, bool IsLiteral, ValueKind? NumericKind);
public sealed record Il2CppRecoveredMethod(int Index, string Name, string Signature, uint Token, ulong? Rva);

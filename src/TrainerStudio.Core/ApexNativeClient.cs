using System.Buffers.Binary;

namespace TrainerStudio.Core;

/// <summary>The statically qualified theHunter build. These offsets are not a general Apex ABI.</summary>
public static class ApexNativeBuild
{
    public const string Module = "theHunterCotW_F.exe";
    public const string Sha256 = "33C8306E52C5541A5B87E4AF576F4149F3DA0C23B36775372EC6C41ADBAB73CA";
    public const string SteamBuild = "26051119";
    public const uint ImageSize = 0x2A0E000;
    public const uint LocalPlayerRootRva = 0x27F1478;
    public const uint PlayerVtableRva = 0x1EE24A0;
    public const uint PlayerInterfaceVtableRva = 0x1EE24B0;
    public const uint PlayerVirtualBaseTableRva = 0x1EE25C8;
    public const uint PlayerRttiVtableRva = 0x1EE25B0;
    public const uint CharacterVtableRva = 0x1A60028;
    public const uint CharacterHealthGetterRva = 0x67C5B0;
    public const uint CharacterHealthSetterRva = 0x746CD0;
    public const uint PlayerUpdateRva = 0xAB8510;
    public const uint PlayerUpdateSlotRva = 0x1EE24C0;
    public const uint CharacterUpdateReturnRva = 0x6B41CF;

    /// <summary>Position-independent instruction bytes supporting the root and scalar mappings.</summary>
    public static IReadOnlyList<ApexNativeCodeAnchor> CodeAnchors { get; } = Array.AsReadOnly(new[]
    {
        new ApexNativeCodeAnchor(0x67D2B0, "40574883EC20488B05BB4117024885C07454488B78604885FF744B488BBF600100004885FF743F488B470848895C243048634804488B5C3908E89213A4FF488BD0488B4708486348044883C1084803CFFF5310488B5C243084C0740A488D47F04883C4205FC333C04883C4205FC3", "Local CPlayer resolver, including the -0x10 interface adjustment"),
        new ApexNativeCodeAnchor(0x1F7C00, "488B4158C3", "Character pointer from the player interface (+0x10 + 0x58)"),
        new ApexNativeCodeAnchor(0xBED4D4, "498D4E10E823A760FF488BD84885C00F848A010000410F28DC410F28D1488BD0488BCFE8F4A800008B875C02000083F8020F846801000083F8050F845F0100004D8BC6488BD3488BCFE85EC4FFFF488BD3488BCF", "HUD caller supplies the resolved CCharacter and local CPlayer separately"),
        new ApexNativeCodeAnchor(CharacterHealthGetterRva, "0FB78120020000C3", "CCharacter health storage at +0x220"),
        new ApexNativeCodeAnchor(0xBE9B6B, "498B06498BCEFF90980000000FBFC8410FBF86B8010000660F6ED10F5BD2660F6EC00F5BC0F30F5ED00F57C0F30F5FD0488D1546013601488BCEE8A60D0600488BCF", "HUD m_PlayerHealth: signed health and maximum (+0x1B8), lower-clamped ratio"),
        new ApexNativeCodeAnchor(0xBE9A22, "F3410F108694220000488D542430F3410F108E98220000488DB730030000F30F11442430488BC8F3410F10869C220000488BD8F30F11442438F30F114C2434E81A3171FF", "HUD takes the CCharacter location (+0x2294/+0x2298/+0x229C) for its positional wind query"),
        new ApexNativeCodeAnchor(0xA87B50, "F30F1081C0240000C3", "HUD m_Visibility getter"),
        new ApexNativeCodeAnchor(0xA86280, "F30F1081D0240000C3", "HUD m_PlayerNoise getter"),
        new ApexNativeCodeAnchor(0xA83910, "F30F1081E0240000C3", "HUD m_BackgroundNoise getter")
    });

    /// <summary>Additional static qualification for the separately loaded engine-thread healing provider.</summary>
    public static IReadOnlyList<ApexNativeCodeAnchor> WriteCodeAnchors { get; } = Array.AsReadOnly(new[]
    {
        new ApexNativeCodeAnchor(CharacterHealthSetterRva, "40534883EC500FB78120020000488BD9663BD0750D663B81220200000F8419010000668981220200000FB7C2668991200200000FB789BA0100006685C9740F663BD17D0A66898B200200000FB7C1", "CCharacter setter preserves prior health and applies its signed minimum"),
        new ApexNativeCodeAnchor(PlayerUpdateRva, "48895C24084889742410574881ECA0000000F30F1081E4260000488BD9440F29542450440F28D1440F295C2440450F57DB410F2FC3760DF3410F5CC2F30F1181E4260000", "CPlayer interface update receives float delta in XMM1"),
        new ApexNativeCodeAnchor(0x6B41B8, "488B8F002400004885C9740B488B01F30F104D00FF5010", "CCharacter scheduled update calls its controller +0x10 vtable slot; return RVA 0x6B41CF"),
        new ApexNativeCodeAnchor(0x6B4340, "40534883EC2033C0488D59F84885C9480F44D8488BCBE8E5FCFFFF488D4B084883C4205BE98772E7FF", "Engine job wrapper adjusts CCharacter's base interface and calls its scheduled update"),
        new ApexNativeCodeAnchor(0x73E900, "40534883EC200FB78120020000488BD9440FBFC26685C0790933C0668981200200000FBF89B80100000FB7D0488B034103D03BCA660F4CD14533C0488BCB66899322020000FF9090000000", "Engine healing path passes null attribution to the virtual health setter")
    });
}

public sealed record ApexNativeCodeAnchor(uint Rva, string BytesHex, string Evidence);

/// <summary>A read-only, identity-checked sample of the current local player. Reads are not an atomic game tick.</summary>
public sealed record ApexNativePlayerSnapshot(short Health, short MaxHealth, float HealthRatio,
    float Visibility, float PlayerNoise, float BackgroundNoise, float PositionX, float PositionY, float PositionZ);

public sealed class ApexNativePlayerUnavailableException(string message) : InvalidOperationException(message);

/// <summary>
/// Reads the qualified native theHunter build through the memory broker; explicit healing uses the owned native runtime.
/// The local root is resolved on every access; CPlayer's interface/virtual-base layout is not CCharacter's layout.
/// </summary>
public sealed class ApexNativeClient
{
    private readonly ITrainerScriptApi api;
    private readonly NativeTargetInfo target;
    private readonly RustRuntimeBridge.Context? native;

    public ApexNativeClient(ITrainerScriptApi api)
    {
        this.api = api ?? throw new ArgumentNullException(nameof(api));
        if (RustRuntimeBridge.Enabled)
        {
            native = new(api, RustRuntimeBridge.Node(new { Module = ApexNativeBuild.Module, Hash = ApexNativeBuild.Sha256, PointerSize = 8, ImageSize = ApexNativeBuild.ImageSize, Anchors = ApexNativeBuild.CodeAnchors })!);
            target = RustRuntimeBridge.Decode<NativeTargetInfo>(native.Invoke("apex.init"));
            return;
        }
        api.Cancellation.ThrowIfCancellationRequested();
        target = api.NativeTarget(new(ApexNativeBuild.Module, ApexNativeBuild.Sha256));
        if (target.PointerSize != 8 || target.ImageSize != ApexNativeBuild.ImageSize || target.SessionId == Guid.Empty)
            throw new InvalidOperationException("The attached executable does not match the qualified native theHunter image.");
        CheckPointer(target.BaseAddress, "game module");
        foreach (var anchor in ApexNativeBuild.CodeAnchors)
        {
            api.Cancellation.ThrowIfCancellationRequested();
            byte[] expected = Convert.FromHexString(anchor.BytesHex);
            if (!api.ReadBytes(Module(anchor.Rva), expected.Length).AsSpan().SequenceEqual(expected))
                throw new InvalidOperationException("The loaded theHunter code differs from this helper's verified mapping: " + anchor.Evidence + ".");
        }
    }

    public ApexNativePlayerSnapshot ReadPlayer()
    {
        if (native is not null) return RustRuntimeBridge.Decode<ApexNativePlayerSnapshot>(native.Invoke("apex.read"));
        api.Cancellation.ThrowIfCancellationRequested();
        var current = api.NativeTarget(new(ApexNativeBuild.Module, ApexNativeBuild.Sha256));
        if (current != target) throw new InvalidOperationException("The native helper belongs to an earlier game attachment. Create a new helper instance for this script session.");
        var root = ResolvePlayer();
        // The getter zero-extends AX, but the HUD then sign-extends it before dividing by the signed maximum.
        // +0x218/+0x1B0 in other call sites are relative to an 8-byte subobject, not this CCharacter base.
        short health = api.Read<short>(At(root.Character, 0x220));
        short maximum = api.Read<short>(At(root.Character, 0x1B8));
        if (maximum <= 0) throw Unavailable("The local character's maximum health is not initialized.");
        byte[] position = api.ReadBytes(At(root.Character, 0x2294), 12);
        var result = new ApexNativePlayerSnapshot(health, maximum, Math.Max(0f, health / (float)maximum),
            Finite(api.Read<float>(At(root.Player, 0x24C0)), "visibility"),
            Finite(api.Read<float>(At(root.Player, 0x24D0)), "player noise"),
            Finite(api.Read<float>(At(root.Player, 0x24E0)), "background noise"),
            Finite(BinaryPrimitives.ReadSingleLittleEndian(position), "position X"),
            Finite(BinaryPrimitives.ReadSingleLittleEndian(position.AsSpan(4)), "position Y"),
            Finite(BinaryPrimitives.ReadSingleLittleEndian(position.AsSpan(8)), "position Z"));
        if (ResolvePlayer() != root)
            throw Unavailable("The local player changed while its values were being read. Read it again after the scene settles.");
        return result;
    }

    /// <summary>Returns false for a missing or identity-invalid local player. Broker read, build and session failures still throw.</summary>
    public bool TryReadPlayer(out ApexNativePlayerSnapshot? player, out string? reason)
    {
        try { player = ReadPlayer(); reason = null; return true; }
        catch (ApexNativePlayerUnavailableException error) { player = null; reason = error.Message; return false; }
    }

    /// <summary>Raises a living player's health within its current engine bounds. Equal health is a no-op; damage and revival are unsupported.</summary>
    public ApexNativePlayerSnapshot HealTo(short health) => Heal(new(ApexOperation.SetHealth, ApexNativeBuild.Module, ApexNativeBuild.Sha256, health));

    /// <summary>Heals a living local player to its current maximum through the qualified engine setter.</summary>
    public ApexNativePlayerSnapshot RestoreHealth() => Heal(new(ApexOperation.RestoreHealth, ApexNativeBuild.Module, ApexNativeBuild.Sha256));

    private ApexNativePlayerSnapshot Heal(ApexRequest request)
    {
        if (native is not null) return RustRuntimeBridge.Decode<ApexNativePlayerSnapshot>(native.Invoke("apex.heal", new() { ["request"] = RustRuntimeBridge.Node(request) }));
        api.Cancellation.ThrowIfCancellationRequested();
        ApexValidation.Validate(request);
        if (api.NativeTarget(new(ApexNativeBuild.Module, ApexNativeBuild.Sha256)) != target)
            throw new InvalidOperationException("The native helper belongs to an earlier game attachment. Create a new helper instance for this script session.");
        // The queued backend resolves the local character again on its own engine update. It applies
        // current health bounds, cancellation and write policy immediately before calling the setter.
        var result = api.Apex(request);
        if (!result.Ready || !result.Confirmed || result.Player is null)
            throw new InvalidOperationException("The theHunter healing request was not confirmed. " + result.Message + " Inspect health before retrying; no mutation was replayed.");
        var player = result.Player;
        if (player.Health <= 0 || player.MaxHealth <= 0 || player.Health > player.MaxHealth ||
            (request.Health is { } requested && player.Health != requested) ||
            (request.Operation == ApexOperation.RestoreHealth && player.Health != player.MaxHealth))
            throw new InvalidOperationException("The theHunter healing response did not match the requested living-player health. Inspect health before retrying; no mutation was replayed.");
        return player;
    }

    private PlayerRoot ResolvePlayer()
    {
        api.Cancellation.ThrowIfCancellationRequested();
        ulong context = Pointer(Module(ApexNativeBuild.LocalPlayerRootRva), "local game context");
        ulong owner = Pointer(At(context, 0x60), "local player owner");
        ulong playerInterface = Pointer(At(owner, 0x160), "local player interface");
        if (playerInterface < 0x10010) throw Unavailable("The local player interface is invalid.");
        ulong player = playerInterface - 0x10;
        ExpectPointer(player, Module(ApexNativeBuild.PlayerVtableRva), "CPlayer");
        ExpectPointer(playerInterface, Module(ApexNativeBuild.PlayerInterfaceVtableRva), "CPlayer interface");
        ExpectPointer(At(player, 0x18), Module(ApexNativeBuild.PlayerVirtualBaseTableRva), "CPlayer virtual-base table");
        ExpectPointer(At(player, 0x2708), Module(ApexNativeBuild.PlayerRttiVtableRva), "CPlayer virtual RTTI base");
        ulong character = Pointer(At(player, 0x68), "local character");
        ExpectPointer(character, Module(ApexNativeBuild.CharacterVtableRva), "CCharacter");
        ExpectPointer(Module(ApexNativeBuild.CharacterVtableRva + 0x98), Module(ApexNativeBuild.CharacterHealthGetterRva), "CCharacter health getter");
        return new(context, owner, playerInterface, player, character);
    }

    private void ExpectPointer(ulong address, ulong expected, string type)
    {
        if (api.Read<ulong>(address) != expected)
            throw Unavailable("The local " + type + " does not match this helper's qualified native layout.");
    }

    private ulong Pointer(ulong address, string label)
    {
        ulong result = api.Read<ulong>(address);
        if (result == 0) throw Unavailable("The " + label + " is unavailable. Enter a reserve and wait for the local player to load.");
        CheckPointer(result, label);
        return result;
    }

    private static void CheckPointer(ulong value, string label)
    {
        if (value < 0x10000 || value >= 0x0000800000000000UL || (value & 7) != 0)
            throw Unavailable("The " + label + " address is not a valid aligned x64 object pointer.");
    }

    private ulong Module(uint rva)
    {
        if (rva >= target.ImageSize) throw new InvalidOperationException("A native helper mapping is outside the qualified image.");
        return checked(target.BaseAddress + rva);
    }

    private static ulong At(ulong address, uint offset) => checked(address + offset);
    private static float Finite(float value, string label) => float.IsFinite(value) ? value : throw Unavailable("The local player's " + label + " is not initialized.");
    private static ApexNativePlayerUnavailableException Unavailable(string message) => new(message);
    private sealed record PlayerRoot(ulong Context, ulong Owner, ulong Interface, ulong Player, ulong Character);
}

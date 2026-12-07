using System.Reflection;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using HarmonyLib;
using TrainerStudio.Core;
using TrainerStudio.HelperRuntime;
using TrainerStudio.HelperRuntime.ClrFramework;

internal static class TerrariaCheck
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    private static Assembly game = null!;
    private static int checks;

    internal static int Run(string file)
    {
        if (Environment.Is64BitProcess) throw new InvalidOperationException("Run the original-method probe as .NET Framework x86.");
        file = Path.GetFullPath(file);
        string fileHash;
        using (var input = File.OpenRead(file)) using (var hash = SHA256.Create())
            fileHash = BitConverter.ToString(hash.ComputeHash(input)).Replace("-", "");
        Check(Path.GetFileName(file).Equals("Terraria.exe", StringComparison.OrdinalIgnoreCase), "game executable is Terraria.exe");
        AppDomain.CurrentDomain.AssemblyResolve += ResolveEmbedded;
        game = Assembly.LoadFrom(file);
        Check(game.GetName().Name == "Terraria", "assembly identity is Terraria");
        Console.WriteLine("Terraria " + game.GetName().Version + " (" + fileHash + ")" +
            (fileHash.Equals(HelperRuntimeValidation.TerrariaAssemblySha256, StringComparison.OrdinalIgnoreCase) ? ", the first verified build" : ""));
        var main = game.GetType("Terraria.Main", true)!;
        var playerType = game.GetType("Terraria.Player", true)!;
        string savePath = Path.Combine(Path.GetTempPath(), "TrainerStudio.ClrFramework.SelfTest", Guid.NewGuid().ToString("N"));
        Field(game.GetType("Terraria.Program", true)!, "SavePath").SetValue(null, savePath);
        // This fixture alone initializes static data on its own thread. It never
        // calls Terraria's entry point, constructs Main, opens UI or loads a world.
        var players = (Array?)Field(main, "player").GetValue(null) ?? Array.CreateInstance(playerType, 256);
        object MakePlayer(int id)
        {
            var item = FormatterServices.GetUninitializedObject(playerType);
            Field(playerType, "whoAmI").SetValue(item, id);
            Field(playerType, "active").SetValue(item, true);
            Field(playerType, "width").SetValue(item, 20);
            Field(playerType, "height").SetValue(item, 42);
            var position = Field(playerType, "position");
            position.SetValue(item, Activator.CreateInstance(position.FieldType, 160f, 320f));
            var mountType = game.GetType("Terraria.Mount", true)!;
            var mount = FormatterServices.GetUninitializedObject(mountType);
            Field(mountType, "_type").SetValue(mount, -1);
            Field(playerType, "mount").SetValue(item, mount);
            Field(playerType, "npcTypeNoAggro").SetValue(item, new bool[1]);
            Field(playerType, "ownedProjectileCounts").SetValue(item, new int[1]);
            return item;
        }
        var local = MakePlayer(7); var remote = MakePlayer(8);
        players.SetValue(local, 7); players.SetValue(remote, 8);
        Field(main, "player").SetValue(null, players);
        Field(main, "myPlayer").SetValue(null, 7);
        Field(main, "gameMenu").SetValue(null, false);
        Field(main, "netMode").SetValue(null, 0);
        var queueMethod = main.GetMethod("QueueMainThreadAction", All | BindingFlags.DeclaredOnly, null, new[] { typeof(Action) }, null);
        Check(queueMethod is { IsStatic: true } && queueMethod.ReturnType == typeof(void), "actual game-thread queue signature verified");
        var queue = (Action<Action>)Delegate.CreateDelegate(typeof(Action<Action>), queueMethod);
        bool queuedRan = false; int callbackThread = 0;
        queue(() => { queuedRan = true; callbackThread = Thread.CurrentThread.ManagedThreadId; });
        Check(!queuedRan, "queue defers execution until the game-thread drain");
        main.GetMethod("ConsumeAllMainThreadActions", All)!.Invoke(null, null);
        Check(queuedRan && callbackThread == Thread.CurrentThread.ManagedThreadId, "actual game queue dispatches on the draining game thread");
        var range = Field(playerType, "blockRange");
        var rangeX = Field(playerType, "tileRangeX");
        var rangeY = Field(playerType, "tileRangeY");
        var itemType = game.GetType("Terraria.Item", true)!;
        var settingsType = game.GetType("Terraria.DataStructures.TileReachCheckSettings", true)!;
        var simple = Field(settingsType, "Simple").GetValue(null)!;
        var miningRange = playerType.GetMethod("IsTargetTileInItemRange", All, null, new[] { itemType }, null);
        var interactionRange = playerType.GetMethod("IsInTileInteractionRange", All, null, new[] { typeof(int), typeof(int), settingsType, typeof(int) }, null);
        Check(miningRange is { IsStatic: false } && miningRange.ReturnType == typeof(bool) &&
            interactionRange is { IsStatic: false } && interactionRange.ReturnType == typeof(bool),
            "actual mining and placement range-gate signatures verified");
        object MakeItem(string power, int bonus)
        {
            var item = FormatterServices.GetUninitializedObject(itemType);
            Field(itemType, power).SetValue(item, 1);
            Field(itemType, "tileBoost").SetValue(item, bonus);
            return item;
        }
        var tools = new[] { MakeItem("pick", 0), MakeItem("axe", 4), MakeItem("hammer", -1) };
        var blocks = new[] { MakeItem("createTile", 0), MakeItem("createTile", 2), MakeItem("createWall", -1) };
        bool CanMine(object player, object item, int x, int y)
        {
            Field(playerType, "tileTargetX").SetValue(null, x);
            Field(playerType, "tileTargetY").SetValue(null, y);
            return (bool)miningRange.Invoke(player, new[] { item })!;
        }
        bool CanPlace(object player, object item, int x, int y) => (bool)interactionRange.Invoke(player,
            new[] { (object)x, y, simple, (int)Field(itemType, "tileBoost").GetValue(item)! + (int)range.GetValue(player)! })!;
        var reset = playerType.GetMethod("ResetEffects", All, null, Type.EmptyTypes, null)!;
        Check(!reset.IsStatic && reset.ReturnType == typeof(void), "actual ResetEffects signature verified");
        reset.Invoke(local, null); Check((int)range.GetValue(local)! == 0, "real ResetEffects clears range before installing rule");

        var playersMember = Descriptor(Field(main, "player"));
        var indexMember = Descriptor(Field(main, "myPlayer"));
        var fieldMember = Descriptor(range);
        var rangeXMember = Descriptor(rangeX);
        var rangeYMember = Descriptor(rangeY);
        var methodMember = new RuntimeMemberDescriptor
        {
            Module = "Terraria.exe", DeclaringType = playerType.FullName!, Name = reset.Name,
            Kind = RuntimeMemberKind.Method, IsStatic = false, ValueType = "System.Void", MetadataToken = reset.MetadataToken
        };
        methodMember.Id = HelperRuntimeValidation.MemberId(methodMember);
        var catalog = new RuntimeBindingCatalog
        {
            Runtime = HelperRuntimeKind.ClrFramework,
            Modules = new() { new RuntimeModuleIdentity { RelativePath = "Terraria.exe", Sha256 = fileHash } },
            Members = new() { playersMember, indexMember, fieldMember, rangeXMember, rangeYMember, methodMember }
        };
        catalog.BindingId = HelperRuntimeValidation.BindingId(catalog);
        HelperRuntimeValidation.Validate(catalog);
        RuntimeMemberRequest Request(RuntimeMemberOperation operation, int value = 15) => new()
        {
            BindingId = catalog.BindingId, Operation = operation, MemberId = fieldMember.Id, HookMemberId = methodMember.Id,
            Target = new RuntimeTarget { Path = new() { new RuntimePathStep { MemberId = playersMember.Id }, new RuntimePathStep { IndexMemberId = indexMember.Id } } },
            Arguments = operation == RuntimeMemberOperation.SetAfterMethod ? new() { RuntimeValue.From(value) } : new()
        };
        RuntimeMemberRequest StaticRequest(RuntimeMemberOperation operation, RuntimeMemberDescriptor field, int value = 0)
        {
            var request = Request(operation, value); request.MemberId = field.Id; return request;
        }
        var context = FrameworkProvider.CreateWorldValidator(main,
            new Dictionary<string, TerrariaClientAccess> { [catalog.BindingId] = new TerrariaClientAccess(catalog) });
        using (var hooks = new HarmonyMethodHooks(error => throw new InvalidOperationException("Unexpected hook failure", error)))
        {
            var engine = new RuntimeReflectionEngine(new[] { catalog }, () => new[] { game }, context, hooks);
            engine.BindCurrentThread();
            Guid lease = Guid.NewGuid();
            engine.Execute(lease, Request(RuntimeMemberOperation.SetAfterMethod), () => { });
            Check((int)range.GetValue(local)! == 0, "rule registration waits for actual reset invocation");
            reset.Invoke(local, null); reset.Invoke(remote, null);
            Check((int)range.GetValue(local)! == 15 && (int)range.GetValue(remote)! == 0, "real reset invokes engine rule only for local player");
            engine.Execute(lease, new RuntimeMemberRequest { BindingId = catalog.BindingId, Operation = RuntimeMemberOperation.ReleaseHandles }, () => { });
            for (int i = 0; i < 100; i++) reset.Invoke(local, null);
            Check((int)range.GetValue(local)! == 15, "real reset preserves bonus across 100 updates after script completion");
            Check(!CanMine(local, tools[0], 28, 20) && CanPlace(local, blocks[0], 28, 20),
                "blockRange alone extends placement but leaves the actual mining gate unchanged");
            Field(main, "netMode").SetValue(null, 1); reset.Invoke(local, null);
            Check((int)range.GetValue(local)! == 0, "legacy blockRange callback remains single-player only");
            Field(main, "netMode").SetValue(null, 0);
            Field(main, "gameMenu").SetValue(null, true); reset.Invoke(local, null);
            Check((int)range.GetValue(local)! == 0, "persistent callback skips menu context");
            Field(main, "gameMenu").SetValue(null, false);
            var replacement = MakePlayer(7); players.SetValue(replacement, 7);
            reset.Invoke(local, null); reset.Invoke(replacement, null);
            Check((int)range.GetValue(local)! == 0 && (int)range.GetValue(replacement)! == 15, "stable player path follows respawn/replacement instead of stale object");
            engine.Execute(Guid.NewGuid(), Request(RuntimeMemberOperation.SetAfterMethod, 20), () => { });
            reset.Invoke(replacement, null); Check((int)range.GetValue(replacement)! == 20, "repeated On replaces existing rule value");
            Field(main, "gameMenu").SetValue(null, true); players.SetValue(null, 7);
            engine.Execute(Guid.NewGuid(), Request(RuntimeMemberOperation.ClearAfterMethod), () => { });
            reset.Invoke(replacement, null); Check((int)range.GetValue(replacement)! == 0, "Off works in menu without current player and restores real reset behavior");
            players.SetValue(replacement, 7); Field(main, "gameMenu").SetValue(null, false);
            Guid abandoned = Guid.NewGuid();
            engine.Execute(abandoned, Request(RuntimeMemberOperation.SetAfterMethod), () => { });
            typeof(RuntimeReflectionEngine).GetMethod("AbandonLease", All)!.Invoke(engine, new object[] { abandoned });
            reset.Invoke(replacement, null); Check((int)range.GetValue(replacement)! == 0, "failed/disconnected script lease removes its live hook");
            bool cancelledAfterRegistration = false;
            try
            {
                engine.Execute(Guid.NewGuid(), Request(RuntimeMemberOperation.SetAfterMethod), () =>
                {
                    if (Harmony.GetPatchInfo(reset)?.Postfixes.Any(patch => patch.owner == "trainerstudio.helper.clrframework.persistent") == true)
                        throw new OperationCanceledException();
                });
            }
            catch (OperationCanceledException) { cancelledAfterRegistration = true; }
            reset.Invoke(replacement, null);
            Check(cancelledAfterRegistration && (int)range.GetValue(replacement)! == 0 &&
                Harmony.GetPatchInfo(reset)?.Postfixes.Any(patch => patch.owner == "trainerstudio.helper.clrframework.persistent") != true,
                "cancellation after live registration rolls the actual method patch back");
            engine.Execute(Guid.NewGuid(), Request(RuntimeMemberOperation.SetAfterMethod), () => { });
            typeof(RuntimeReflectionEngine).GetMethod("ClearPersistentRules", All)!.Invoke(engine, null);
            reset.Invoke(replacement, null); Check((int)range.GetValue(replacement)! == 0, "runtime teardown removes actual method hooks");

            Check((int)rangeX.GetValue(null)! == 5 && (int)rangeY.GetValue(null)! == 3,
                "real ResetEffects restores shared horizontal and vertical base ranges");
            Check(tools.All(item => !CanMine(replacement, item, 28, 20)) && blocks.All(item => !CanPlace(replacement, item, 28, 20)),
                "all fixture tools and block stacks reject the distant target before enabling shared reach");
            Guid staticLease = Guid.NewGuid();
            Field(main, "netMode").SetValue(null, 1);
            engine.Execute(staticLease, StaticRequest(RuntimeMemberOperation.SetAfterMethod, rangeXMember, 20), () => { });
            engine.Execute(staticLease, StaticRequest(RuntimeMemberOperation.SetAfterMethod, rangeYMember, 18), () => { });
            engine.Execute(staticLease, new RuntimeMemberRequest { BindingId = catalog.BindingId, Operation = RuntimeMemberOperation.ReleaseHandles }, () => { });
            for (int i = 0; i < 100; i++) reset.Invoke(replacement, null);
            Check((int)rangeX.GetValue(null)! == 20 && (int)rangeY.GetValue(null)! == 18 && (int)range.GetValue(replacement)! == 0,
                "shared reach survives 100 real resets without accumulating or doubling the placement bonus");
            Check(tools.All(item => CanMine(replacement, item, 28, 20) && CanMine(replacement, item, 10, 35) && !CanMine(replacement, item, 40, 20)),
                "real mining gate extends both axes for pickaxe, axe and hammer objects with different original bonuses");
            Check(blocks.All(item => CanPlace(replacement, item, 28, 20) && CanPlace(replacement, item, 10, 35) && !CanPlace(replacement, item, 40, 20)),
                "real placement gate extends both axes when switching block or wall objects");
            Check(tools.Select(item => (int)Field(itemType, "tileBoost").GetValue(item)!).SequenceEqual(new[] { 0, 4, -1 }) &&
                blocks.Select(item => (int)Field(itemType, "tileBoost").GetValue(item)!).SequenceEqual(new[] { 0, 2, -1 }),
                "shared reach leaves every individual tool and block item bonus unchanged");
            rangeX.SetValue(null, 7); rangeY.SetValue(null, 6); reset.Invoke(remote, null);
            Check((int)rangeX.GetValue(null)! == 7 && (int)rangeY.GetValue(null)! == 6,
                "another player's real reset cannot apply the shared override");
            var nextPlayer = MakePlayer(7); players.SetValue(nextPlayer, 7);
            reset.Invoke(replacement, null);
            Check((int)rangeX.GetValue(null)! == 5 && (int)rangeY.GetValue(null)! == 3,
                "stale local-player object cannot apply the shared override after replacement");
            reset.Invoke(nextPlayer, null);
            Check(CanMine(nextPlayer, tools[0], 28, 20) && CanPlace(nextPlayer, blocks[0], 28, 20),
                "joined-client mining and placement reach follows the replacement player");
            Field(main, "netMode").SetValue(null, 2); reset.Invoke(nextPlayer, null);
            Check((int)rangeX.GetValue(null)! == 5 && (int)rangeY.GetValue(null)! == 3,
                "joined-client reach skips server mode on every reset");
            Field(main, "netMode").SetValue(null, 0);
            Field(main, "gameMenu").SetValue(null, true); players.SetValue(null, 7);
            engine.Execute(Guid.NewGuid(), StaticRequest(RuntimeMemberOperation.ClearAfterMethod, rangeXMember), () => { });
            engine.Execute(Guid.NewGuid(), StaticRequest(RuntimeMemberOperation.ClearAfterMethod, rangeYMember), () => { });
            players.SetValue(nextPlayer, 7); Field(main, "gameMenu").SetValue(null, false); reset.Invoke(nextPlayer, null);
            Check(!CanMine(nextPlayer, tools[0], 28, 20) && !CanPlace(nextPlayer, blocks[0], 28, 20) &&
                (int)rangeX.GetValue(null)! == 5 && (int)rangeY.GetValue(null)! == 3,
                "Off clears both shared range rules without a player and restores mining and placement limits");
        }
        Check(!Directory.Exists(savePath) || !Directory.EnumerateFileSystemEntries(savePath).Any(), "no world, character, or save files created");
        Console.WriteLine("PASS " + checks + " original Terraria method/runtime-engine checks; no game entry point, window, or world.");
        return 0;
    }

    private static RuntimeMemberDescriptor Descriptor(FieldInfo field)
    {
        var result = new RuntimeMemberDescriptor { Module = "Terraria.exe", DeclaringType = field.DeclaringType!.FullName!, Name = field.Name,
            Kind = RuntimeMemberKind.Field, IsStatic = field.IsStatic, IsReadOnly = field.IsInitOnly || field.IsLiteral,
            ValueType = RuntimeReflectionEngine.TypeName(field.FieldType), MetadataToken = field.MetadataToken };
        result.Id = HelperRuntimeValidation.MemberId(result); return result;
    }
    private static FieldInfo Field(Type type, string name) => type.GetField(name, All) ?? throw new MissingFieldException(type.FullName, name);
    private static void Check(bool value, string label) { if (!value) throw new InvalidOperationException("FAIL " + label); checks++; Console.WriteLine("PASS " + label); }
    private static Assembly? ResolveEmbedded(object? sender, ResolveEventArgs args)
    {
        if (game is null) return null;
        string name = new AssemblyName(args.Name).Name + ".dll";
        string? resource = game.GetManifestResourceNames().SingleOrDefault(item => item.EndsWith("." + name, StringComparison.OrdinalIgnoreCase));
        if (resource is null) return null;
        using (var input = game.GetManifestResourceStream(resource)!) using (var output = new MemoryStream())
        { input.CopyTo(output); return Assembly.Load(output.ToArray()); }
    }
}

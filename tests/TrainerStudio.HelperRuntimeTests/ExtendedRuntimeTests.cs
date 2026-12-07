using System.Reflection;
using TrainerStudio.Core;
using TrainerStudio.HelperRuntime;
using Xunit;

namespace TrainerStudio.HelperRuntimeTests;

/// <summary>Catalogs written by the current generator: struct handles, constructors, ref/out, sequences and access by name.</summary>
public sealed class ExtendedRuntimeTests
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
    private static readonly string[] Intrinsics = ["TypeOf", "New", "Get", "GetStatic", "Set", "SetStatic", "Call", "CallStatic"];

    private static RuntimeBindingCatalog Catalog(bool extended = true, params Type[] flat)
    {
        var catalog = new RuntimeBindingCatalog { Runtime = HelperRuntimeKind.UnityMono, Modules = [new() { RelativePath = "Fixture.exe", Sha256 = new string('A', 64) }] };
        string module = typeof(World).Assembly.GetName().Name + ".dll";
        foreach (var type in new[] { typeof(World), typeof(Unit), typeof(Shape), typeof(Tag) })
        {
            foreach (var field in type.GetFields(Declared))
                catalog.Members.Add(new() { Module = module, DeclaringType = type.FullName!, Name = field.Name, Kind = RuntimeMemberKind.Field,
                    IsStatic = field.IsStatic, IsReadOnly = field.IsInitOnly, ValueType = RuntimeReflectionEngine.TypeName(field.FieldType), MetadataToken = field.MetadataToken });
            foreach (var method in type.GetMethods(Declared))
                catalog.Members.Add(new() { Module = module, DeclaringType = type.FullName!, Name = method.Name, Kind = RuntimeMemberKind.Method,
                    IsStatic = method.IsStatic, ValueType = RuntimeReflectionEngine.TypeName(method.ReturnType), MetadataToken = method.MetadataToken,
                    ParameterTypes = method.GetParameters().Select(parameter => RuntimeReflectionEngine.TypeName(parameter.ParameterType)).ToList() });
            if (!extended) continue;
            foreach (var constructor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
                catalog.Members.Add(new() { Module = module, DeclaringType = type.FullName!, Name = ".ctor", Kind = RuntimeMemberKind.Method, IsStatic = true,
                    ValueType = type.FullName!, MetadataToken = constructor.MetadataToken,
                    ParameterTypes = constructor.GetParameters().Select(parameter => RuntimeReflectionEngine.TypeName(parameter.ParameterType)).ToList() });
        }
        if (extended)
        {
            foreach (string name in Intrinsics)
                catalog.Members.Add(new() { Module = RuntimeReflectionEngine.IntrinsicModule, DeclaringType = RuntimeReflectionEngine.IntrinsicType, Name = name,
                    Kind = RuntimeMemberKind.Method, IsStatic = true, ValueType = "System.Object" });
            foreach (var type in flat)
                catalog.Members.Add(new() { Module = RuntimeReflectionEngine.IntrinsicModule, DeclaringType = RuntimeReflectionEngine.FlatStructMarkerType, Name = type.FullName!,
                    Kind = RuntimeMemberKind.Method, IsStatic = true, ValueType = "System.Void", ParameterTypes = [module] });
        }
        foreach (var member in catalog.Members) member.Id = HelperRuntimeValidation.MemberId(member);
        catalog.BindingId = HelperRuntimeValidation.BindingId(catalog);
        return catalog;
    }

    private sealed class Session
    {
        public RuntimeBindingCatalog Catalog { get; }
        public RuntimeReflectionEngine Engine { get; }
        public Guid Lease { get; } = Guid.NewGuid();
        public Session(bool extended = true, params Type[] flat)
        {
            World.Reset(); Catalog = ExtendedRuntimeTests.Catalog(extended, flat);
            Engine = new RuntimeReflectionEngine([Catalog]); Engine.BindCurrentThread();
        }
        public string Id(string name, params string[] parameters) => Catalog.Members.Single(member => member.Name == name && member.Module != RuntimeReflectionEngine.IntrinsicModule && member.ParameterTypes.SequenceEqual(parameters)).Id;
        public string Constructor(Type type, params string[] parameters) => Catalog.Members.Single(member => member.Name == ".ctor" && member.DeclaringType == type.FullName && member.ParameterTypes.SequenceEqual(parameters)).Id;
        public string Intrinsic(string name) => Catalog.Members.Single(member => member.Module == RuntimeReflectionEngine.IntrinsicModule && member.DeclaringType == RuntimeReflectionEngine.IntrinsicType && member.Name == name).Id;
        public RuntimeMemberResult Run(RuntimeMemberOperation operation, string member = "", RuntimeTarget? target = null, params RuntimeValue[] values) =>
            Engine.Execute(Lease, new() { BindingId = Catalog.BindingId, Operation = operation, MemberId = member, Target = target, Arguments = values.ToList() }, () => { });
        public RuntimeValue Read(string field, RuntimeTarget? target = null) => Run(RuntimeMemberOperation.ReadField, Id(field), target).Value!;
        public RuntimeMemberResult Invoke(string method, string[] parameters, RuntimeTarget? target, params RuntimeValue[] values) => Run(RuntimeMemberOperation.InvokeMethod, Id(method, parameters), target, values);
        public RuntimeMemberResult Dynamic(string intrinsic, RuntimeTarget? target, params RuntimeValue[] values) => Run(RuntimeMemberOperation.InvokeMethod, Intrinsic(intrinsic), target, values);
        public RuntimeTarget TypeOf(Type type) => Handle(Dynamic("TypeOf", null, RuntimeValue.From(""), RuntimeValue.From(type.FullName!)).Value!);
        public static RuntimeTarget Handle(RuntimeValue value) { Assert.NotEmpty(value.Handle); return new() { Handle = value.Handle }; }
    }
    private static RuntimeValue Typed(RuntimeValue value, string type) { value.TypeName = type; return value; }

    [Fact]
    public void A_catalog_without_runtime_entries_keeps_the_original_limits()
    {
        var session = new Session(extended: false);
        // The original runtime refused structs it could not pass by value, constructors and by-reference parameters.
        Assert.Throws<NotSupportedException>(() => session.Read("Area"));
        Assert.Throws<NotSupportedException>(() => session.Invoke("TryFind", ["System.String", typeof(Unit).FullName + "&"], null, RuntimeValue.From("alpha"), new RuntimeValue { IsNull = true }));
        Assert.Throws<NotSupportedException>(() => session.Run(RuntimeMemberOperation.BrowseCollection, target: new() { Path = [new() { MemberId = session.Id("Scores") }] }));
        // A small struct still travels by value without being listed.
        Assert.Equal("3", session.Read("Marker").Components["value"]);
    }

    [Fact]
    public void A_struct_outside_the_by_value_list_is_a_handle_with_its_own_fields_and_methods()
    {
        var session = new Session();
        var area = session.Read("Area");
        Assert.Empty(area.Components); Assert.Equal(typeof(Shape).FullName, area.TypeName);
        var copy = Session.Handle(area);
        Assert.Equal(4, session.Read("width", copy).Get<int>());
        Assert.Equal("first", session.Read("label", copy).Text);
        Assert.Equal(12, session.Invoke("Size", [], copy).Value!.Get<int>());

        // The handle is the script's copy: changing it does not touch the game until it is assigned back.
        session.Run(RuntimeMemberOperation.WriteField, session.Id("width"), copy, RuntimeValue.From(10));
        session.Invoke("Rename", ["System.String"], copy, RuntimeValue.From("second"));
        Assert.Equal(4, World.Area.width); Assert.Equal("first", World.Area.label);
        session.Run(RuntimeMemberOperation.WriteField, session.Id("Area"), null, new RuntimeValue { Handle = copy.Handle, TypeName = typeof(Shape).FullName! });
        Assert.Equal(10, World.Area.width); Assert.Equal("second", World.Area.label); Assert.Equal(3, World.Area.height);

        // A copy reached through a field path would be thrown away, so that write is refused.
        var path = new RuntimeTarget { Path = [new() { MemberId = session.Id("Area") }] };
        Assert.Equal(10, session.Read("width", path).Get<int>());
        Assert.Throws<InvalidOperationException>(() => session.Run(RuntimeMemberOperation.WriteField, session.Id("width"), path, RuntimeValue.From(1)));
        Assert.Equal(10, World.Area.width);
    }

    [Fact]
    public void Only_listed_structs_travel_by_value()
    {
        var listed = new Session(true, typeof(Tag));
        Assert.Equal("3", listed.Read("Marker").Components["value"]);
        var written = listed.Run(RuntimeMemberOperation.WriteField, listed.Id("Marker"), null, new RuntimeValue { TypeName = typeof(Tag).FullName!, Components = new() { ["value"] = "9" } });
        Assert.Equal("9", written.Value!.Components["value"]); Assert.Equal(9, World.Marker.value);

        var unlisted = new Session();
        var marker = unlisted.Read("Marker");
        Assert.Empty(marker.Components);
        Assert.Equal(3, unlisted.Read("value", Session.Handle(marker)).Get<int>());
    }

    [Fact]
    public void Constructors_create_objects_and_structs_by_exact_signature()
    {
        var session = new Session();
        var unit = session.Run(RuntimeMemberOperation.InvokeMethod, session.Constructor(typeof(Unit), "System.String", "System.Int32"), null, RuntimeValue.From("made"), RuntimeValue.From(7)).Value!;
        var created = Session.Handle(unit);
        Assert.Equal("made", session.Read("Name", created).Text); Assert.Equal(7, session.Read("Health", created).Get<int>());
        Assert.Throws<ArgumentException>(() => session.Run(RuntimeMemberOperation.InvokeMethod, session.Constructor(typeof(Unit), "System.String", "System.Int32"), null, RuntimeValue.From("made")));
        Assert.Throws<ArgumentException>(() => session.Run(RuntimeMemberOperation.InvokeMethod, session.Constructor(typeof(Unit), "System.String", "System.Int32"), null, RuntimeValue.From(1), RuntimeValue.From(7)));

        var shape = Session.Handle(session.Run(RuntimeMemberOperation.InvokeMethod, session.Constructor(typeof(Shape), "System.Int32", "System.Int32"), null, RuntimeValue.From(2), RuntimeValue.From(5)).Value!);
        Assert.Equal(10, session.Invoke("Size", [], shape).Value!.Get<int>());
        // The created object is an ordinary argument for an exact method.
        Assert.Equal(7, session.Invoke("Adopt", [typeof(Unit).FullName!], null, new RuntimeValue { Handle = created.Handle, TypeName = typeof(Unit).FullName! }).Value!.Get<int>());
        Assert.Same(World.Units[^1], World.Last);
    }

    [Fact]
    public void Ref_and_out_values_come_back_with_the_result()
    {
        var session = new Session();
        string unit = typeof(Unit).FullName!;
        var found = session.Invoke("TryFind", ["System.String", unit + "&"], null, RuntimeValue.From("beta"), new RuntimeValue { IsNull = true, TypeName = unit + "&" });
        Assert.True(found.Value!.Get<bool>());
        Assert.Equal(20, session.Read("Health", Session.Handle(Assert.Single(found.Items))).Get<int>());
        var missing = session.Invoke("TryFind", ["System.String", unit + "&"], null, RuntimeValue.From("nobody"), new RuntimeValue { IsNull = true });
        Assert.False(missing.Value!.Get<bool>()); Assert.True(Assert.Single(missing.Items).IsNull);

        var doubled = session.Invoke("Double", ["System.Int32&", "System.Single&"], null, Typed(RuntimeValue.From(21), "System.Int32&"), Typed(RuntimeValue.From(1.5f), "System.Single"));
        Assert.Equal(new[] { "42", "3" }, doubled.Items.Select(item => item.Text));
        Assert.Throws<ArgumentException>(() => session.Invoke("Double", ["System.Int32&", "System.Single&"], null, RuntimeValue.From("21"), RuntimeValue.From(1.5f)));
    }

    [Fact]
    public void Dictionaries_sets_and_other_sequences_are_listed_in_pages()
    {
        var session = new Session();
        var scores = new RuntimeTarget { Path = [new() { MemberId = session.Id("Scores") }] };
        var page = session.Run(RuntimeMemberOperation.BrowseCollection, target: scores);
        Assert.Equal(3, page.Total); Assert.Equal(3, page.Items.Count); Assert.False(page.HasMore);
        var pair = Session.Handle(page.Items[1]);
        Assert.Equal("beta", session.Dynamic("Get", pair, RuntimeValue.From("Key")).Value!.Text);
        Assert.Equal(20, session.Dynamic("Get", pair, RuntimeValue.From("Value")).Value!.Get<int>());

        var names = new RuntimeTarget { Path = [new() { MemberId = session.Id("Names") }] };
        var request = new RuntimeMemberRequest { BindingId = session.Catalog.BindingId, Operation = RuntimeMemberOperation.BrowseCollection, Target = names, Offset = 1, Count = 1 };
        var second = session.Engine.Execute(session.Lease, request, () => { });
        Assert.Equal(3, second.Total); Assert.True(second.HasMore); Assert.Single(second.Items);
        Assert.Contains(second.Items[0].Text, new[] { "alpha", "beta", "gamma" });

        // An indexed list that is not List<T> can be written by position; a set cannot.
        var queue = new RuntimeMemberRequest { BindingId = session.Catalog.BindingId, Operation = RuntimeMemberOperation.WriteCollectionItem,
            Target = new() { Path = [new() { MemberId = session.Id("Order") }] }, Offset = 1, Arguments = [RuntimeValue.From(99)] };
        Assert.Equal(99, session.Engine.Execute(session.Lease, queue, () => { }).Value!.Get<int>()); Assert.Equal(99, World.Order[1]);
        queue.Target = names; queue.Arguments = [RuntimeValue.From("x")];
        Assert.Throws<NotSupportedException>(() => session.Engine.Execute(session.Lease, queue, () => { }));
        Assert.Throws<NotSupportedException>(() => session.Run(RuntimeMemberOperation.BrowseCollection, target: new() { Path = [new() { MemberId = session.Id("Last") }] }));
    }

    [Fact]
    public void Members_are_reached_by_name_on_objects_and_types()
    {
        var session = new Session();
        var world = session.TypeOf(typeof(World));
        var units = Session.Handle(session.Dynamic("GetStatic", world, RuntimeValue.From("Units")).Value!);
        // List<T> is a generic type, so its own members are only reachable by name.
        Assert.Equal(2, session.Dynamic("Get", units, RuntimeValue.From("Count")).Value!.Get<int>());
        var first = Session.Handle(session.Dynamic("Call", units, RuntimeValue.From("get_Item"), RuntimeValue.From(0)).Value!);
        Assert.Equal("alpha", session.Dynamic("Get", first, RuntimeValue.From("Name")).Value!.Text);
        // A property, a private field and an inherited member.
        Assert.Equal(15, session.Dynamic("Get", first, RuntimeValue.From("Boosted")).Value!.Get<int>());
        session.Dynamic("Set", first, RuntimeValue.From("secret"), RuntimeValue.From(8));
        Assert.Equal(8, session.Dynamic("Get", first, RuntimeValue.From("secret")).Value!.Get<int>());
        Assert.Equal(typeof(Unit).FullName, session.Dynamic("Call", first, RuntimeValue.From("ToString")).Value!.Text);

        session.Dynamic("SetStatic", world, RuntimeValue.From("Speed"), RuntimeValue.From(2));
        Assert.Equal(2f, World.Speed);
        var made = Session.Handle(session.Dynamic("New", session.TypeOf(typeof(Unit)), RuntimeValue.From("fresh"), RuntimeValue.From(3)).Value!);
        session.Dynamic("Call", units, RuntimeValue.From("Add"), new RuntimeValue { Handle = made.Handle });
        Assert.Equal("fresh", World.Units[2].Name);
        session.Dynamic("Call", units, RuntimeValue.From("RemoveAt"), RuntimeValue.From(2));
        Assert.Equal(2, World.Units.Count);

        Assert.Throws<MissingMemberException>(() => session.Dynamic("Get", first, RuntimeValue.From("missing")));
        Assert.Throws<MissingMethodException>(() => session.Dynamic("Call", first, RuntimeValue.From("missing")));
        Assert.Throws<TypeLoadException>(() => session.Dynamic("TypeOf", null, RuntimeValue.From(""), RuntimeValue.From("No.Such.Type")));
        Assert.Throws<ArgumentException>(() => session.Dynamic("GetStatic", first, RuntimeValue.From("Units")));
    }

    [Fact]
    public void Calls_by_name_choose_the_overload_that_fits_the_arguments()
    {
        var session = new Session();
        var world = session.TypeOf(typeof(World));
        RuntimeValue Call(params RuntimeValue[] values) => session.Dynamic("CallStatic", world, values.Prepend(RuntimeValue.From("Pick")).ToArray()).Value!;
        Assert.Equal("int", Call(RuntimeValue.From(1)).Text);
        Assert.Equal("float", Call(RuntimeValue.From(1.5f)).Text);
        Assert.Equal("text", Call(RuntimeValue.From("one")).Text);
        // A C# literal such as 1.5 is a double; it fits the single-precision overload, never the integer one.
        Assert.Equal("float", Call(RuntimeValue.From(1.5)).Text);
        Assert.Equal("unit", Call(new RuntimeValue { Handle = session.Read("Last").Handle }).Text);
        Assert.Equal("mode:Hard", Call(Typed(RuntimeValue.From(2), typeof(Mode).FullName!)).Text);
        // An omitted trailing argument takes its declared default, and null fits only a reference parameter.
        Assert.Equal("scaled:6", session.Dynamic("CallStatic", world, RuntimeValue.From("Scale"), RuntimeValue.From(3)).Value!.Text);
        Assert.Equal("scaled:12", session.Dynamic("CallStatic", world, RuntimeValue.From("Scale"), RuntimeValue.From(3), RuntimeValue.From(4)).Value!.Text);
        Assert.Throws<AmbiguousMatchException>(() => Call(new RuntimeValue { IsNull = true }));
        Assert.Throws<MissingMethodException>(() => session.Dynamic("CallStatic", world, RuntimeValue.From("Scale"), RuntimeValue.From(2.5)));
        // A game exception reaches the script as its message, not as a crash.
        var error = Assert.Throws<InvalidOperationException>(() => session.Dynamic("CallStatic", world, RuntimeValue.From("Fail")));
        Assert.Contains("fixture failure", error.Message);
    }

    [Fact]
    public void Nullable_character_pointer_sized_and_boxed_arguments_roundtrip()
    {
        var session = new Session();
        Assert.True(session.Read("Bonus").IsNull);
        var bonus = session.Run(RuntimeMemberOperation.WriteField, session.Id("Bonus"), null, Typed(RuntimeValue.From(5), "System.Nullable`1<System.Int32>")).Value!;
        Assert.Equal(5, bonus.Get<int>()); Assert.Equal(5, World.Bonus);
        session.Run(RuntimeMemberOperation.WriteField, session.Id("Bonus"), null, new RuntimeValue { IsNull = true });
        Assert.Null(World.Bonus);

        Assert.Equal("q", session.Run(RuntimeMemberOperation.WriteField, session.Id("Letter"), null, Typed(RuntimeValue.From("q"), "System.Char")).Value!.Text);
        Assert.Equal('q', World.Letter);
        Assert.Throws<ArgumentException>(() => session.Run(RuntimeMemberOperation.WriteField, session.Id("Letter"), null, Typed(RuntimeValue.From("qq"), "System.Char")));
        Assert.Equal("77", session.Run(RuntimeMemberOperation.WriteField, session.Id("Address"), null, Typed(RuntimeValue.From("77"), "System.IntPtr")).Value!.Text);
        Assert.Equal(new IntPtr(77), World.Address);

        // An Object parameter receives a number or text boxed, and an existing delegate or null where one is declared.
        Assert.Equal("System.Int32:5", session.Invoke("Describe", ["System.Object"], null, RuntimeValue.From(5)).Value!.Text);
        Assert.Equal("System.String:hi", session.Invoke("Describe", ["System.Object"], null, RuntimeValue.From("hi")).Value!.Text);
        Assert.Equal("null", session.Invoke("Describe", ["System.Object"], null, new RuntimeValue { IsNull = true }).Value!.Text);
        Assert.Equal(0, session.Invoke("Run", ["System.Func`1<System.Int32>"], null, new RuntimeValue { IsNull = true }).Value!.Get<int>());
        var callback = session.Read("Callback");
        Assert.Equal(41, session.Invoke("Run", ["System.Func`1<System.Int32>"], null, new RuntimeValue { Handle = callback.Handle }).Value!.Get<int>());
    }

    public enum Mode { Easy = 1, Hard = 2 }
    public struct Tag { public int value; }
    public struct Shape
    {
        public int width, height; public string label;
        public Shape(int width, int height) { this.width = width; this.height = height; label = "new"; }
        public int Size() => width * height;
        public void Rename(string value) => label = value;
    }
    public class Entity { private int secret = 1; public int Secret() => secret; }
    public class Unit : Entity
    {
        public string Name = ""; public int Health;
        public Unit() { }
        public Unit(string name, int health) { Name = name; Health = health; }
        public int Boosted => Health + 5;
    }
    public static class World
    {
        public static List<Unit> Units = [];
        public static Unit? Last;
        public static Shape Area;
        public static Tag Marker;
        public static Dictionary<string, int> Scores = [];
        public static HashSet<string> Names = [];
        public static System.Collections.ObjectModel.Collection<int> Order = [];
        public static int? Bonus;
        public static char Letter;
        public static IntPtr Address;
        public static float Speed;
        public static Func<int> Callback = () => 41;
        public static void Reset()
        {
            Units = [new("alpha", 10), new("beta", 20)]; Last = Units[1];
            Area = new Shape(4, 3) { label = "first" }; Marker = new Tag { value = 3 };
            Scores = new() { ["alpha"] = 10, ["beta"] = 20, ["gamma"] = 30 }; Names = ["alpha", "beta", "gamma"]; Order = [1, 2, 3];
            Bonus = null; Letter = 'a'; Address = IntPtr.Zero; Speed = 1f;
        }
        public static bool TryFind(string name, out Unit? unit) { unit = Units.FirstOrDefault(item => item.Name == name); return unit is not null; }
        public static void Double(ref int count, ref float ratio) { count *= 2; ratio *= 2; }
        public static int Adopt(Unit unit) { Units.Add(unit); Last = unit; return unit.Health; }
        public static string Pick(int value) => "int";
        public static string Pick(float value) => "float";
        public static string Pick(string value) => "text";
        public static string Pick(Unit value) => "unit";
        public static string Pick(Mode value) => "mode:" + value;
        public static string Scale(int value, int factor = 2) => "scaled:" + value * factor;
        public static void Fail() => throw new InvalidOperationException("fixture failure");
        public static string Describe(object? value) => value is null ? "null" : value.GetType().FullName + ":" + value;
        public static int Run(Func<int>? callback) => callback?.Invoke() ?? 0;
    }
}

namespace TrainerStudio.App.Services;

public static partial class RuntimeHelperGenerator
{
    // Emitted for helpers of the managed runtimes, whose catalog carries the runtime's own entries. Framework
    // types are written with global:: because a readable SDK shares its namespace with the game's type names.
    private const string ExtendedSource = """
        /// <summary>A value the game returned from a member reached by name.</summary>
        public sealed class GameValue
        {
            private readonly ITrainerScriptApi _api;
            internal RuntimeValue Raw { get; }
            /// <summary>The values of ref and out parameters after a call, in parameter order.</summary>
            public IReadOnlyList<GameValue> Out { get; }
            internal GameValue(ITrainerScriptApi api, RuntimeValue raw, IReadOnlyList<GameValue>? output = null) { _api = api; Raw = raw; Out = output ?? global::System.Array.Empty<GameValue>(); }
            public bool IsNull => Raw.IsNull;
            /// <summary>The value's type in the game.</summary>
            public string TypeName => Raw.TypeName;
            /// <summary>The value as a number, text, bool, enum, by-value struct, GameObject or one of this helper's game types.</summary>
            public T As<T>() => GameRuntime.FromValue<T>(_api, Raw);
            /// <summary>The value as an object to pass on, or to reach further members of by name. Null stays null.</summary>
            public GameObject? Object => Raw.IsNull ? null : GameRuntime.Opaque(_api, Raw);
            public override string ToString() => Raw.IsNull ? "null" : Raw.Handle.Length != 0 ? Raw.TypeName :
                Raw.Components.Count != 0 ? "{" + string.Join(", ", Raw.Components.Select(part => part.Key + "=" + part.Value)) + "}" : Raw.Text;
        }
        /// <summary>Game types by name. The game resolves the name when a member is used, so a wrong name fails then, not when the script compiles.</summary>
        public sealed class GameDynamic
        {
            private readonly ITrainerScriptApi _api;
            internal GameDynamic(ITrainerScriptApi api) => _api = api;
            /// <summary>A loaded type by full name, such as "RoR2.Run" or "Outer+Nested". Use the two-argument form when several assemblies define it.</summary>
            public GameDynamicType Type(string typeName) => new(_api, "", typeName);
            /// <summary>A loaded type by assembly name (with or without .dll) and full type name.</summary>
            public GameDynamicType Type(string assembly, string typeName) => new(_api, assembly, typeName);
            /// <summary>The game type behind one of this helper's classes.</summary>
            public GameDynamicType Type<T>() where T : GameObject
            {
                string identity = GameRuntime.IdentityOf(typeof(T)); int split = identity.IndexOf('|');
                return new(_api, identity.Substring(0, split), identity.Substring(split + 1));
            }
        }
        /// <summary>Static members and constructors of a game type, by name.</summary>
        public sealed class GameDynamicType
        {
            private readonly ITrainerScriptApi _api;
            private readonly string _assembly, _name;
            private RuntimeTarget? _handle;
            private global::System.DateTime _used;
            internal GameDynamicType(ITrainerScriptApi api, string assembly, string name) { _api = api; _assembly = assembly ?? ""; _name = name ?? throw new global::System.ArgumentNullException(nameof(name)); }
            // The game releases a type reference after two idle minutes or when the script releases its handles.
            private RuntimeTarget Handle(bool fresh = false)
            {
                var now = global::System.DateTime.UtcNow;
                if (fresh || _handle is null || (now - _used).TotalSeconds > 60) _handle = GameRuntime.Target(GameRuntime.TypeOf(_api, _assembly, _name));
                _used = now;
                return _handle!;
            }
            private GameValue Run(Func<RuntimeTarget, GameValue> operation)
            {
                bool cached = _handle is not null;
                try { return operation(Handle()); }
                // A released reference is refused before anything runs, so resolving the type again is safe.
                catch (InvalidOperationException error) when (cached && error.Message.Contains("handle expired", StringComparison.Ordinal)) { return operation(Handle(fresh: true)); }
            }
            /// <summary>The game's System.Type object for this type, for a method that takes a Type.</summary>
            public GameObject TypeObject => new GameObject(_api, Handle());
            /// <summary>Reads a static field or property.</summary>
            public GameValue Get(string name) => Run(type => GameRuntime.Named(_api, "GetStatic", type, name));
            /// <summary>Writes a static field or property.</summary>
            public void Set(string name, object? value) => Run(type => GameRuntime.Named(_api, "SetStatic", type, name, value));
            /// <summary>Calls a static method. The game picks the overload that fits the arguments.</summary>
            public GameValue Call(string name, params object?[]? arguments) => Run(type => GameRuntime.Named(_api, "CallStatic", type, name, arguments ?? new object?[] { null }));
            /// <summary>Constructs an instance. Without arguments, a struct is created with every field at its default.</summary>
            public GameValue New(params object?[]? arguments) => Run(type => GameRuntime.NamedNew(_api, type, arguments ?? new object?[] { null }));
        }
        /// <summary>Instance members of one game object, by name: fields, properties and methods, including non-public and inherited ones.</summary>
        public sealed class GameDynamicObject
        {
            private readonly ITrainerScriptApi _api;
            private readonly RuntimeTarget _target;
            internal GameDynamicObject(ITrainerScriptApi api, RuntimeTarget target) { _api = api; _target = target; }
            /// <summary>Reads a field or property.</summary>
            public GameValue Get(string name) => GameRuntime.Named(_api, "Get", _target, name);
            /// <summary>Writes a field or property.</summary>
            public void Set(string name, object? value) => GameRuntime.Named(_api, "Set", _target, name, value);
            /// <summary>Calls a method. The game picks the overload that fits the arguments.</summary>
            public GameValue Call(string name, params object?[]? arguments) => GameRuntime.Named(_api, "Call", _target, name, arguments ?? new object?[] { null });
        }
        public static partial class GameObjectExtensions
        {
            /// <summary>Reaches this object's members by name: what the typed class does not list, such as members of generic and framework types.</summary>
            public static GameDynamicObject Dynamic(this GameObject value) => new(value.HelperApi,
                value.HelperTarget ?? throw new InvalidOperationException("This value is not an object in the game, so it has no members to reach."));
        }
        public sealed partial class GameCollection<T>
        {
            private RuntimeValue Item(T item)
            {
                string type = _elementType.Substring(_elementType.IndexOf('|') + 1);
                return type.Length == 0 ? GameRuntime.Argument(item) : GameRuntime.Value(item, type);
            }
            private GameValue Change(string method, params RuntimeValue[] arguments) => GameRuntime.NamedValues(_api, "Call",
                _target ?? throw new InvalidOperationException("The collection is null."), method, arguments);
            /// <summary>Adds an element through the collection's own Add method. Arrays have a fixed size and refuse it.</summary>
            public void Add(T item) => Change("Add", Item(item));
            /// <summary>Removes the first equal element through the collection's own Remove method.</summary>
            public bool Remove(T item) => Change("Remove", Item(item)).As<bool>();
            /// <summary>Removes the element at an index of a list.</summary>
            public void RemoveAt(int index) => Change("RemoveAt", RuntimeValue.From(index));
            /// <summary>Inserts an element at an index of a list.</summary>
            public void Insert(int index, T item) => Change("Insert", RuntimeValue.From(index), Item(item));
            /// <summary>Removes every element.</summary>
            public void Clear() => Change("Clear");
            /// <summary>Iterates every element in this live collection and returns a composable result for further chaining.</summary>
            public global::TrainerStudio.Core.IterationResult<T> ForEach(global::System.Action<T, int> action, bool continueOnError = false) =>
                global::TrainerStudio.Core.Iteration.ForEach(this, action, continueOnError, _api.Cancellation);
            /// <summary>Returns every element matching <paramref name="predicate"/>.</summary>
            public global::System.Collections.Generic.IReadOnlyList<T> FindAll(global::System.Func<T, bool> predicate)
            {
                global::System.ArgumentNullException.ThrowIfNull(predicate);
                var matches = new global::System.Collections.Generic.List<T>();
                foreach (var item in this)
                {
                    _api.Cancellation.ThrowIfCancellationRequested();
                    if (predicate(item)) matches.Add(item);
                }
                return matches;
            }
            /// <summary>Transforms every element into a new shape and returns a composable result.</summary>
            public global::TrainerStudio.Core.IterationResult<TResult> Map<TResult>(global::System.Func<T, TResult> selector, global::System.Func<T, bool>? where = null, bool continueOnError = false) =>
                global::TrainerStudio.Core.Iteration.Collect(this, selector, where, continueOnError, _api.Cancellation);
        }
        /// <summary>A game dictionary. Every member is one request to the game; Keys and Values read the whole dictionary.</summary>
        public sealed class GameDictionary<TKey, TValue> : GameObject, IGameRetarget
        {
            private readonly string _keyType, _valueType;
            internal GameDictionary(ITrainerScriptApi api, RuntimeTarget? target, string keyType, string valueType) : base(api, target) { _keyType = keyType; _valueType = valueType; }
            GameObject IGameRetarget.Retarget(RuntimeTarget target) => new GameDictionary<TKey, TValue>(_api, target, _keyType, _valueType);
            private RuntimeTarget Entries => _target ?? throw new InvalidOperationException("The dictionary is null.");
            private GameValue Run(string method, params RuntimeValue[] arguments) => GameRuntime.NamedValues(_api, "Call", Entries, method, arguments);
            private IReadOnlyList<TItem> Read<TItem>(string property) =>
                (GameRuntime.NamedValues(_api, "Get", Entries, property).Object ?? throw new InvalidOperationException("The dictionary returned no " + property + ".")).AsCollection<TItem>().ToList();
            public int Count => GameRuntime.NamedValues(_api, "Get", Entries, "Count").As<int>();
            public bool ContainsKey(TKey key) => Run("ContainsKey", GameRuntime.Value(key, _keyType)).As<bool>();
            public TValue this[TKey key]
            {
                get => Run("get_Item", GameRuntime.Value(key, _keyType)).As<TValue>();
                set => Run("set_Item", GameRuntime.Value(key, _keyType), GameRuntime.Value(value, _valueType));
            }
            public bool TryGetValue(TKey key, out TValue value)
            {
                if (!ContainsKey(key)) { value = default!; return false; }
                value = this[key]; return true;
            }
            public bool Remove(TKey key) => Run("Remove", GameRuntime.Value(key, _keyType)).As<bool>();
            public void Clear() => Run("Clear");
            public IReadOnlyList<TKey> Keys => Read<TKey>("Keys");
            public IReadOnlyList<TValue> Values => Read<TValue>("Values");
            /// <summary>Reads every key/value entry in this dictionary into a list.</summary>
            public global::System.Collections.Generic.IReadOnlyList<global::System.Collections.Generic.KeyValuePair<TKey, TValue>> AllEntries()
            {
                var keys = Keys;
                var entries = new global::System.Collections.Generic.List<global::System.Collections.Generic.KeyValuePair<TKey, TValue>>(keys.Count);
                foreach (var key in keys)
                {
                    _api.Cancellation.ThrowIfCancellationRequested();
                    entries.Add(new(key, this[key]));
                }
                return entries;
            }
            /// <summary>Iterates every key/value entry in this dictionary and runs <paramref name="action"/>.</summary>
            public global::TrainerStudio.Core.IterationResult<global::System.Collections.Generic.KeyValuePair<TKey, TValue>> ForEachEntry(global::System.Action<TKey, TValue> action, bool continueOnError = false)
            {
                global::System.ArgumentNullException.ThrowIfNull(action);
                return global::TrainerStudio.Core.Iteration.ForEach(AllEntries(), (entry, _) => action(entry.Key, entry.Value), continueOnError, _api.Cancellation);
            }
        }
        internal static partial class GameRuntime
        {
            private static RuntimeMemberResult Runtime(ITrainerScriptApi api, string intrinsic, RuntimeTarget? target, params RuntimeValue[] arguments)
            {
                try { return Call(api, RuntimeMemberOperation.InvokeMethod, Intrinsic(intrinsic), target, arguments); }
                catch (InvalidOperationException error) when (error.Message.Contains("TrainerStudio.Runtime", StringComparison.Ordinal))
                { throw new InvalidOperationException("The game is running an earlier Trainer Studio runtime that cannot do this. Restart the game, attach again and run the control once more.", error); }
            }
            internal static RuntimeValue TypeOf(ITrainerScriptApi api, string assembly, string name) =>
                Runtime(api, "TypeOf", null, RuntimeValue.From(assembly), RuntimeValue.From(name)).Value!;
            private static RuntimeValue TypeOf(ITrainerScriptApi api, string identity)
            {
                int split = identity.IndexOf('|');
                return TypeOf(api, identity.Substring(0, split), identity.Substring(split + 1));
            }
            private static GameValue Wrap(ITrainerScriptApi api, RuntimeMemberResult result) => new(api,
                result.Value ?? new RuntimeValue { TypeName = "System.Void", IsNull = true }, result.Items.Select(item => new GameValue(api, item)).ToArray());
            internal static GameValue NamedValues(ITrainerScriptApi api, string intrinsic, RuntimeTarget target, string name, params RuntimeValue[] arguments)
            {
                var values = new RuntimeValue[arguments.Length + 1];
                values[0] = RuntimeValue.From(name ?? throw new global::System.ArgumentNullException(nameof(name)));
                arguments.CopyTo(values, 1);
                return Wrap(api, Runtime(api, intrinsic, target, values));
            }
            internal static GameValue Named(ITrainerScriptApi api, string intrinsic, RuntimeTarget target, string name, params object?[] arguments) =>
                NamedValues(api, intrinsic, target, name, arguments.Select(Argument).ToArray());
            internal static GameValue NamedNew(ITrainerScriptApi api, RuntimeTarget type, object?[] arguments) =>
                Wrap(api, Runtime(api, "New", type, arguments.Select(Argument).ToArray()));
            // A script value for a member reached by name: the game decides the parameter it fits.
            internal static RuntimeValue Argument(object? value)
            {
                switch (value)
                {
                    case null: return new RuntimeValue { IsNull = true };
                    case GameValue passed: return Copy(passed.Raw);
                    case GameObject instance:
                        return instance.HelperLiteral is { } literal ? Copy(literal) :
                            instance.HelperTarget is { Handle.Length: > 0, Path.Count: 0 } held ? new RuntimeValue { Handle = held.Handle } : instance.ToRuntimeValue();
                    case string text: return RuntimeValue.From(text);
                    case GameVector2 vector: return Vector("UnityEngine.Vector2", vector.X, vector.Y);
                    case GameXnaVector2 vector: return Vector("Microsoft.Xna.Framework.Vector2", vector.X, vector.Y);
                    case GameVector3 vector: return Vector("UnityEngine.Vector3", vector.X, vector.Y, vector.Z);
                    case GameVector4 vector: return Vector("UnityEngine.Vector4", vector.X, vector.Y, vector.Z, vector.W);
                    case GameQuaternion rotation: return Vector("UnityEngine.Quaternion", rotation.X, rotation.Y, rotation.Z, rotation.W);
                    case IGameStruct structure: return structure.ToRuntimeValue(GameTypeName(value.GetType()));
                    case Enum item:
                        return new RuntimeValue { TypeName = GameTypeName(item.GetType()),
                            Text = Convert.ToString(Convert.ChangeType(item, Enum.GetUnderlyingType(item.GetType()), CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)! };
                    case bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or char:
                        return new RuntimeValue { TypeName = value.GetType().FullName!, Text = Text(value) };
                }
                throw new ArgumentException("A " + value.GetType().Name + " cannot be passed to the game. Pass a number, text, bool, enum, by-value struct or game object.");
            }
            private static string GameTypeName(global::System.Type type)
            {
                string? identity = (global::System.Attribute.GetCustomAttribute(type, typeof(GameTypeAttribute), false) as GameTypeAttribute)?.Identity;
                return identity is null ? type.FullName! : identity.Substring(identity.IndexOf('|') + 1);
            }
            internal static GameObject Box(ITrainerScriptApi api, object value)
            {
                var argument = Argument(value ?? throw new global::System.ArgumentNullException(nameof(value)));
                return argument.IsNull ? null! : argument.Handle.Length != 0 ? new GameObject(api, new RuntimeTarget { Handle = argument.Handle }) : new GameObject(argument, api);
            }
            internal static T NewDefault<T>(ITrainerScriptApi api) where T : GameObject
            {
                var created = Runtime(api, "New", Target(TypeOf(api, IdentityOf(typeof(T))))).Value!;
                return Create<T>(api, new RuntimeTarget { Handle = created.Handle });
            }
            static partial void ExactInstance(ITrainerScriptApi api, RuntimeValue resolved, string identity, ref bool? result) =>
                result = Runtime(api, "Call", Target(TypeOf(api, identity)), RuntimeValue.From("IsInstanceOfType"), new RuntimeValue { Handle = resolved.Handle }).Value!.Get<bool>();
            internal static IReadOnlyList<T> FindObjects<T>(ITrainerScriptApi api) where T : GameObject
            {
                var wanted = TypeOf(api, IdentityOf(typeof(T)));
                var found = Runtime(api, "CallStatic", Target(TypeOf(api, "", "UnityEngine.Object")), RuntimeValue.From("FindObjectsOfType"), new RuntimeValue { Handle = wanted.Handle }).Value!;
                if (found.IsNull) return global::System.Array.Empty<T>();
                return new GameCollection<T>(api, Target(found), item => item.IsNull ? null! : Create<T>(api, new RuntimeTarget { Handle = item.Handle }), "").ToList();
            }
        }
        """;
}

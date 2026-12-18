using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json.Nodes;
using Gdex.Config;

namespace Gdex.Games;

/// <summary>
/// Mines Slay the Spire 2's dataset out of its shipped managed assembly.
/// </summary>
/// <remarks>
/// <para>
/// All STS2-specific knowledge lives in this one file, mirroring how the sibling UE tool quarantines
/// its per-game decoding. Everything else in gdex is engine-generic.
/// </para>
/// <para>
/// Why reflection at all: the pack contains no card database. Every <c>.cs</c> file inside it is a
/// 1-byte placeholder, and the real definitions are C# classes — one per card, relic, monster and so
/// on — compiled into <c>sts2.dll</c>. The pack supplies the localized text and the art; the assembly
/// supplies the numbers. <c>ModelId</c> joins the two.
/// </para>
/// <para>
/// Two hazards shape the implementation, both of which crash the process rather than throwing, and
/// neither of which a <c>catch</c> can intercept. <c>Godot.NativeInterop</c> P/Invokes into symbols
/// exported by the Godot executable; in any other host those pointers are unbound, so touching them
/// is an access violation.
/// </para>
/// <list type="number">
/// <item>
/// Property getters are arbitrary code. STS2 has <c>string</c>-typed properties whose getters call
/// Godot's <c>StringExtensions.Capitalize</c>, so filtering on the declared type cannot make
/// invocation safe. Fields are therefore the default: reading one executes nothing, and
/// auto-properties still come through via their compiler-generated backing fields. Only the curated
/// data carriers in <see cref="MaterialisableTypeNames"/> have their getters invoked, because the
/// constructor leaves those fields null and they hold the dataset's numbers.
/// </item>
/// <item>
/// Static initializers are also arbitrary code, and reflection forces them to run before it will
/// read a field. Thirteen model types in this build have a <c>.cctor</c> that constructs a
/// <c>Godot.StringName</c>. These cannot be predicted without running them, so they are discovered
/// by crashing: the caller re-runs this miner with the offending type added to
/// <paramref name="skip"/> until it completes, and the losses are reported in the output.
/// </item>
/// </list>
/// </remarks>
public static class Sts2Models
{
    private const string ModelNamespace = "MegaCrit.Sts2.Core.Models";
    private const int MaxDepth = 3;
    private const int MaxCollectionItems = 64;

    /// <summary>Prefix marking a skip token as "this type's static initializer is fatal".</summary>
    public const string CctorToken = "cctor:";

    /// <summary>Prefix marking a skip token as "this property getter is fatal".</summary>
    public const string PropertyToken = "prop:";

    /// <summary>
    /// Pure data carriers whose getters are worth invoking despite the general ban on running game
    /// code.
    /// </summary>
    /// <remarks>
    /// Fields alone are safe but incomplete: a freshly constructed model leaves
    /// <c>_dynamicVars</c>, <c>_energyCost</c>, <c>_keywords</c> and <c>_tags</c> null, because the
    /// getters materialise them on first access. <c>_dynamicVars</c> in particular holds every
    /// magnitude a card deals — the damage, block and power values that join to the
    /// <c>{Damage}</c>-style placeholders in the pack's localisation text — so skipping it would
    /// discard the most valuable half of the dataset.
    ///
    /// These four types carry data only, and each was confirmed to materialise without touching the
    /// engine. Being wrong about one is survivable rather than fatal: the crash-and-learn loop skips
    /// the offending getter and reports it, so the failure mode is a documented gap.
    /// </remarks>
    private static readonly HashSet<string> MaterialisableTypeNames = new(StringComparer.Ordinal)
    {
        "DynamicVarSet", "LocString", "CardEnergyCost", "ModelId",
    };

    /// <summary>Collection getters worth materialising, matched by name.</summary>
    private static readonly HashSet<string> MaterialisablePropertyNames = new(StringComparer.Ordinal)
    {
        "Keywords", "CanonicalKeywords", "Tags",
    };

    /// <summary>
    /// Scalar getters worth invoking, listed per declaring type.
    /// </summary>
    /// <remarks>
    /// These carry data the constructor never writes to a field, because each concrete subclass
    /// overrides the getter to return a constant — a character's starting HP and a card pool's
    /// theme colour are declared this way. Listing them explicitly rather than allowing scalar
    /// getters generally is the point: an unrestricted rule would invoke
    /// <c>ActModel.DefeatedAllEnemiesAchievement</c>, a <c>string</c> getter that calls into Godot
    /// and takes the process with it. Every entry here was confirmed to return without touching the
    /// engine, and the crash-and-learn loop demotes any that stops being safe.
    /// </remarks>
    private static readonly Dictionary<string, HashSet<string>> MaterialisableScalarProperties = new(StringComparer.Ordinal)
    {
        ["CharacterModel"] = new(StringComparer.Ordinal)
        {
            "IsPlayable", "StartingHp", "StartingGold", "MaxEnergy", "BaseOrbSlotCount", "Gender",
        },
        ["CardPoolModel"] = new(StringComparer.Ordinal)
        {
            "Title", "EnergyColorName", "IsColorless", "DeckEntryCardColor",
        },
        ["RelicPoolModel"] = new(StringComparer.Ordinal) { "Title" },
        ["PotionPoolModel"] = new(StringComparer.Ordinal) { "Title" },
    };

    /// <summary>
    /// Godot types that are plain managed structs, safe to read despite the blanket engine ban.
    /// </summary>
    /// <remarks>
    /// <c>Godot.Color</c> is four floats with no native marshalling, and it carries the per-character
    /// theme colour. The ban exists for types that P/Invoke; this one does not.
    /// </remarks>
    private static readonly HashSet<string> SafeEngineValueTypes = new(StringComparer.Ordinal)
    {
        "Color", "Vector2", "Vector2I", "Vector3", "Vector3I",
    };

    /// <summary>
    /// Namespaces under <c>…Core.Models</c> that hold no data. Exception classes live beside the
    /// models but describe failures, not content.
    /// </summary>
    private static readonly HashSet<string> ExcludedGroups = new(StringComparer.Ordinal)
    {
        "Exceptions",
    };

    /// <summary>
    /// Types that are safe to load but meaningless to walk on a bare model: live run/combat state,
    /// and cross-references to other models, which would also cycle.
    /// </summary>
    private static readonly HashSet<string> DeniedTypeNames = new(StringComparer.Ordinal)
    {
        "Player", "CardPile", "Creature", "IRunState", "ICombatState", "ICardScope",
        "CardModel", "RelicModel", "MonsterModel", "PotionModel", "PowerModel",
        "EncounterModel", "EventModel", "EnchantmentModel", "AfflictionModel",
        "CardPoolModel", "RelicPoolModel", "PotionPoolModel", "AbstractModel",
    };

    /// <summary>
    /// Mines the dataset.
    /// </summary>
    /// <param name="skip">
    /// Tokens learned from previous crashed attempts: <c>cctor:&lt;full type name&gt;</c>.
    /// </param>
    /// <param name="progress">
    /// Written with the operation about to be attempted, before attempting it. When the process dies,
    /// this file names the culprit — the only way to identify an uncatchable failure.
    /// </param>
    public static JsonObject Mine(
        ModelsConfig config,
        ISet<string> skip,
        string? progress = null,
        TextWriter? log = null)
    {
        string assemblyDirectory = Path.GetFullPath(config.AssemblyDir);
        string assemblyPath = Path.Combine(assemblyDirectory, config.Assembly);

        if (!File.Exists(assemblyPath))
            throw new GdexException($"game assembly not found: {assemblyPath}");

        var context = new AssemblyLoadContext("sts2-models");
        context.Resolving += (loadContext, name) =>
        {
            string candidate = Path.Combine(assemblyDirectory, name.Name + ".dll");
            return File.Exists(candidate) ? loadContext.LoadFromAssemblyPath(candidate) : null;
        };

        var assembly = context.LoadFromAssemblyPath(assemblyPath);
        var types = LoadTypes(assembly);
        log?.WriteLine($"loaded {assembly.GetName().Name} {assembly.GetName().Version}: {types.Count} types");

        var guard = new CrashGuard(skip, progress);
        var groups = new JsonObject();
        int totalModels = 0;
        int totalFailures = 0;

        foreach (var (groupName, groupTypes) in GroupModelTypes(types))
        {
            var models = new JsonArray();
            var failures = new JsonArray();

            foreach (var type in groupTypes)
            {
                // A model whose own initializer is fatal cannot be constructed at all.
                if (!guard.TryPrepare(type))
                {
                    failures.Add($"{type.Name}: skipped, its static initializer crashes the runtime");
                    continue;
                }

                try
                {
                    object instance = Activator.CreateInstance(type, nonPublic: true)
                                      ?? throw new InvalidOperationException("constructor returned null");
                    models.Add(Describe(type, instance, assembly, guard));
                }
                catch (Exception ex)
                {
                    var cause = ex.InnerException ?? ex;
                    failures.Add($"{type.Name}: {cause.GetType().Name}: {cause.Message}");
                }
            }

            totalModels += models.Count;
            totalFailures += failures.Count;

            groups[groupName] = new JsonObject
            {
                ["typeCount"] = groupTypes.Count,
                ["reflected"] = models.Count,
                ["failed"] = failures.Count,
                ["models"] = models,
                ["failures"] = failures,
            };

            log?.WriteLine($"  {groupName}: {models.Count}/{groupTypes.Count} reflected");
        }

        return new JsonObject
        {
            ["assembly"] = new JsonObject
            {
                ["name"] = assembly.GetName().Name,
                ["version"] = assembly.GetName().Version?.ToString(),
                ["path"] = assemblyPath,
            },
            ["totals"] = new JsonObject
            {
                ["models"] = totalModels,
                ["failed"] = totalFailures,
            },
            // Explicit, machine-readable losses. A consumer must be able to tell a value that is
            // absent from one that was never readable.
            ["limitations"] = new JsonObject
            {
                ["fatalStaticInitializers"] = new JsonArray(
                    [.. skip.Where(token => token.StartsWith(CctorToken, StringComparison.Ordinal))
                            .Select(token => (JsonNode)JsonValue.Create(token[CctorToken.Length..]))]),
                ["note"] = "Types listed here construct Godot objects in their static initializer. " +
                           "Godot's native entry points are only bound inside the game executable, so " +
                           "touching them terminates any other host process. Fields declared on such a " +
                           "type are omitted from every model that inherits them; a model whose own " +
                           "initializer is fatal is omitted entirely.",
            },
            ["groups"] = groups,
        };
    }

    /// <summary>
    /// Gates every operation that runs game code, recording it first so an uncatchable crash can be
    /// attributed, and refusing operations already known to be fatal.
    /// </summary>
    private sealed class CrashGuard(ISet<string> skip, string? progressPath)
    {
        private readonly HashSet<string> _prepared = new(StringComparer.Ordinal);

        /// <summary>Operations refused because a previous attempt died on them.</summary>
        public SortedSet<string> Refused { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Announces an operation about to be attempted. Returns false when it is known-fatal, in
        /// which case the caller must not attempt it.
        /// </summary>
        /// <remarks>
        /// The write happens before the attempt because that file is the only evidence available
        /// afterwards: an access violation leaves no exception, no stack unwind and no chance to log.
        /// </remarks>
        public bool TryEnter(string token)
        {
            if (skip.Contains(token))
            {
                Refused.Add(token);
                return false;
            }

            if (progressPath is not null) File.WriteAllText(progressPath, token);
            return true;
        }

        /// <summary>
        /// Ensures a type is initialized. Returns false when its initializer is known to be fatal, in
        /// which case the type must not be touched at all.
        /// </summary>
        public bool TryPrepare(Type type)
        {
            string? name = type.FullName;
            if (name is null) return true;

            string token = CctorToken + name;
            if (skip.Contains(token))
            {
                Refused.Add(token);
                return false;
            }

            if (!_prepared.Add(name)) return true;
            if (!TryEnter(token)) return false;

            RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            return true;
        }
    }

    private static List<Type> LoadTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes().ToList();
        }
        catch (ReflectionTypeLoadException ex)
        {
            // A partially loadable assembly is still worth mining; missing types show up as absent
            // from the group counts.
            return ex.Types.Where(t => t is not null).Select(t => t!).ToList();
        }
    }

    /// <summary>
    /// Buckets model types by the namespace segment under <c>…Core.Models</c> — <c>Cards</c>,
    /// <c>Relics</c>, <c>Monsters</c> and so on — so new model families appear without a code change.
    /// </summary>
    private static SortedDictionary<string, List<Type>> GroupModelTypes(IEnumerable<Type> types)
    {
        var groups = new SortedDictionary<string, List<Type>>(StringComparer.Ordinal);

        foreach (var type in types)
        {
            if (type.Namespace is null) continue;
            if (!type.Namespace.StartsWith(ModelNamespace, StringComparison.Ordinal)) continue;
            if (!type.IsClass || type.IsAbstract || type.IsGenericTypeDefinition) continue;
            if (IsCompilerGenerated(type)) continue;

            string remainder = type.Namespace[ModelNamespace.Length..].TrimStart('.');
            string group = remainder.Length == 0 ? "_root" : remainder.Split('.')[0];
            if (ExcludedGroups.Contains(group)) continue;

            if (!groups.TryGetValue(group, out var bucket))
                groups[group] = bucket = [];

            bucket.Add(type);
        }

        foreach (var bucket in groups.Values)
            bucket.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

        return groups;
    }

    /// <summary>
    /// Compiler-generated closures and iterator state machines share the model namespaces. They are
    /// not data, and instantiating them throws.
    /// </summary>
    private static bool IsCompilerGenerated(Type type) =>
        type.Name.StartsWith('<') ||
        type.Name.Contains("__") ||
        type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false);

    private static JsonObject Describe(
        Type type, object instance, Assembly gameAssembly, CrashGuard guard)
    {
        var result = new JsonObject { ["type"] = type.Name };
        var errors = new JsonArray();

        foreach (var field in EnumerateFields(type, guard))
        {
            if (!IsSafeType(field.FieldType, gameAssembly)) continue;

            try
            {
                var value = ToJson(field.GetValue(instance), gameAssembly, guard, MaxDepth);
                if (value is not null) result[CleanFieldName(field.Name)] = value;
            }
            catch (Exception ex)
            {
                errors.Add($"{CleanFieldName(field.Name)}: {(ex.InnerException ?? ex).GetType().Name}");
            }
        }

        // Second pass: materialise the lazily built data carriers the fields leave null. These
        // getters win over any field of the same name, because the field is the unpopulated form.
        foreach (var property in type.GetProperties(
                     BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy))
        {
            if (!property.CanRead || property.GetIndexParameters().Length > 0) continue;
            if (!ShouldMaterialise(property, gameAssembly)) continue;

            string declaring = property.DeclaringType?.FullName ?? type.FullName ?? type.Name;
            if (!guard.TryEnter($"{PropertyToken}{declaring}.{property.Name}")) continue;

            try
            {
                var value = ToJson(property.GetValue(instance), gameAssembly, guard, MaxDepth);
                if (value is not null) result[property.Name] = value;
            }
            catch (Exception ex)
            {
                errors.Add($"{property.Name}: {(ex.InnerException ?? ex).GetType().Name}");
            }
        }

        if (errors.Count > 0) result["_unavailable"] = errors;
        return result;
    }

    /// <summary>
    /// Whether a property getter is worth running: only the curated data carriers, never arbitrary
    /// game logic.
    /// </summary>
    private static bool ShouldMaterialise(PropertyInfo property, Assembly gameAssembly)
    {
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;

        // Named per declaring type: the narrowest rule, used for getters that return a constant the
        // subclass overrides rather than a field the constructor writes.
        for (var declaring = property.DeclaringType; declaring is not null; declaring = declaring.BaseType)
        {
            if (declaring.Name is { } name &&
                MaterialisableScalarProperties.TryGetValue(name, out var allowed) &&
                allowed.Contains(property.Name))
            {
                return true;
            }
        }

        if (IsEngineType(type)) return false;
        if (MaterialisableTypeNames.Contains(type.Name)) return true;

        return MaterialisablePropertyNames.Contains(property.Name) &&
               IsSafeType(type, gameAssembly);
    }

    /// <summary>
    /// Every readable instance field on a type and its bases, skipping any level whose static
    /// initializer is fatal.
    /// </summary>
    private static IEnumerable<FieldInfo> EnumerateFields(Type type, CrashGuard guard)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
        {
            // Reflection runs a type's initializer before it will read a field declared there, so a
            // fatal level has to be stepped over entirely — its fields are simply unreachable.
            if (!guard.TryPrepare(current)) continue;

            foreach (var field in current.GetFields(
                         BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                         BindingFlags.DeclaredOnly))
            {
                if (field.IsStatic) continue;
                if (seen.Add(field.Name)) yield return field;
            }
        }
    }

    /// <summary>Turns <c>&lt;Rarity&gt;k__BackingField</c> back into <c>Rarity</c>.</summary>
    private static string CleanFieldName(string name)
    {
        if (!name.StartsWith('<')) return name;

        int end = name.IndexOf('>');
        return end > 1 ? name[1..end] : name;
    }

    /// <summary>
    /// Decides whether a member may be touched at all — the gate that keeps engine types out.
    /// </summary>
    private static bool IsSafeType(Type type, Assembly gameAssembly)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        if (IsScalar(type)) return true;
        if (IsEngineType(type)) return false;
        if (DeniedTypeNames.Contains(type.Name)) return false;

        if (type.IsArray)
            return IsSafeType(type.GetElementType()!, gameAssembly);

        if (type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type))
            return type.GetGenericArguments().All(argument => IsSafeType(argument, gameAssembly));

        // Game-owned value carriers (ModelId, LocString, CardEnergyCost, DynamicVar, …) are walked;
        // types from anywhere else are not.
        return type.Assembly == gameAssembly;
    }

    private static bool IsScalar(Type type) =>
        type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal);

    private static bool IsEngineType(Type type) =>
        type.Assembly.GetName().Name?.StartsWith("Godot", StringComparison.Ordinal) == true;

    /// <summary>
    /// Renders a plain engine struct. Colours become hex, which is what a web consumer wants;
    /// anything else falls back to its own formatting.
    /// </summary>
    private static JsonNode RenderEngineValue(object value, Type type)
    {
        if (type.Name != "Color") return JsonValue.Create(value.ToString());

        float Channel(string name) =>
            type.GetField(name)?.GetValue(value) is float component ? component : 0f;

        static int ToByte(float component) => (int)Math.Clamp(component * 255f + 0.5f, 0f, 255f);

        string hex = $"#{ToByte(Channel("R")):x2}{ToByte(Channel("G")):x2}{ToByte(Channel("B")):x2}";
        float alpha = Channel("A");

        return JsonValue.Create(alpha < 0.999f ? hex + $"{ToByte(alpha):x2}" : hex);
    }

    private static JsonNode? ToJson(
        object? value, Assembly gameAssembly, CrashGuard guard, int depth)
    {
        if (value is null) return null;

        var type = value.GetType();

        if (type.IsEnum) return JsonValue.Create(value.ToString());
        if (value is string text) return JsonValue.Create(text);
        if (value is bool flag) return JsonValue.Create(flag);
        if (value is decimal number) return JsonValue.Create((double)number);
        if (type.IsPrimitive) return JsonValue.Create(Convert.ToDouble(value));

        if (IsEngineType(type))
            return SafeEngineValueTypes.Contains(type.Name) ? RenderEngineValue(value, type) : null;

        if (DeniedTypeNames.Contains(type.Name)) return null;

        if (value is IEnumerable sequence)
            return SequenceToJson(sequence, gameAssembly, guard, depth);

        if (depth <= 0 || type.Assembly != gameAssembly) return JsonValue.Create(value.ToString());

        var carrier = new JsonObject();
        foreach (var field in EnumerateFields(type, guard))
        {
            if (!IsSafeType(field.FieldType, gameAssembly)) continue;

            try
            {
                var nested = ToJson(field.GetValue(value), gameAssembly, guard, depth - 1);
                if (nested is not null) carrier[CleanFieldName(field.Name)] = nested;
            }
            catch
            {
                // An unreadable nested field is simply omitted.
            }
        }

        return carrier.Count > 0 ? carrier : JsonValue.Create(value.ToString());
    }

    /// <summary>
    /// Renders a sequence. Keyed sequences — notably a card's dynamic variables, stored as
    /// <c>KeyValuePair&lt;string, DynamicVar&gt;</c> — become objects, since those are far more useful
    /// looked up by name than by position.
    /// </summary>
    private static JsonNode SequenceToJson(
        IEnumerable sequence, Assembly gameAssembly, CrashGuard guard, int depth)
    {
        var items = new List<object?>();
        foreach (object? item in sequence)
        {
            items.Add(item);
            if (items.Count >= MaxCollectionItems) break;
        }

        bool keyed = items.Count > 0 && items.All(item =>
            item is not null &&
            item.GetType().IsGenericType &&
            item.GetType().GetGenericTypeDefinition() == typeof(KeyValuePair<,>));

        if (keyed)
        {
            var map = new JsonObject();
            foreach (object? item in items)
            {
                var itemType = item!.GetType();
                object? key = itemType.GetProperty("Key")!.GetValue(item);
                object? mapped = itemType.GetProperty("Value")!.GetValue(item);
                if (key is null) continue;
                map[key.ToString()!] = ToJson(mapped, gameAssembly, guard, depth - 1);
            }

            return map;
        }

        var array = new JsonArray();
        foreach (object? item in items)
            array.Add(ToJson(item, gameAssembly, guard, depth - 1));

        return array;
    }
}

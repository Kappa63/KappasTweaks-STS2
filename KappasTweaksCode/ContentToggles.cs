using System.Collections;
using System.Reflection;
using BaseLib.Abstracts;
using BaseLib.Config;
using BaseLib.Patches.Content;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;

namespace KappasTweaks.KappasTweaksCode;

// Keeps a type out of its folder's toggle: shared plumbing other folders rely on.
[AttributeUsage(AttributeTargets.Class)]
public sealed class AlwaysOnAttribute : Attribute;

// Every folder under <Mod>Code/ that adds something to the game gets a toggle. A disabled folder skips its patches,
// drops out of the card/relic/potion pools and BaseLib's content lists, and its vanilla loc overrides fall back.
// Read once at startup, so changes need a restart. Other mods join with Register.
public static partial class ContentToggles
{
    public const string Reskins = "Reskins";
    // Vanilla loc overrides are renames unless their table is another folder's gameplay text.
    private static readonly Dictionary<string, string> _locOwners = new() { ["ascension"] = "Ascensions" };
    private static readonly Type[] _content =
    [
        typeof(CardModel), typeof(RelicModel), typeof(PotionModel), typeof(CustomCharacterModel),
        typeof(CustomEncounterModel), typeof(CustomAncientModel), typeof(CustomEventModel), typeof(CustomActModel),
    ];
    private static readonly AccessTools.FieldRef<LocTable, Dictionary<string, string>> _translations =
        AccessTools.FieldRefAccess<LocTable, Dictionary<string, string>>("_translations");

    private static readonly List<ToggledMod> _mods = [];
    private static HashSet<string> _offAtStart = [];
    private static KappasTweaksConfig? _config;

    public static IReadOnlyList<ToggledMod> Mods => _mods;

    // Patches wait until every mod has loaded, because whether vanilla mode applies decides which of them may run.
    public static void Register(Assembly assembly, Harmony harmony, Action? gameplayInit = null)
    {
        if (_config == null)
        {
            ModConfigRegistry.Register(MainFile.ModId, _config = new KappasTweaksConfig());
            _offAtStart = Disabled;
            foreach (Type plumbing in typeof(ContentToggles).GetNestedTypes(BindingFlags.NonPublic).Where(t => t.HasHarmonyAttribute()))
                harmony.CreateClassProcessor(plumbing).Patch();
        }
        string id = assembly.GetName().Name!;
        ToggledMod mod = new(id, $"{id}.{id}Code");
        List<Type> patches = [];
        foreach (Type type in AccessTools.GetTypesFromAssembly(assembly))
        {
            if (type.DeclaringType == typeof(ContentToggles))
                continue;
            string? category = mod.CategoryOf(type);
            bool patch = type.HasHarmonyAttribute();
            if (category != null && (patch || IsContent(type)))
                mod.Categories.Add(category);
            if (patch)
                patches.Add(type);
        }
        _mods.Add(mod);
        _pending.Add((mod, harmony, patches, gameplayInit));
        if (_decided)
            Decide(early: false);
    }

    public static bool IsOn(string key) => !Disabled.Contains(key);

    public static void Set(string key, bool on)
    {
        HashSet<string> off = Disabled;
        if (on) off.Remove(key);
        else off.Add(key);
        KappasTweaksConfig.Disabled = string.Join(',', off.Order());
    }

    private static HashSet<string> Disabled =>
        KappasTweaksConfig.Disabled.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();

    private static bool IsContent(Type type) => !type.IsAbstract && _content.Any(c => c.IsAssignableFrom(type));

    private static bool IsOff(Type type) => _mods.Any(m => m.CategoryOf(type) is { } c && m.IsOff(c));

    // Mods have registered and every model has been built, but nothing has read the pools yet.
    private static void Prune()
    {
        var pools = (IDictionary)AccessTools.Field(typeof(ModHelper), "_moddedContentForPools").GetValue(null)!;
        foreach (object pool in pools.Values)
            Traverse.Create(pool).Field("modelsToAdd").GetValue<List<Type>?>()?.RemoveAll(IsOff);
        CustomContentDictionary.CustomCharacters.RemoveAll(m => IsOff(m.GetType()));
        CustomContentDictionary.CustomEncounters.RemoveAll(m => IsOff(m.GetType()));
        CustomContentDictionary.CustomAncients.RemoveAll(m => IsOff(m.GetType()));
        CustomContentDictionary.ActCustomEvents.RemoveAll(m => IsOff(m.GetType()));
        CustomContentDictionary.SharedCustomEvents.RemoveAll(m => IsOff(m.GetType()));
        CustomContentDictionary.CustomActs.RemoveAll(m => IsOff(m.GetType()));
        if (!VanillaMode)
            foreach (ToggledMod mod in _mods)
                mod.StampVersion();
    }

    private static void RevertLoc(string language, Dictionary<string, LocTable> tables)
    {
        foreach ((string name, LocTable table) in tables)
        {
            string owner = _locOwners.GetValueOrDefault(name, Reskins);
            Dictionary<string, string>? vanilla = null;
            List<(ToggledMod Mod, Dictionary<string, string> Keys)> overrides = [];
            foreach (ToggledMod mod in _mods)
            {
                if (ReadTable($"res://{mod.Id}/localization/{language}/{name}.json") is not { } own)
                    continue;
                vanilla ??= ReadTable($"res://localization/{language}/{name}.json") ?? ReadTable($"res://localization/eng/{name}.json") ?? [];
                Dictionary<string, string> keys = own.Where(p => vanilla.ContainsKey(p.Key)).ToDictionary();
                if (keys.Count == 0)
                    continue;
                mod.Categories.Add(owner);
                overrides.Add((mod, keys));
            }
            Dictionary<string, string> live = _translations(table);
            foreach (string key in overrides.Where(o => o.Mod.IsOff(owner)).SelectMany(o => o.Keys.Keys).Distinct())
            {
                string value = vanilla![key];
                foreach ((ToggledMod mod, Dictionary<string, string> keys) in overrides)
                    if (!mod.IsOff(owner) && keys.TryGetValue(key, out string? own))
                        value = own;
                live[key] = value;
            }
        }
    }

    private static Dictionary<string, string>? ReadTable(string path)
    {
        if (!Godot.FileAccess.FileExists(path))
            return null;
        using Godot.FileAccess file = Godot.FileAccess.Open(path, Godot.FileAccess.ModeFlags.Read);
        return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(file.GetAsText());
    }

    public sealed class ToggledMod(string id, string root)
    {
        public string Id => id;
        public string Prefix => id.ToUpperInvariant() + "-";
        public SortedSet<string> Categories { get; } = [];

        public string Key(string category) => $"{id}.{category}";
        public bool IsOff(string category) => _offAtStart.Contains(Key(category));

        public string? CategoryOf(Type type)
        {
            for (Type? t = type; t != null; t = t.DeclaringType)
                if (t.IsDefined(typeof(AlwaysOnAttribute), false))
                    return null;
            string? ns = type.Namespace;
            if (ns == null || !ns.StartsWith(root + "."))
                return null;
            return ns[(root.Length + 1)..].Split('.')[0];
        }

        public string Label(string category) =>
            (LocManager.Instance == null ? null : LocString.GetIfExists("settings_ui", $"{Prefix}{StringHelper.Slugify(category)}.title")?.GetFormattedText())
            ?? System.Text.RegularExpressions.Regex.Replace(category, "(?<=[a-z])(?=[A-Z])", " ");

        public string Name => Manifest?.name ?? id;

        internal ModManifest? Manifest => ModManager.GetLoadedMods().FirstOrDefault(m => m.manifest?.id == id)?.manifest;

        // Peers only compare mod versions, so the gameplay toggles ride along and mismatched setups get refused
        // in the lobby instead of desyncing mid-run. Reskins are cosmetic and left out.
        public void StampVersion()
        {
            string[] off = Categories.Where(c => c != Reskins && IsOff(c)).ToArray();
            if (off.Length == 0 || Manifest is not { version: { } version } manifest)
                return;
            uint hash = 2166136261;
            foreach (char c in string.Join(',', off))
                hash = (hash ^ c) * 16777619;
            manifest.version = $"{version}+{hash & 0xFFFFFF:x6}";
        }
    }

    [HarmonyPatch(typeof(ModelDb), nameof(ModelDb.InitIds))]
    private static class PrunePatch
    {
        [HarmonyPostfix]
        private static void After() => Prune();
    }

    [HarmonyPatch(typeof(LocManager), "LoadTablesFromPath")]
    private static class LocPatch
    {
        [HarmonyPostfix]
        private static void After(string language,
            (Dictionary<string, LocTable> tables, bool overridesActive, List<LocValidationError> validationErrors) __result) =>
            RevertLoc(language, __result.tables);
    }
}

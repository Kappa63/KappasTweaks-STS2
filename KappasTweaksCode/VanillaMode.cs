using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Timeline;

namespace KappasTweaks.KappasTweaksCode;

// Vanilla mode: with every gameplay toggle off, the game runs as unmodded as far as saves and other players can tell.
// It uses the vanilla save folder, and our mods count as non-gameplay, so vanilla players can join. Only Reskins
// patches run, so a Reskins folder must stay purely visual: text and images, nothing that changes state or the network.
//
// It only turns on when all of these hold:
//  - every registered mod has all non-Reskins toggles off
//  - every other loaded mod is BaseLib or its helper, and they declare themselves non-gameplay
//  - it's decided right after mods load, before any save is touched
// After startup, the game's content and network type tables are checked for anything that isn't vanilla. If something
// is found, vanilla mode switches off before the profile loads, so the run uses the modded saves and vanilla peers
// get refused.
public static partial class ContentToggles
{
    private static readonly HashSet<string> _trusted = ["BaseLib", "BaseLibCompatibilityHelper"];
    private static readonly List<(ToggledMod Mod, Harmony Harmony, List<Type> Patches, Action? GameplayInit)> _pending = [];
    private static readonly Dictionary<ModManifest, bool> _affectedGameplay = [];
    private static bool _decided;

    public static bool VanillaMode { get; private set; }
    public static string VanillaStatus { get; private set; } = "Vanilla mode: undecided";

    private static void Decide(bool early)
    {
        if (!_decided)
        {
            _decided = true;
            string? blocker;
            try { blocker = early ? Blocker() : "decided too late"; }
            catch (Exception e) { blocker = "check failed: " + e.Message; }
            VanillaMode = blocker == null;
            if (VanillaMode)
            {
                foreach (ToggledMod mod in _mods)
                    if (mod.Manifest is { } manifest)
                    {
                        _affectedGameplay[manifest] = manifest.affectsGameplay;
                        manifest.affectsGameplay = false;
                    }
                UserDataPathProvider.IsRunningModded = false;
            }
            if (VanillaMode && VerifyPatch.TargetMethod() == null)
                Abort("can't verify this game version");
            else
                SetStatus(VanillaMode ? "Vanilla mode: on (vanilla saves, vanilla multiplayer)" : $"Vanilla mode: off ({blocker})");
        }
        else if (VanillaMode && _pending.Count > 0)
            Abort("a mod registered late");

        foreach ((ToggledMod mod, Harmony harmony, List<Type> patches, Action? gameplayInit) in _pending)
        {
            foreach (Type type in patches)
                if (VanillaMode ? mod.CategoryOf(type) == Reskins : mod.CategoryOf(type) is not { } c || !mod.IsOff(c))
                    harmony.CreateClassProcessor(type).Patch();
            if (!VanillaMode)
                gameplayInit?.Invoke();
        }
        _pending.Clear();
    }

    private static string? Blocker()
    {
        foreach (ToggledMod mod in _mods)
            if (mod.Categories.FirstOrDefault(c => c != Reskins && !mod.IsOff(c)) is { } on)
                return $"{mod.Id} {on} is on";
        foreach (Mod loaded in ModManager.GetLoadedMods())
        {
            string? id = loaded.manifest?.id;
            if (_mods.Any(m => m.Id == id))
                continue;
            if (id == null || !_trusted.Contains(id))
                return $"other mod loaded: {id ?? loaded.path}";
            if (loaded.manifest!.affectsGameplay)
                return $"{id} affects gameplay";
        }
        return null;
    }

    private static void Abort(string reason)
    {
        VanillaMode = false;
        foreach ((ModManifest manifest, bool affected) in _affectedGameplay)
            manifest.affectsGameplay = affected;
        UserDataPathProvider.IsRunningModded = true;
        SetStatus($"Vanilla mode: off ({reason})");
        MainFile.Logger.Error("[Toggles] Vanilla mode aborted: " + reason);
    }

    private static void SetStatus(string status)
    {
        VanillaStatus = status;
        MainFile.Logger.Info("[Toggles] " + status);
    }

    // Everything the game hashes or numbers for the network must come from the game itself.
    private static void Verify()
    {
        if (!VanillaMode)
            return;
        Assembly game = typeof(ModelDb).Assembly;
        string? foreign = ModelDb.All.Select(m => m.GetType()).Concat(EpochModel.AllEpochs)
            .Concat(NetTypes(typeof(MessageTypes))).Concat(NetTypes(typeof(ActionTypes)))
            .FirstOrDefault(t => t.Assembly != game)?.FullName;
        if (foreign != null)
            Abort("non-vanilla type " + foreign);
    }

    private static IEnumerable<Type> NetTypes(Type holder)
    {
        object cache = AccessTools.Field(holder, "_cache").GetValue(null) ?? throw new InvalidOperationException(holder.Name);
        return (List<Type>)AccessTools.Field(cache.GetType(), "_idToType").GetValue(cache)!;
    }

    // The game sets its modded flag right before this call; every mod has loaded and nothing has read a save yet.
    [HarmonyPatch]
    private static class DecidePatch
    {
        private static MethodBase? TargetMethod() => AccessTools.Method(typeof(SentryService), nameof(SentryService.DisableSentryIfModded));
        private static bool Prepare() => TargetMethod() != null;

        [HarmonyPrefix]
        private static void Before() => Decide(early: true);
    }

    // Fallback for a game version without the hook above; too late for vanilla mode, so it only applies patches.
    [HarmonyPatch(typeof(LocManager), nameof(LocManager.Initialize))]
    private static class LateDecidePatch
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Before() => Decide(early: false);
    }

    // Keeps every non-vanilla model out of the database, so content IDs and their network numbering match vanilla.
    [HarmonyPatch(typeof(ModelDb), nameof(ModelDb.Init))]
    private static class VanillaModelsPatch
    {
        [HarmonyPrefix]
        private static void Before(Type[]? injectedModelTypes)
        {
            if (!VanillaMode || injectedModelTypes != null)
                return;
            Assembly game = typeof(ModelDb).Assembly;
            AccessTools.Field(typeof(ModelDb), "_allAbstractModelSubtypes")
                .SetValue(null, ModelDb.AllAbstractModelSubtypes.Where(t => t.Assembly == game).ToArray());
        }
    }

    // Last step of the essential init: the content hash and both network type tables exist; the profile isn't loaded.
    [HarmonyPatch]
    private static class VerifyPatch
    {
        internal static MethodBase? TargetMethod() => AccessTools.Method(typeof(ActionTypes), nameof(ActionTypes.Initialize));
        private static bool Prepare() => TargetMethod() != null;

        [HarmonyPostfix]
        private static void After()
        {
            try { Verify(); }
            catch (Exception e) { Abort("verification failed: " + e.Message); }
        }
    }
}

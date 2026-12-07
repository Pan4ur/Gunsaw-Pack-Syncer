using System.Collections;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using GunsawMultiplayer;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace PackSync;

internal sealed class WeaponBridge
{
    internal const string Guid = "com.Jimmyking.CustomWeaponFramework";
    private static WeaponBridge? current;
    private readonly ManualLogSource log;
    private readonly MemoryAudio audio;
    private readonly MethodInfo loadWeapon;
    private readonly MethodInfo loadProjectile;
    private readonly MethodInfo registerProjectile;
    private readonly MethodInfo reload;
    private readonly FieldInfo loading;
    private readonly Type registry;
    private readonly Type assets;
    private readonly Type vfx;
    private readonly Type integration;
    private readonly Type weaponData;
    private readonly PropertyInfo weaponName;
    private readonly PropertyInfo weaponSprite;
    private readonly Dictionary<string, Pack> packs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Action<string>> pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Sprite>> effects = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Object> owned = new();
    private readonly Dictionary<WeaponPreset, string> retired = new();
    private bool managing;
    private bool needsReload;
    private int catalogVersion;
    private int loadedCatalogVersion = -1;
    private float reloadAt;
    private int generation;
    private long effectPixels;
    
    internal string Root { get; }

    internal WeaponBridge(Harmony harmony, PluginInfo plugin, ManualLogSource log, MemoryAudio audio)
    {
        this.log = log;
        this.audio = audio;
        var assembly = plugin.Instance.GetType().Assembly;
        Root = Path.Combine(Path.GetDirectoryName(assembly.Location), "CustomWeapons");
        assets = assembly.GetType("AssetManager", true);
        registry = assembly.GetType("CustomWeapons.HelperScripts.WeaponRegistry", true);
        vfx = assembly.GetType("CustomWeapons.HelperScripts.VFXLoaderService", true);
        var framework = assembly.GetType("CustomWeapons.WeaponFramework", true);
        var loader = assembly.GetType("CustomWeapons.AssetScripts.WeaponFileLoader", true);
        var weaponParser = assembly.GetType("CustomWeapons.AssetScripts.WeaponFileParser", true);
        var projectileParser = assembly.GetType("CustomWeapons.AssetScripts.ProjectileFileParser", true);
        weaponData = assembly.GetType("CustomWeaponData", true);
        weaponName = AccessTools.Property(weaponData, "Name");
        weaponSprite = AccessTools.Property(weaponData, "WeaponSprite");
        loadWeapon = Required(weaponParser, "ParseWeaponFile");
        loadProjectile = Required(projectileParser, "ParseProjectileFile");
        registerProjectile = Required(registry, "RegisterProjectile");
        reload = Required(framework, "ReloadCustomWeapons");
        loading = AccessTools.Field(framework, "_loading") ?? throw new MissingFieldException(framework.FullName, "_loading");

        var redirect = new HarmonyMethod(AccessTools.Method(typeof(MemoryFiles), nameof(MemoryFiles.RedirectReads)));
        harmony.Patch(loadWeapon, transpiler: redirect);
        harmony.Patch(loadProjectile, transpiler: redirect);
        foreach (var method in new[]
        {
            "ResolveAssetPath", "FindAnimationPath", "LoadSprite", "LoadAnimationFrames",
            "LoadAnimationFramesFromDirectory", "LoadNumberedFrameSequence", "LoadProjectileSprites", "LoadSpriteWithAutoScale"
        })
        harmony.Patch(Required(assets, method), transpiler: redirect);

        harmony.Patch(Required(loader, "LoadAllCustomWeapons"), prefix: new HarmonyMethod(Required(typeof(WeaponBridge), nameof(Load)).MakeGenericMethod(weaponData)));
        Patch(harmony, assets, "ResolveAssetPath", nameof(Resolve));
        Patch(harmony, assets, "LoadAudioClipAsync", nameof(LoadAudio));
        foreach (var method in new[] { "LoadSprite", "LoadSpriteWithAutoScale", "LoadProjectileSprites" })
        {
            var hook = method == "LoadProjectileSprites" ? nameof(TrackSpriteList) : nameof(TrackSprite);
            harmony.Patch(Required(assets, method), postfix: new HarmonyMethod(Required(typeof(WeaponBridge), hook)));
        }
        Patch(harmony, vfx, "LoadVFXFromCache", nameof(LoadEffect));
        Patch(harmony, vfx, "LoadVFXDynamic", nameof(LoadEffect));
        Patch(harmony, vfx, "LoadVFXDynamicAsync", nameof(LoadEffectAsync));
        Patch(harmony, vfx, "PreloadAllVFXAssetsAsync", nameof(PreloadVisuals));
        integration = assembly.GetType("CustomWeapons.BaseGameIntegrationService", true);
        Patch(harmony, integration, "LoadSprite", nameof(IntegrationSprite));
        current = this;
    }
    
    private static MethodInfo Required(Type type, string name) =>
        AccessTools.Method(type, name) ?? throw new MissingMethodException(type.FullName, name);

    private static void Patch(Harmony harmony, Type type, string target, string prefix) =>
        harmony.Patch(Required(type, target), prefix: new HarmonyMethod(Required(typeof(WeaponBridge), prefix)));

    internal void Mount(Pack pack, Action<string> status)
    {
        packs.Add(pack.Info.Name, pack);
        pending[pack.Info.Name] = status;
        effects.Clear();
        ScheduleReload();
    }

    internal void Tick(bool manage)
    {
        if (managing != manage)
        {
            managing = manage;
            ScheduleReload();
        }
        var manager = GameManager.main;
        if (!needsReload || manager == null || manager.allWeapons == null || (bool)loading.GetValue(null)) return;
        if (managing && loadedCatalogVersion == catalogVersion)
        {
            needsReload = false;
            ReportLoadedPacks();
            ClearMultiplayerWeaponCache();
            return;
        }
        if (Time.unscaledTime < reloadAt) return;
        needsReload = false;
        generation++;
        var existing = (IEnumerable) Required(registry, "GetAllCustomWeapons").Invoke(null, null);
        
        foreach (WeaponPreset preset in existing)
            if (preset != null)
                retired[preset] = preset.name;
        
        Required(registry, "RemoveCustomWeaponsFromGameManager").Invoke(null, null);
        Required(registry, "ClearCustomWeapons").Invoke(null, null);
        Required(assets, "ClearSpriteCache").Invoke(null, null);
        Required(vfx, "ClearCache").Invoke(null, null);
        Required(integration, "ClearCaches").Invoke(null, null);
     
        foreach (var asset in owned)
            if (asset != null)
                Object.Destroy(asset);
        
        owned.Clear();
        effectPixels = 0;
        effects.Clear();
        ClearMultiplayerWeaponCache();
        reload.Invoke(null, [(Action)FinishReload]);
    }

    private void FinishReload()
    {
        var manager = GameManager.main;
        if (manager == null || manager.allWeapons == null) 
            return;
        
        var replacements = manager.allWeapons
            .Where(preset => preset != null)
            .GroupBy(preset => preset.name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group
                .First(), StringComparer.OrdinalIgnoreCase);
        
        foreach (var body in Object.FindObjectsOfType<BodyScript>())
        {
            if (body.desiredStartWep != null && retired.TryGetValue(body.desiredStartWep, out var startingName))
                body.desiredStartWep = replacements.TryGetValue(startingName, out var starting) ? starting : null;
          
            if (body.weapons == null) 
                continue;
            
            var changed = false;
          
            for (var slot = 0; slot < body.weapons.Count; slot++)
            {
                var old = body.weapons[slot];
                if (old == null || !retired.TryGetValue(old, out var name)) 
                    continue;
                
                replacements.TryGetValue(name, out var replacement);
                body.weapons[slot] = replacement;
                if (replacement == null && slot < body.weaponAmmos.Count) 
                    body.weaponAmmos[slot] = 0;
                
                changed = true;
            }
            
            if (changed && body.weapon != null && body.weapon.stats != null && retired.ContainsKey(body.weapon.stats))
            {
                var slot = Mathf.Clamp(body.weapon.stats.slot, 0, body.weapons.Count - 1);
                var next = body.weapons[slot] != null ? slot : body.weapons.FindIndex(item => item != null);
             
                if (next >= 0) 
                    body.ChangeWeapon(next);
                else 
                    body.ChangeToUnarmed();
            }
        }
        
        foreach (var dropped in Object.FindObjectsOfType<DroppedWeapon>())
            if (dropped.stats != null && retired.TryGetValue(dropped.stats, out var droppedName))
                dropped.ChangeWeapon(replacements.TryGetValue(droppedName, out var replacement) ? replacement : null, dropped.ammoAmount);
        
        foreach (var preset in retired.Keys)
            if (preset != null) 
                Object.Destroy(preset);
        
        retired.Clear();
        ReportLoadedPacks();
        ClearMultiplayerWeaponCache();
    }

    private void ReportLoadedPacks()
    {
        if (!managing || pending.Count == 0) return;
        var loaded = (IDictionary)AccessTools.Field(registry, "_customWeaponDataMap").GetValue(null);
        var pathProperty = AccessTools.Property(weaponData, "FilePath");
        var paths = loaded.Values.Cast<object>().Select(data => pathProperty.GetValue(data) as string).Where(path => path != null).ToArray();
        foreach (var item in pending)
        {
            var pack = packs[item.Key];
            var root = MemoryFiles.Mount(pack) + Path.DirectorySeparatorChar;
            var count = paths.Count(path => path!.StartsWith(root, StringComparison.OrdinalIgnoreCase));
            item.Value(pack.Info.Name == PackFormat.SharedWeaponAssets ? "Effects ready" :
                count == 0 ? "No usable weapons" : $"Ready  ({count} weapons)");
        }
        pending.Clear();
    }

    private static void ClearMultiplayerWeaponCache()
    {
        RuntimePatches.ClearSpriteCaches();
        foreach (var field in new[] { "cache", "nameHashCache", "spriteHashCache" })
            if (AccessTools.Field(typeof(WeaponPresetProvider), field)?.GetValue(null) is IDictionary cache) 
                cache.Clear();
    }

    internal void Reset()
    {
        packs.Clear();
        pending.Clear();
        effects.Clear();
        ScheduleReload();
    }

    private void ScheduleReload()
    {
        catalogVersion++;
        needsReload = true;
        reloadAt = Time.unscaledTime + .35f;
    }

    private static bool Load<T>(ref List<T> __result)
    {
        var bridge = current;
        if (bridge == null || !bridge.managing) return true;
        __result = (List<T>)bridge.LoadFromMemory();
        bridge.loadedCatalogVersion = bridge.catalogVersion;
        return false;
    }

    private object LoadFromMemory()
    {
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(weaponData));
        var projectileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var weaponNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (GameManager.main?.allWeapons != null)
            foreach (var preset in GameManager.main.allWeapons)
                if (preset != null)
                    weaponNames.Add(preset.name);
        
        var ordered = packs.Values.OrderBy(pack => pack.Info.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var pack in ordered)
        {
            var root = MemoryFiles.Mount(pack);
            foreach (var path in MemoryFiles.GetFiles(root, "*.proj.txt"))
            {
                var name = Path.GetFileName(path);
                name = name.Substring(0, name.Length - ".proj.txt".Length);
                if (projectileNames.Contains(name)) continue;
                try
                {
                    var data = loadProjectile.Invoke(null, new object[] { path });
                    if (data == null) continue;
                    registerProjectile.Invoke(null, new[] { name, data });
                    projectileNames.Add(name);
                }
                catch (Exception ex) { log.LogWarning(name + " - " + ex.GetBaseException().Message); }
            }
        }

        foreach (var pack in ordered)
        {
            var root = MemoryFiles.Mount(pack);
            foreach (var path in MemoryFiles.GetFiles(root, "*.txt"))
            {
                if (path.EndsWith(".proj.txt", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var data = loadWeapon.Invoke(null, new object[] { path, root });
                    if (data == null) continue;
                    var name = weaponName.GetValue(data) as string;
                    var sprite = weaponSprite.GetValue(data) as Sprite;
                    if (string.IsNullOrWhiteSpace(name) || sprite == null || !weaponNames.Add(name!)) continue;
                    var namedSprite = Object.Instantiate(sprite);
                    namedSprite.name = "PackSync/" + PackFormat.Hash(PackKind.Weapon, name!, Array.Empty<byte>());
                    owned.Add(namedSprite);
                    weaponSprite.SetValue(data, namedSprite);
                    list.Add(data);
                }
                catch (Exception ex) { log.LogWarning(Path.GetFileName(path) + " - " + ex.GetBaseException().Message); }
            }
        }
        return list;
    }

    private static void TrackSprite(string __0, Sprite? __result)
    {
        if (current == null || !MemoryFiles.IsVirtual(__0) || __result == null) return;
        current.owned.Add(__result);
        current.owned.Add(__result.texture);
    }

    private static void TrackSpriteList(string __0, List<Sprite>? __result)
    {
        if (__result == null) return;
        foreach (var sprite in __result) TrackSprite(__0, sprite);
    }
    private static bool Resolve(string __0, string __1, ref string? __result)
    {
        var bridge = current;
        if (bridge == null || !bridge.managing && !MemoryFiles.IsVirtual(__1)) return true;
        var root = bridge.packs.TryGetValue(PackFormat.RootWeapons, out var shared) ? MemoryFiles.Mount(shared) : null;
        if (MemoryFiles.IsVirtual(__1))
        {
            __result = MemoryFiles.Resolve(__0, __1, root);
            return false;
        }
        __result = bridge.packs.Values.OrderBy(pack => pack.Info.Name, StringComparer.OrdinalIgnoreCase)
            .Select(pack => MemoryFiles.Resolve(__0, MemoryFiles.Mount(pack)))
            .FirstOrDefault(path => path != null);
        return false;
    }

    private static bool LoadAudio(string __0, ref Action<AudioClip?> __1, ref IEnumerator __result)
    {
        var bridge = current;
        if (bridge == null) return true;
        if (!MemoryFiles.IsVirtual(__0))
        {
            var generation = bridge.generation;
            var loaded = __1;
            __1 = clip =>
            {
                if (generation == bridge.generation && !bridge.managing) loaded(clip);
                else if (clip != null) Object.Destroy(clip);
            };
            return true;
        }
        __result = bridge.DecodeAudio(__0, __1);
        return false;
    }

    private IEnumerator DecodeAudio(string path, Action<AudioClip?> loaded)
    {
        if (!MemoryFiles.TryRead(path, out var bytes)) yield break;
        var version = generation;
        yield return audio.Decode(path, bytes, clip =>
        {
            if (clip == null) return;
            if (version == generation && managing)
            {
                owned.Add(clip);
                loaded(clip);
            }
            else Object.Destroy(clip);
        }, () => version == generation && managing);
    }

    private static bool PreloadVisuals(ref IEnumerator __result)
    {
        if (current?.managing != true) return true;
        __result = Array.Empty<object>().GetEnumerator();
        return false;
    }

    private static bool IntegrationSprite(string __0, ref Sprite? __result)
    {
        if (current?.managing != true) return true;
        if (string.IsNullOrEmpty(__0) || !PackFormat.SafePath(__0)) return false;
        __result = Resources.Load<Sprite>(__0) ?? current.FindEffect(__0).FirstOrDefault();
        return false;
    }

    private static bool LoadEffect(string __0, ref List<Sprite> __result)
    {
        var bridge = current;
        if (bridge == null || !bridge.managing) return true;
        __result = bridge.FindEffect(__0);
        return false;
    }

    private static bool LoadEffectAsync(string __0, Action<List<Sprite>> __1, ref IEnumerator __result)
    {
        List<Sprite> sprites = null!;
        if (!LoadEffect(__0, ref sprites)) return true;
        __result = Deliver(__1, sprites);
        return false;
    }

    private static IEnumerator Deliver(Action<List<Sprite>> callback, List<Sprite> sprites)
    {
        callback(sprites);
        yield break;
    }

    private List<Sprite> FindEffect(string path)
    {
        if (string.IsNullOrEmpty(path) || !PackFormat.SafePath(path)) return new();
        if (effects.TryGetValue(path, out var cached)) return cached;
        foreach (var pack in packs.Values.OrderBy(pack => pack.Info.Name, StringComparer.OrdinalIgnoreCase))
        {
            var filename = Path.GetFileNameWithoutExtension(path);
            var match = pack.Files.Keys.FirstOrDefault(key =>
                Path.GetFileName(key).Equals(path, StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                var firstFrame = pack.Files.Keys.FirstOrDefault(key => key.EndsWith(".png", StringComparison.OrdinalIgnoreCase) &&
                    Path.GetFileName(key).StartsWith(filename + "_", StringComparison.OrdinalIgnoreCase));
                if (firstFrame != null)
                {
                    var directory = Path.GetDirectoryName(firstFrame);
                    match = string.IsNullOrEmpty(directory) ? filename + ".png" : Path.Combine(directory, filename + ".png");
                }
            }
            
            var root = MemoryFiles.Mount(pack);
            var resolved = MemoryFiles.Resolve(match ?? path, root);
            if (resolved == null) 
                continue;
         
            var frames = MemoryFiles.DirectoryExists(resolved)
                ? MemoryFiles.GetFiles(resolved, "*.png")
                : MemoryFiles.GetFiles(Path.GetDirectoryName(resolved), Path.GetFileNameWithoutExtension(resolved) + "*.png");
            var pixels = frames.Sum(file => MemoryFiles.TryRead(file, out var bytes) ? PackFormat.PngArea(bytes) : 0L);
           
            if (pixels <= 0 || effectPixels + pixels > 32L * 1024 * 1024) 
                return [];
            
            var sprites = (List<Sprite>)Required(assets, "LoadProjectileSprites").Invoke(null, [resolved, 35f]);
            effectPixels += pixels;
           
            foreach (var sprite in sprites)
            {
                owned.Add(sprite);
                owned.Add(sprite.texture);
            }
            
            if (sprites.Count != 0) 
                return effects[path] = sprites;
        }
        
        return [];
    }
}
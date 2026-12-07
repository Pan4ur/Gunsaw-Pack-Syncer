using System.Collections;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace PackSync;

internal sealed class CharacterBridge
{
    internal const string Guid = "ru.org.grompe.GunsawCustomChar";
    private const string CharacterPreference = "charPrefab";

    private sealed record Installed(Dictionary<string, string> Config, Texture2D Sheet, Texture2D Portrait, SelectableCharacter Selection, GameObject? EditorPrefab, Dictionary<string, AudioClip> Sounds);
    private sealed record Saved(object? Config, object? Sheet, object? Portrait, object? Selection, object? EditorPrefab,
        bool KnownToMultiplayer, string? MultiplayerName);

    private static CharacterBridge? current;
    private readonly Dictionary<string, Installed> installed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Saved> saved = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> installing = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> failed = new(StringComparer.OrdinalIgnoreCase);
    private readonly IDictionary configs;
    private readonly IDictionary sheets;
    private readonly IDictionary portraits;
    private readonly IDictionary selections;
    private readonly IDictionary editor;
    private readonly MethodInfo loadPrefabs;
    private readonly MonoBehaviour runner;
    private readonly MemoryAudio audio;
    private readonly ManualLogSource log;
    private string? originalSelection;
    private int generation;

    internal CharacterBridge(Harmony harmony, PluginInfo plugin, MonoBehaviour runner, MemoryAudio audio, ManualLogSource log)
    {
        this.runner = runner;
        this.audio = audio;
        this.log = log;
        var type = plugin.Instance.GetType();
        Root = (string)Field(type, "PREFIX").GetValue(null);
        configs = (IDictionary)Field(type, "configs").GetValue(null);
        sheets = (IDictionary)Field(type, "chartexes").GetValue(null);
        portraits = (IDictionary)Field(type, "ychtexes").GetValue(null);
        selections = (IDictionary)Field(type, "ychs").GetValue(null);
        editor = (IDictionary)Field(type, "editorPrefabs").GetValue(null);
        loadPrefabs = AccessTools.Method(type, "loadPrefabs") ?? throw new MissingMethodException(type.FullName, "loadPrefabs");
        var loadSound = AccessTools.Method(type, "loadSound") ?? throw new MissingMethodException(type.FullName, "loadSound");
        harmony.Patch(loadSound, prefix: new HarmonyMethod(AccessTools.Method(typeof(CharacterBridge), nameof(SoundPrefix))));
        harmony.Patch(AccessTools.Method(type, "Update"), prefix: new HarmonyMethod(AccessTools.Method(typeof(CharacterBridge), nameof(UpdatePrefix))));
        current = this;
    }

    private static FieldInfo Field(Type type, string name) =>
        AccessTools.Field(type, name) ?? throw new MissingFieldException(type.FullName, name);

    internal string Root { get; }
    internal bool IsReady(string name) => installed.ContainsKey(name);
    internal bool IsUsingSyncedSheet(BodyScript body, string name) => installed.TryGetValue(name, out var item) && body.GetComponentsInChildren<SpriteRenderer>(true).Any(renderer => renderer.sprite != null && renderer.sprite.texture == item.Sheet);
    internal string CanonicalName(string name) => installed.TryGetValue(name, out var pack) ? pack.Selection.prefabPath : name;
    internal bool HasEditor(string name) => installed.TryGetValue(name, out var item) && item.EditorPrefab != null;
    internal bool IsLoading(string name) => installing.Contains(name);
    internal bool HasFailed(string name) => failed.Contains(name);

    internal void Mount(Pack pack, Action<bool> completed)
    {
        installing.Add(pack.Info.Name);
        runner.StartCoroutine(Install(pack, generation, completed));
    }

    private IEnumerator Install(Pack pack, int version, Action<bool> completed)
    {
        var config = PackFormat.CharacterConfig(pack);
        var sounds = new Dictionary<string, AudioClip>(StringComparer.OrdinalIgnoreCase);
        var soundFiles = new[] { "pain_sounds", "down_sounds", "headshot_sound" }
            .Where(config.ContainsKey).SelectMany(key => config[key].Split(','))
            .Where(pack.Files.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase).Take(20);
        foreach (var path in soundFiles)
        {
            if (version != generation) break;
            yield return audio.Decode(path, pack.Files[path], clip =>
            {
                if (clip == null) return;
                if (version == generation) sounds[path] = clip;
                else Object.Destroy(clip);
            }, () => version == generation);
        }
        if (version != generation)
        {
            foreach (var clip in sounds.Values) Object.Destroy(clip);
            yield break;
        }
        installing.Remove(pack.Info.Name);
        try
        {
            Register(pack, config, sounds);
            completed(true);
        }
        catch (Exception ex)
        {
            failed.Add(pack.Info.Name);
            foreach (var clip in sounds.Values) Object.Destroy(clip);
            log.LogWarning(pack.Info.Name + " — " + ex.GetBaseException().Message);
            completed(false);
        }
    }

    private void Register(Pack pack, Dictionary<string, string> config, Dictionary<string, AudioClip> sounds)
    {
        var name = pack.Info.Name;
        var editorPath = "Editor/" + name;
        var known = NetworkAvatarManager.knownCharacterPrefabs.Contains(name);
        NetworkAvatarManager.characterDisplayNames.TryGetValue(name, out var multiplayerName);
        var previous = new Saved(configs[name], sheets[name], portraits[name], selections[name], editor[editorPath], known, multiplayerName);
        Texture2D? sheet = null;
        Texture2D? portrait = null;
        Sprite? sprite = null;
        var modified = false;
        try
        {
            sheet = Texture(pack.Files["char.png"], name);
            portrait = Texture(pack.Files["ych.png"], name + " portrait");
            sprite = Sprite.Create(portrait, new Rect(0, 0, portrait.width, portrait.height), new Vector2(.5f, .5f), 28);
            var choice = new SelectableCharacter
            {
                name = Label(pack, "name.txt", name, 80),
                loreDescription = Label(pack, "lore.txt", "", 1000),
                gameplayDescription = "",
                prefabPath = name,
                charSprite = sprite
            };
            modified = true;
            configs[name] = config;
            sheets[name] = sheet;
            portraits[name] = portrait;
            selections[name] = choice;
            editor.Remove(editorPath);
            try { loadPrefabs.Invoke(null, new object[] { name }); }
            catch (Exception ex) { log.LogWarning(name + " editor preview — " + ex.GetBaseException().Message); }
            originalSelection ??= PlayerPrefs.GetString(CharacterPreference);
            if (!known) NetworkAvatarManager.knownCharacterPrefabs.Add(name);
            NetworkAvatarManager.characterDisplayNames[name] = choice.name;
            saved.Add(name, previous);
            installed.Add(name, new Installed(config, sheet, portrait, choice, editor[editorPath] as GameObject, sounds));
        }
        catch
        {
            if (modified) Restore(name, previous);
            if (sheet != null) Object.Destroy(sheet);
            if (portrait != null) Object.Destroy(portrait);
            if (sprite != null) Object.Destroy(sprite);
            throw;
        }
    }

    private static Texture2D Texture(byte[] bytes, string name)
    {
        var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false) { name = name, filterMode = FilterMode.Point };
        if (texture.LoadImage(bytes)) return texture;
        Object.Destroy(texture);
        throw new InvalidDataException("Unity rejected the PNG");
    }

    private static string Label(Pack pack, string path, string fallback, int limit)
    {
        if (!pack.Files.TryGetValue(path, out var bytes)) return fallback;
        var text = PackFormat.Text(bytes).Replace("<", "‹").Replace(">", "›").Trim();
        return text.Length == 0 ? fallback : text.Substring(0, Math.Min(text.Length, limit));
    }

    private static bool SoundPrefix(string __0, ref AudioClip? __result)
    {
        var bridge = current;
        if (bridge == null || bridge.installed.Count == 0) return true;
        var prefix = MemoryFiles.Normalize(bridge.Root) + Path.DirectorySeparatorChar;
        var path = MemoryFiles.Normalize(__0);
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        var relative = path.Substring(prefix.Length).Replace('\\', '/');
        var separator = relative.IndexOf('/');
        if (separator <= 0 || !bridge.installed.TryGetValue(relative.Substring(0, separator), out var pack)) return true;
        pack.Sounds.TryGetValue(relative.Substring(separator + 1), out var clip);
        __result = clip;
        return false;
    }

    private static bool UpdatePrefix()
    {
        var path = PlayerPrefs.GetString(CharacterPreference);
        return current == null || !current.installed.ContainsKey(path);
    }

    internal void Reset()
    {
        generation++;
        installing.Clear();
        failed.Clear();
        
        if (installed.Count == 0) return;
        RestoreLocalSelection();
        var textures = new HashSet<Texture2D>();
        
        foreach (var pair in installed)
        {
            Restore(pair.Key, saved[pair.Key]);
          
            var pack = pair.Value;
            if (pack.EditorPrefab != null)
                Object.Destroy(pack.EditorPrefab);
            
            foreach (var clip in pack.Sounds.Values) 
                Object.Destroy(clip);
            
            textures.Add(pack.Portrait);
            textures.Add(pack.Sheet);
        }
        
        foreach (var sprite in Resources.FindObjectsOfTypeAll<Sprite>())
            if (sprite != null && textures.Contains(sprite.texture)) 
                Object.Destroy(sprite);
        
        foreach (var texture in textures) 
            Object.Destroy(texture);
        
        RuntimePatches.ClearSpriteCaches();
        saved.Clear();
        installed.Clear();
        originalSelection = null;
    }

    private void RestoreLocalSelection()
    {
        var fallback = string.IsNullOrEmpty(originalSelection) ? "Enemies/BaseEnemy" : originalSelection;
        if (saved.TryGetValue(LocalPlayerReplication.selectedCharacterPrefab, out var selected) && selected.Selection == null)
            LocalPlayerReplication.selectedCharacterPrefab = fallback!;
        if (saved.TryGetValue(PlayerPrefs.GetString(CharacterPreference), out var preference) && preference.Selection == null)
            PlayerPrefs.SetString(CharacterPreference, fallback!);
    }

    private void Restore(string name, Saved previous)
    {
        Set(configs, name, previous.Config);
        Set(sheets, name, previous.Sheet);
        Set(portraits, name, previous.Portrait);
        Set(selections, name, previous.Selection);
        Set(editor, "Editor/" + name, previous.EditorPrefab);
        if (!previous.KnownToMultiplayer) NetworkAvatarManager.knownCharacterPrefabs.Remove(name);
        if (previous.MultiplayerName == null) NetworkAvatarManager.characterDisplayNames.Remove(name);
        else NetworkAvatarManager.characterDisplayNames[name] = previous.MultiplayerName;
    }

    private static void Set(IDictionary dictionary, string key, object? value)
    {
        if (value == null) 
            dictionary.Remove(key);
        else 
            dictionary[key] = value;
    }
}
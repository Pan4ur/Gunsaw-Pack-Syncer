using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using GunsawMultiplayer;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace PackSync;

[BepInPlugin(Guid, "Gunsaw Pack Sync", "1.0.0")]
[BepInDependency("com.gunsaw.multiplayer")]
[BepInDependency(WeaponBridge.Guid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(CharacterBridge.Guid, BepInDependency.DependencyFlags.SoftDependency)]
public sealed class PackSyncerPlugin : BaseUnityPlugin
{
    private const string Guid = "com.gunsaw.packsync";
    private readonly MemoryAudio audio = new();
    private PackSession? session;
    private ConfigEntry<PackPolicy>? policy;
    private ConfigEntry<bool>? shareMyPacks;
    private RuntimePatches? runtime;
    private PackSettingsMenu? settingsMenu;
    private WeaponBridge? weapons;
    private CharacterBridge? characters;
    private GameObject? overlay;
    private TextMeshProUGUI? status;
    private TMP_FontAsset? ownedFont;
    private float nextDisplay;

    private void Awake()
    {
        policy = Config.Bind("Lobby", "PackPolicy", PackPolicy.HostOnly, "HostOnly shares only the host’s packs. Everyone includes packs offered by other players. Applies to the next lobby.");
        shareMyPacks = Config.Bind("Client", "ShareMyPacks", true, "Allow sharing your locally installed packs when you join an Everyone lobby. When disabled, only packs approved by the host can be used during mp.");
      
        if (Chainloader.PluginInfos.TryGetValue(WeaponBridge.Guid, out var cwf))
            Setup(Guid + ".weapons", harmony => weapons = new WeaponBridge(harmony, cwf, Logger, audio));
      
        Type? characterPluginType = null;
        if (Chainloader.PluginInfos.TryGetValue(CharacterBridge.Guid, out var gpecc))
            Setup(Guid + ".characters", harmony =>
            {
                characters = new CharacterBridge(harmony, gpecc, this, audio, Logger);
                characterPluginType = gpecc.Instance.GetType();
            });
       
        session = new PackSession(Guid, Logger, () => policy.Value, () => shareMyPacks.Value, Scan, Activate, Clear);
        Setup(Guid + ".avatars", harmony => runtime = new RuntimePatches(harmony, characters, session, characterPluginType));
        Setup(Guid + ".menu", harmony => settingsMenu = new PackSettingsMenu(harmony, policy, shareMyPacks));
        MultiplayerApi.RegisterChatCommand("/packchar", SelectCharacter);
    }

    private void Setup(string id, Action<Harmony> install)
    {
        var harmony = new Harmony(id);
        try { install(harmony); }
        catch (Exception ex)
        {
            harmony.UnpatchSelf();
            Logger.LogError(ex.GetBaseException());
        }
    }

    private void SelectCharacter(string argument)
    {
        var name = argument.Trim();
        if (name.Length == 0)
        {
            var available = characters == null ? "" : string.Join(", ", characters.Names);
            MultiplayerApi.AddLocalChatMessage(available.Length == 0
                ? "No synced characters are ready."
                : "Use /packchar <folder name>. Ready: " + available);
        }
        else if (runtime?.TrySelect(name) != true)
            MultiplayerApi.AddLocalChatMessage("The character is unavailable or your body cannot switch right now.");
    }

    private Task<List<Pack>> Scan()
    {
        var roots = new List<(PackKind Kind, string Name, string Root, bool TopOnly)>();
        if (characters != null && Directory.Exists(characters.Root))
            foreach (var directory in Directory.GetDirectories(characters.Root, "char_*"))
                roots.Add((PackKind.Character, Path.GetFileName(directory), directory, false));
        
        if (weapons != null && Directory.Exists(weapons.Root))
        {
            roots.Add((PackKind.Weapon, PackFormat.RootWeapons, weapons.Root, true));
            var effects = Path.Combine(Path.GetDirectoryName(weapons.Root), PackFormat.SharedWeaponAssets);
            if (Directory.Exists(effects)) roots.Add((PackKind.Weapon, PackFormat.SharedWeaponAssets, effects, false));
            foreach (var directory in Directory.GetDirectories(weapons.Root))
            {
                var name = Path.GetFileName(directory);
                if (PlayerPrefs.GetInt("CWF_Pack_" + name, 1) == 1) roots.Add((PackKind.Weapon, name, directory, false));
            }
        }
        
        return Task.Run(() =>
        {
            var result = new List<Pack>();
            var total = 0;
            foreach (var root in roots.OrderBy(entry => entry.Kind).ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var pack = PackFormat.FromDirectory(root.Kind, root.Name, root.Root, root.TopOnly);
                    if (pack == null || result.Any(existing => existing.Info.Key.Equals(pack.Info.Key, StringComparison.OrdinalIgnoreCase))) 
                        continue;
                    
                    if (total + pack.Info.Size > PackFormat.MaxTotal || result.Count == PackFormat.MaxPacks) 
                        break;
                    
                    result.Add(pack);
                    total += pack.Info.Size;
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
                {
                    Logger.LogWarning(root.Name + " — " + ex.Message);
                }
            }
            return result;
        });
    }

    private void Activate(Pack pack, Action<string> status)
    {
        if (pack.Info.Kind == PackKind.Character)
        {
            if (characters == null) { status("Custom character mod absent"); return; }
            status("Preparing character");
            characters.Mount(pack, ok => status(ok ? "Ready" : "Activation failed"));
        }
        else
        {
            if (weapons == null) { status("Weapon framework absent"); return; }
            weapons.Mount(pack, status);
            MemoryFiles.AddPack(pack);
            status("Preparing weapons");
        }
    }

    private void Update()
    {
        if (session == null) 
            return;
        
        settingsMenu?.Tick();
        session.Tick();
        weapons?.Tick(session.EnforceWeaponCatalog);
        runtime?.Tick();
        
        if (Time.unscaledTime < nextDisplay) 
            return;
        
        nextDisplay = Time.unscaledTime + .15f;
        Show(session.Status());
    }

    private void Show(string text)
    {
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) 
            return;
        
        if (text.Length == 0)
        {
            if (overlay != null) overlay.SetActive(false);
            return;
        }
        
        if (overlay == null)
        {
            overlay = new GameObject("Pack Sync", typeof(Canvas), typeof(CanvasScaler));
            overlay.transform.SetParent(transform, false);
            var canvas = overlay.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 150;
            var scaler = overlay.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            var label = new GameObject("Transfer status", typeof(RectTransform), typeof(TextMeshProUGUI));
            label.transform.SetParent(overlay.transform, false);
            status = label.GetComponent<TextMeshProUGUI>();
            var rect = status.rectTransform;
            rect.anchorMin = rect.anchorMax = new Vector2(0, .5f);
            rect.pivot = new Vector2(0, .5f);
            rect.anchoredPosition = new Vector2(24, 0);
            rect.sizeDelta = new Vector2(620, 250);
           
            var font = TMP_Settings.defaultFontAsset;
            if (font == null)
            {
                ownedFont = TMP_FontAsset.CreateFontAsset(Font.CreateDynamicFontFromOSFont("Arial", 24));
                font = ownedFont;
            }
            
            status.font = font;
            status.richText = false;
            status.raycastTarget = false;
            status.fontSize = 23;
            status.alignment = TextAlignmentOptions.Left;
            status.color = new Color(.92f, .97f, 1f);
            status.outlineColor = new Color32(14, 23, 36, 255);
            status.outlineWidth = .2f;
        }
        overlay.SetActive(true);
        status!.text = text;
    }

    private void Clear()
    {
        runtime?.Reset();
        characters?.Reset();
        weapons?.Reset();
        MemoryFiles.Clear();
        audio.Dispose();
    }

    private void OnDestroy()
    {
        settingsMenu?.Dispose();
        session?.Clear();
        if (ownedFont != null) Destroy(ownedFont);
        audio.Dispose();
    }
}
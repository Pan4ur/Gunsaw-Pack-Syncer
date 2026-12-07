using System.Reflection;
using GunsawMultiplayer;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace PackSync;

internal sealed class RuntimePatches
{
    private sealed record Pending(
        Component Replica,
        ushort Peer,
        string Identity,
        string Path,
        float Since,
        bool FallbackShown);

    private const string Fallback = "Enemies/BaseEnemy";
    private static readonly Type? SessionType = typeof(MultiplayerApi).Assembly.GetType("MultiplayerSession");

    private static readonly MethodInfo? NameMethod =
        SessionType == null ? null : AccessTools.Method(SessionType, "PlayerName", [typeof(ushort)]);

    private static RuntimePatches? current;
    private readonly Dictionary<int, Pending> waiting = new();
    private readonly CharacterBridge? characters;
    private readonly PackSession session;
    private readonly MethodInfo createRemote;
    private readonly MethodInfo destroyRemote;
    private readonly FieldInfo remotePeer;
    private readonly MethodInfo? changeSpecies;
    private readonly MethodInfo? replaceBody;
    private readonly PropertyInfo? localReplica;
    private readonly Type localReplication;
    private BodyScript? patchedLocal;
    private string? pendingLocal;
    private string? pendingScene;
    private float nextSwitch;

    internal static void ClearSpriteCaches()
    {
        var utilities = typeof(MultiplayerApi).Assembly.GetType("NetworkAvatarUtilities");
        if (utilities == null)
            return;

        foreach (var name in new[] { "spriteIdCache", "textureSignatureCache", "spriteCache" })
            if (AccessTools.Field(utilities, name)?.GetValue(null) is System.Collections.IDictionary cache)
                cache.Clear();
    }

    internal static string? PeerName(ushort peer) => NameMethod?.Invoke(null, new object[] { peer }) as string;

    internal RuntimePatches(Harmony harmony, CharacterBridge? characters, PackSession session, Type? characterPlugin)
    {
        this.characters = characters;
        this.session = session;
        var assembly = typeof(MultiplayerApi).Assembly;
        var replication = assembly.GetType("NetworkAvatarReplication", true);
        localReplication = assembly.GetType("LocalPlayerReplication", true);
        createRemote = AccessTools.Method(replication, "CreateRemote") ??
                       throw new MissingMethodException("NetworkAvatarReplication.CreateRemote");
        destroyRemote = AccessTools.Method(replication, "DestroyRemote") ??
                        throw new MissingMethodException("NetworkAvatarReplication.DestroyRemote");
        remotePeer = AccessTools.Field(replication, "remotePeerId") ??
                     throw new MissingFieldException("NetworkAvatarReplication.remotePeerId");
        changeSpecies = AccessTools.Method(localReplication, "ChangeSpeciesFromMap");
        replaceBody = AccessTools.Method(localReplication, "ReplaceLocalBody");
        localReplica = AccessTools.Property(localReplication, "Instance");
        harmony.Patch(createRemote,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(RuntimePatches), nameof(CreatePrefix))));
        if (characterPlugin != null)
        {
            var resourcesPatch =
                characterPlugin.GetNestedType("CustomResources", BindingFlags.Public | BindingFlags.NonPublic);
            var prefix = resourcesPatch == null ? null : AccessTools.Method(resourcesPatch, "Prefix");
            if (prefix != null)
                harmony.Patch(prefix,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(RuntimePatches), nameof(FilterResources))));
        }

        current = this;
    }

    private static bool IsCharacter(string? path) => path?.StartsWith("char_", StringComparison.Ordinal) == true;

    private static bool FilterResources(ref string __1)
    {
        var bridge = current;
        if (bridge == null || MultiplayerApi.Offline || !bridge.session.EnforceCharacterCatalog)
            return true;
        var editor = __1.StartsWith("Editor/", StringComparison.Ordinal);
        var name = editor ? __1.Substring(7) : __1;
        if (!IsCharacter(name))
            return true;

        if (bridge.characters?.IsReady(name) == true && (!editor || bridge.characters.HasEditor(name)))
        {
            __1 = (editor ? "Editor/" : "") + bridge.characters.CanonicalName(name);
            return true;
        }

        __1 = editor ? "Editor/Enemies/BaseEnemy" : Fallback;
        return true;
    }

    private static bool CreatePrefix(Component __instance, ref string __0)
    {
        var bridge = current;
        if (bridge == null || MultiplayerApi.Offline)
            return true;
        var split = __0.IndexOf('\n');
        if (split < 1)
            return true;
        var id = __instance.GetInstanceID();
        var path = __0.Substring(split + 1);

        if (!IsCharacter(path) || bridge.characters?.IsReady(path) == true)
        {
            bridge.waiting.Remove(id);
            if (IsCharacter(path))
                __0 = __0.Substring(0, split + 1) + bridge.characters!.CanonicalName(path);
            return true;
        }

        if (bridge.characters == null || !PackFormat.ValidName(PackKind.Character, path))
        {
            bridge.waiting.Remove(id);
            __0 = __0.Substring(0, split + 1) + Fallback;
            return true;
        }

        if (!bridge.waiting.TryGetValue(id, out var item) || item.Identity != __0)
        {
            var peer = (ushort)bridge.remotePeer.GetValue(__instance);
            item = new Pending(__instance, peer, __0, path, Time.unscaledTime, false);
            bridge.waiting[id] = item;
            bridge.session.PrioritizeCharacter(path);
            bridge.destroyRemote.Invoke(__instance, null);
        }

        if (item.FallbackShown || !bridge.UseFallback(item))
            return false;

        bridge.waiting[id] = item with { FallbackShown = true };

        __0 = __0.Substring(0, split + 1) + Fallback;
        return true;
    }

    private bool UseFallback(Pending item)
    {
        if (characters!.HasFailed(item.Path))
            return true;

        if (characters.IsLoading(item.Path) || session.IsExpectedCharacter(item.Path))
            return false;

        if (!session.CatalogReady)
            return Time.unscaledTime - item.Since > 12;

        if (MultiplayerApi.IsHost && !session.Managing)
            return false;

        if (session.Policy == PackPolicy.HostOnly)
            return true;

        return Time.unscaledTime - item.Since > (session.IsCompatible(item.Peer) ? 45 : 8);
    }

    internal void Tick()
    {
        if (MultiplayerApi.Offline)
            return;

        var body = PlayerScript.player?.bodyScript;
        if (body == null)
            return;

        var peers = MultiplayerApi.GetConnectedPeerIds();

        foreach (var pair in waiting.ToArray())
        {
            var item = pair.Value;
            if (item.Replica == null || !peers.Contains(item.Peer))
            {
                waiting.Remove(pair.Key);
                continue;
            }

            if (characters?.IsReady(item.Path) == true || !item.FallbackShown && UseFallback(item))
                createRemote.Invoke(item.Replica, [item.Identity, body]);
        }

        if (characters == null || !session.EnforceCharacterCatalog || Time.unscaledTime < nextSwitch)
            return;

        var species = body.speciesName;
        var scene = body.gameObject.scene.name;
        if (pendingScene != scene)
            pendingLocal = null;

        if (IsCharacter(species) && patchedLocal != body)
        {
            nextSwitch = Time.unscaledTime + .5f;
            if (characters.IsReady(species))
            {
                if (characters.IsUsingSyncedSheet(body, species))
                {
                    patchedLocal = body;
                    pendingLocal = null;
                    return;
                }

                var player = PlayerScript.player;
                var replica = localReplica?.GetValue(null);
                if (replica == null || replaceBody == null || !body.isAlive || body.inVehicle)
                    return;
                replaceBody.Invoke(replica,
                    [player, body, (Vector2)body.transform.position, true, characters.CanonicalName(species)]);

                if (PlayerScript.player?.bodyScript != body)
                {
                    patchedLocal = PlayerScript.player?.bodyScript;
                    pendingLocal = null;
                }
            }

            else if (!characters.IsLoading(species) && !session.IsExpectedCharacter(species))
            {
                session.PrioritizeCharacter(species);
                if (TryChange(body, Fallback))
                {
                    pendingLocal = species;
                    pendingScene = scene;
                    patchedLocal = null;
                }
            }
        }
        else if (pendingLocal != null && characters.IsReady(pendingLocal))
        {
            nextSwitch = Time.unscaledTime + .5f;
            if (TryChange(body, characters.CanonicalName(pendingLocal)))
            {
                pendingLocal = null;
                patchedLocal = PlayerScript.player?.bodyScript;
            }
        }
    }

    private bool TryChange(BodyScript body, string path) => changeSpecies?.Invoke(null, [body, path]) is true;

    internal bool TrySelect(string name)
    {
        var body = PlayerScript.player?.bodyScript;
        if (body == null || characters?.IsReady(name) != true)
            return false;

        if (!TryChange(body, characters.CanonicalName(name)))
            return false;

        patchedLocal = PlayerScript.player?.bodyScript;
        pendingLocal = null;
        return true;
    }

    internal void Reset()
    {
        if (patchedLocal != null && IsCharacter(patchedLocal.speciesName))
            TryChange(patchedLocal, Fallback);

        waiting.Clear();
        patchedLocal = null;
        pendingLocal = null;
        pendingScene = null;
        nextSwitch = 0;
    }
}
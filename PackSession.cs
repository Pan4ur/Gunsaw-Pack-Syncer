using BepInEx.Logging;
using GunsawMultiplayer;
using UnityEngine;

namespace PackSync;

public enum PackPolicy : byte { HostOnly = 1, Everyone = 2 }

internal sealed class PackSession
{
    private enum Message : byte { Offer = 1, Catalog, Request, Part, Withdraw }
    
    private sealed record Entry(ushort Owner, PackInfo Info);
    
    private sealed class Download(ushort peer, Entry entry, float now)
    {
        internal readonly ushort Peer = peer;
        internal readonly Entry Entry = entry;
        internal readonly byte[] Bytes = new byte[entry.Info.Size];
        internal readonly bool[] Received = new bool[(entry.Info.Size + Chunk - 1) / Chunk];
        internal int FirstMissing;
        internal int WindowEnd;
        internal int Count;
        internal float LastProgress = now;
        internal float RequestAt;
    }

    private const int Chunk = 8 * 1024;
    private const int Window = 12;
    private readonly AddonChannel channel;
    private readonly ManualLogSource log;
    private readonly Action<Pack, Action<string>> activate;
    private readonly Action reset;
    private readonly Func<PackPolicy> getPolicy;
    private readonly Func<bool> shareMyPacks;
    private readonly Func<Task<List<Pack>>> scan;
    private readonly Dictionary<string, Pack> local = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Pack> available = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Entry> catalog = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ushort, Entry[]> offers = new();
    private readonly Dictionary<ushort, Queue<(Pack Pack, int Index)>> outgoing = new();
    private readonly Dictionary<ushort, float> announcements = new();
    private readonly HashSet<(ushort, string)> failed = new();
    private readonly Dictionary<ushort, string> peerNames = new();
    private readonly HashSet<string> priorityCharacters = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(float Until, string Text)> notices = new();
    private Task<List<Pack>>? scanning;
    private bool inLobby;
    private bool hasCatalog;
    private bool offeredLocalPacks;
    private int revision;
    private ushort localId;
    private ushort hostId;
    private Download? download;
    private float nextOffer;
    private float started;

    internal PackPolicy Policy { get; private set; }
    internal bool Managing => inLobby && (!MultiplayerApi.IsHost || scanning == null);
    internal bool CatalogReady => MultiplayerApi.IsHost || hasCatalog;
    internal bool HandshakeExpired => Time.unscaledTime - started > 12f;
    private bool ReceiveOnly => !MultiplayerApi.IsHost && !shareMyPacks();
    internal bool EnforceCharacterCatalog => Managing && (CatalogReady || ReceiveOnly && HandshakeExpired);
    internal bool EnforceWeaponCatalog => Managing && (CatalogReady || ReceiveOnly || !HandshakeExpired);

    internal PackSession(string guid, ManualLogSource log, Func<PackPolicy> getPolicy, Func<bool> shareMyPacks, Func<Task<List<Pack>>> scan,
        Action<Pack, Action<string>> activate, Action reset)
    {
        this.log = log;
        this.getPolicy = getPolicy;
        this.shareMyPacks = shareMyPacks;
        this.scan = scan;
        this.activate = activate;
        this.reset = reset;
        channel = MultiplayerApi.RegisterChannel(guid, 2, Receive, peer => announcements.Remove(peer));
    }

    internal void PrioritizeCharacter(string name)
    {
        if (priorityCharacters.Count < PackFormat.MaxPacks) priorityCharacters.Add(name);
    }

    internal bool IsExpectedCharacter(string name) =>
        catalog.TryGetValue("1/" + name, out var entry) && !failed.Contains((hostId, entry.Info.Hash));

    internal bool IsCompatible(ushort peer) => channel.GetCompatiblePeerIds().Contains(peer);

    internal void Tick()
    {
        var online = !MultiplayerApi.Offline;
        var nextLocal = MultiplayerApi.LocalPeerId;
        var nextHost = MultiplayerApi.HostPeerId;
        if (inLobby && (!online || nextLocal != localId || nextHost != hostId)) Clear();
        if (!online || nextLocal == 0 || nextHost == 0) return;
        var now = Time.unscaledTime;
        if (!inLobby)
        {
            started = now;
            inLobby = true;
            localId = nextLocal;
            hostId = nextHost;
            Policy = MultiplayerApi.IsHost ? getPolicy() : PackPolicy.HostOnly;
            scanning = scan();
        }
        if (scanning?.IsCompleted == true)
        {
            if (scanning.Status == TaskStatus.RanToCompletion)
                foreach (var pack in scanning.Result)
                {
                    local[pack.Info.Hash] = pack;
                    if (MultiplayerApi.IsHost && Fits(pack.Info)) Accept(new Entry(localId, pack.Info), pack);
                }
            else log.LogWarning(scanning.Exception?.GetBaseException().Message ?? "Pack scan cancelled");
            scanning = null;
        }

        var peers = channel.GetCompatiblePeerIds();
        foreach (var player in announcements.Keys.Concat(offers.Keys).Concat(outgoing.Keys).Distinct().Except(peers).ToArray())
        {
            announcements.Remove(player);
            offers.Remove(player);
            outgoing.Remove(player);
            failed.RemoveWhere(item => item.Item1 == player);
        }

        if (MultiplayerApi.IsHost && scanning == null)
        {
            foreach (var player in peers)
            {
                if (announcements.TryGetValue(player, out var when) && when > now) continue;
                if (Send(player, Message.Catalog, writer =>
                    {
                        writer.Write((byte)Policy);
                        writer.Write(revision);
                        WriteEntries(writer, catalog.Values);
                    })) announcements[player] = now + 5;
            }
        }
        else if (ReceiveOnly)
        {
            if (offeredLocalPacks && Send(hostId, Message.Withdraw, _ => { }))
                offeredLocalPacks = false;
            outgoing.Clear();
            nextOffer = 0;
        }
        else if (!MultiplayerApi.IsHost && hasCatalog && Policy == PackPolicy.Everyone && scanning == null && nextOffer <= now)
        {
            if (Send(hostId, Message.Offer, writer => WriteEntries(writer, local.Values.Select(pack => new Entry(localId, pack.Info)))))
            {
                offeredLocalPacks = true;
                nextOffer = now + 5;
            }
        }

        var sendBudget = 24;
        foreach (var player in peers.Where(outgoing.ContainsKey).OrderBy(id => (id + Time.frameCount) % 65536))
        {
            var queue = outgoing[player];
            for (var sent = 0; sent < 4 && sendBudget > 0 && queue.Count > 0; sent++, sendBudget--)
            {
                var item = queue.Peek();
                if (!SendPart(player, item.Pack, item.Index)) break;
                queue.Dequeue();
            }
            if (queue.Count == 0) outgoing.Remove(player);
        }

        if (download != null && (!peers.Contains(download.Peer) || now - download.LastProgress > 35))
            Fail("Transfer interrupted");
        
        if (download == null && scanning == null)
        {
            var candidates = MultiplayerApi.IsHost
                ? offers.Values.SelectMany(entries => entries)
                : catalog.Values;
            
            var next = candidates.Where(entry =>
                MultiplayerApi.IsHost ? Fits(entry.Info) && !failed.Contains((entry.Owner, entry.Info.Hash))
                : !available.ContainsKey(entry.Info.Hash) && !failed.Contains((hostId, entry.Info.Hash)))
                .OrderBy(entry => entry.Info.Kind)
                .ThenByDescending(entry => priorityCharacters.Contains(entry.Info.Name))
                .FirstOrDefault();
            
            if (next != null)
            {
                if (!MultiplayerApi.IsHost && local.TryGetValue(next.Info.Hash, out var pack) && pack.Info == next.Info)
                {
                    Accept(next, pack);
                }
                else
                {
                    download = new Download(MultiplayerApi.IsHost ? next.Owner : hostId, next, now);
                }
            }
        }

        if (download != null && now >= download.RequestAt)
        {
            var pending = download;
            if (pending.FirstMissing >= pending.WindowEnd)
                pending.WindowEnd = Math.Min(pending.FirstMissing + Window, pending.Received.Length);
            
            var indices = Enumerable.Range(pending.FirstMissing, pending.WindowEnd - pending.FirstMissing)
                .Where(index => !pending.Received[index]).ToArray();
            
            if (Send(pending.Peer, Message.Request, writer =>
                {
                    WriteHash(writer, pending.Entry.Info.Hash);
                    writer.Write((byte)indices.Length);
                    foreach (var index in indices) writer.Write((ushort)index);
                }))
                pending.RequestAt = now + 1.5f;
        }
    }

    private bool Fits(PackInfo info) => !catalog.ContainsKey(info.Key) && !available.ContainsKey(info.Hash) &&
        catalog.Count < PackFormat.MaxPacks && catalog.Values.Sum(entry => entry.Info.Size) + info.Size <= PackFormat.MaxTotal;

    private void Accept(Entry entry, Pack pack)
    {
        void Report(string status)
        {
            if (entry.Owner != localId) Notice(Name(entry.Owner) + "  |  " + pack.Info.Name + "  |  " + status);
        }

        try { activate(pack, Report); }
        catch (Exception ex)
        {
            log.LogWarning(pack.Info.Name + " - " + ex.GetBaseException().Message);
            Report("Activation failed");
        }

        available[pack.Info.Hash] = pack;
        if (MultiplayerApi.IsHost)
        {
            catalog.Add(entry.Info.Key, entry);
            revision++;
            announcements.Clear();
        }
    }

    private void Receive(ushort sender, byte[] payload)
    {
        if (!inLobby || MultiplayerApi.Offline || MultiplayerApi.LocalPeerId != localId || MultiplayerApi.HostPeerId != hostId) return;
        try
        {
            using var stream = new MemoryStream(payload, false);
            using var reader = new BinaryReader(stream);
            switch ((Message)reader.ReadByte())
            {
                case Message.Catalog when !MultiplayerApi.IsHost && sender == hostId:
                    ReadCatalog(reader);
                    break;
                case Message.Offer when MultiplayerApi.IsHost && Policy == PackPolicy.Everyone && !offers.ContainsKey(sender):
                    offers[sender] = ReadEntries(reader, sender);
                    break;
                case Message.Withdraw when MultiplayerApi.IsHost && Policy == PackPolicy.Everyone:
                    RequireEnd(reader);
                    offers.Remove(sender);
                    if (download?.Peer == sender) download = null;
                    break;
                case Message.Request:
                    ReadRequest(sender, reader);
                    break;
                case Message.Part when download?.Peer == sender:
                    ReadPart(reader);
                    break;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or OverflowException)
        {
            if (download?.Peer == sender && payload.Length > 0 && payload[0] == (byte)Message.Part)
                Fail("Invalid pack");
        }
    }

    private void ReadCatalog(BinaryReader reader)
    {
        var policy = (PackPolicy)reader.ReadByte();
        var version = reader.ReadInt32();
        if (policy is not (PackPolicy.HostOnly or PackPolicy.Everyone) || version < 0 || hasCatalog && (version <= revision || Policy != policy)) 
            return;
        
        var entries = ReadEntries(reader, null);
        if (policy == PackPolicy.HostOnly && entries.Any(entry => entry.Owner != hostId))
            return;
        
        var next = entries.ToDictionary(entry => entry.Info.Key, StringComparer.OrdinalIgnoreCase);
      
        if (catalog.Any(pair => !next.TryGetValue(pair.Key, out var entry) || pair.Value != entry))
            return;
        
        foreach (var entry in entries)
            catalog[entry.Info.Key] = entry;
        
        Policy = policy;
        revision = version;
        hasCatalog = true;
    }

    private static Entry[] ReadEntries(BinaryReader reader, ushort? expectedOwner)
    {
        var count = reader.ReadByte();
        if (count > PackFormat.MaxPacks) 
            throw new InvalidDataException("Pack count");
        
        var entries = new Entry[count];
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        for (var i = 0; i < count; i++)
        {
            var owner = reader.ReadUInt16();
            var kind = (PackKind)reader.ReadByte();
            var name = PackFormat.ReadText(reader, 256);
            var hash = ReadHash(reader);
            var size = reader.ReadInt32();
            var info = new PackInfo(kind, name, hash, size);
            if (owner == 0 || expectedOwner.HasValue && owner != expectedOwner.Value || !PackFormat.ValidName(kind, name) || size is < 2 or > PackFormat.MaxPack || (total += size) > PackFormat.MaxTotal || !keys.Add(info.Key) || !hashes.Add(hash))
                throw new InvalidDataException("Invalid pack manifest");
            
            entries[i] = new Entry(owner, info);
        }
        
        RequireEnd(reader);
        return entries;
    }

    private static void WriteEntries(BinaryWriter writer, IEnumerable<Entry> values)
    {
        var entries = values.ToArray();
        writer.Write((byte)entries.Length);
        foreach (var entry in entries)
        {
            writer.Write(entry.Owner);
            writer.Write((byte)entry.Info.Kind);
            PackFormat.WriteText(writer, entry.Info.Name);
            WriteHash(writer, entry.Info.Hash);
            writer.Write(entry.Info.Size);
        }
    }

    private void ReadRequest(ushort sender, BinaryReader reader)
    {
        var hash = ReadHash(reader);
        var source = MultiplayerApi.IsHost ? available : local;
        if ((!MultiplayerApi.IsHost && (ReceiveOnly || !offeredLocalPacks || sender != hostId || Policy != PackPolicy.Everyone || !hasCatalog)) || !source.TryGetValue(hash, out var pack)) 
            return;
        
        var count = reader.ReadByte();
        if (count is 0 or > Window || reader.BaseStream.Length - reader.BaseStream.Position != count * 2)
            return;
       
        if (!outgoing.TryGetValue(sender, out var queue))
            outgoing[sender] = queue = new Queue<(Pack Pack, int Index)>();
        
        for (var i = 0; i < count; i++)
        {
            var index = reader.ReadUInt16();
            if (index * Chunk >= pack.Info.Size || queue.Count >= Window * 2 || queue.Any(x => x.Index == index && x.Pack == pack)) 
                continue;
            
            queue.Enqueue((pack, index));
        }
    }

    private bool SendPart(ushort peer, Pack pack, int index) => Send(peer, Message.Part, writer =>
    {
        WriteHash(writer, pack.Info.Hash);
        writer.Write((ushort)index);
        writer.Write(pack.Bytes, index * Chunk, Math.Min(Chunk, pack.Info.Size - index * Chunk));
    });

    private void ReadPart(BinaryReader reader)
    {
        var target = download!;
        if (ReadHash(reader) != target.Entry.Info.Hash) return;
        var index = reader.ReadUInt16();
        if (index >= target.Received.Length || target.Received[index]) 
            return;
        
        var offset = index * Chunk;
        var length = Math.Min(Chunk, target.Bytes.Length - offset);
        if (reader.BaseStream.Length - reader.BaseStream.Position != length || reader.Read(target.Bytes, offset, length) != length) 
            throw new InvalidDataException("Chunk size");
        
        target.Count += length;
        target.Received[index] = true;
        target.LastProgress = Time.unscaledTime;
      
        while (target.FirstMissing < target.Received.Length && target.Received[target.FirstMissing])
            target.FirstMissing++;
        
        if (target.Count == target.Bytes.Length)
        {
            var pack = PackFormat.Decode(target.Entry.Info, target.Bytes);
            download = null;
            Accept(target.Entry, pack);
        }
        else if (target.FirstMissing >= target.WindowEnd)
            target.RequestAt = 0;
    }

    private bool Send(ushort peer, Message type, Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)type);
        write(writer);
        return stream.Length <= AddonChannel.MaxPayloadBytes && channel.TrySend(peer, stream.ToArray());
    }

    private static string ReadHash(BinaryReader reader) => BitConverter.ToString(PackFormat.ReadExact(reader, 32)).Replace("-", "");

    private static void WriteHash(BinaryWriter writer, string hash)
    {
        for (var i = 0; i < 64; i += 2) writer.Write(Convert.ToByte(hash.Substring(i, 2), 16));
    }

    private static void RequireEnd(BinaryReader reader)
    {
        if (reader.BaseStream.Position != reader.BaseStream.Length) throw new InvalidDataException("Trailing data");
    }

    private void Fail(string reason)
    {
        var item = download!;
        failed.Add((item.Peer, item.Entry.Info.Hash));
        Notice(Name(item.Entry.Owner) + "  |  " + item.Entry.Info.Name + "  |  " + reason);
        download = null;
    }

    private void Notice(string text)
    {
        if (notices.Count == 5) notices.RemoveAt(0);
        notices.Add((Time.unscaledTime + 7, text));
    }

    private string Name(ushort peer)
    {
        var displayName = RuntimePatches.PeerName(peer);
        if (!string.IsNullOrWhiteSpace(displayName)) peerNames[peer] = displayName!;
        return peerNames.TryGetValue(peer, out var name) ? name : "Player " + peer;
    }

    internal string Status()
    {
        if (!inLobby) return "";
        notices.RemoveAll(item => item.Until < Time.unscaledTime);
        var lines = new List<string>();
        if (scanning != null) lines.Add("Scanning installed packs...");
        if (!CatalogReady && !HandshakeExpired) lines.Add("Waiting for the host’s pack list...");
        if (download != null)
        {
            var info = download.Entry.Info;
            var pct = download.Count * 100L / info.Size;
            lines.Add($"{Name(download.Entry.Owner)}  ·  {info.Name}\nReceiving  {pct}%  ({download.Count / 1024} / {(info.Size + 1023) / 1024} KiB)");
        }
        lines.AddRange(notices.Select(item => item.Text));
        return string.Join("\n", lines);
    }

    internal void Clear()
    {
        if (inLobby) reset();
        inLobby = false;
        hasCatalog = false;
        offeredLocalPacks = false;
        scanning = null;
        local.Clear();
        available.Clear();
        catalog.Clear();
        offers.Clear();
        outgoing.Clear();
        announcements.Clear();
        failed.Clear();
        peerNames.Clear();
        priorityCharacters.Clear();
        notices.Clear();
        revision = 0;
        nextOffer = 0;
        download = null;
    }
}
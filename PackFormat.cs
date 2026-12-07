using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PackSync;

internal enum PackKind : byte { Character = 1, Weapon = 2 }

internal sealed record PackInfo(PackKind Kind, string Name, string Hash, int Size)
{
    internal string Key => ((byte)Kind).ToString() + "/" + Name;
}

internal sealed record Pack(PackInfo Info, byte[] Bytes, IReadOnlyDictionary<string, byte[]> Files);

internal static class PackFormat
{
    internal const int MaxPack = 16 * 1024 * 1024;
    internal const int MaxTotal = 96 * 1024 * 1024;
    internal const int MaxPacks = 64;
    internal const int MaxFiles = 1536;
    internal const string SharedWeaponAssets = "Visual Effects";
    internal const string RootWeapons = "CustomWeapons root";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly byte[] PngSignature = {137, 80, 78, 71, 13, 10, 26, 10};
    private static readonly Regex Number = new(@"(?<![\w.])[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?(?![\w.])", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> ProjectileModifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "ExplodeOnImpact", "ApplyFireDebuff", "ProjectileDynamicSpeed", "ProjectileRicochet",
        "AddLineTrail", "AddVFX", "ProjectileHoming", "ProjectilePenetration", "ProjectileMovementPattern",
        "PersistentTrail", "SelfDamageModifier"
    };
    private static readonly HashSet<string> GamePrefabs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Spawnables/HitSpark", "Spawnables/BloodSplashGoreBleed", "Spawnables/BloodSplashWater"
    };

    internal static bool SafePath(string path)
    {
        if (path.Length is < 1 or > 180 || path.Any(c => char.IsControl(c) || "<>:\"\\|?*".Contains(c))) return false;
        return path.Split('/').All(part => part.Length > 0 && part == part.Trim() && !part.EndsWith("."));
    }

    internal static bool ValidName(PackKind kind, string name) =>
        SafePath(name) && !name.Contains('/') && name.Length <= 64 && Utf8.GetByteCount(name) <= 128 &&
        (kind == PackKind.Weapon || kind == PackKind.Character && name.StartsWith("char_", StringComparison.Ordinal) && name.Length > 5);

    internal static string Hash(PackKind kind, string name, byte[] bytes)
    {
        using var sha = SHA256.Create();
        var header = Utf8.GetBytes(((byte)kind) + "/" + name + "\0");
        sha.TransformBlock(header, 0, header.Length, null, 0);
        sha.TransformFinalBlock(bytes, 0, bytes.Length);
        return BitConverter.ToString(sha.Hash!).Replace("-", "");
    }

    internal static void WriteText(BinaryWriter writer, string value)
    {
        var encoded = Utf8.GetBytes(value);
        writer.Write((ushort)encoded.Length);
        writer.Write(encoded);
    }

    internal static string ReadText(BinaryReader reader, int maxBytes)
    {
        var size = reader.ReadUInt16();
        if (size > maxBytes) throw new InvalidDataException("Text limit");
        return Utf8.GetString(ReadExact(reader, size));
    }

    internal static byte[] ReadExact(BinaryReader reader, int size)
    {
        var bytes = reader.ReadBytes(size);
        if (bytes.Length != size) throw new EndOfStreamException();
        return bytes;
    }

    internal static Pack? FromDirectory(PackKind kind, string name, string root, bool topOnly = false)
    {
        if (!ValidName(kind, name) || !Directory.Exists(root) || IsLink(root)) return null;
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(root);
        var size = 0;
        var inspected = 0;
        while (pending.Count != 0 && inspected < MaxFiles * 4)
        {
            var directory = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (++inspected > MaxFiles * 4) return null;
                var path = file.Substring(root.Length + 1).Replace('\\', '/');
                if (!AllowedPath(kind, path) || IsLink(file)) continue;
                var length = new FileInfo(file).Length;
                if (length <= 0 || length > Limit(path)) continue;
                byte[] bytes;
                using (var stream = File.OpenRead(file))
                using (var reader = new BinaryReader(stream))
                {
                    if (stream.Length != length) continue;
                    bytes = ReadExact(reader, (int)length);
                }
                if (!Validate(kind, path, bytes, out _)) continue;
                if (kind == PackKind.Weapon && IsDefinition(path))
                {
                    var lines = WeaponLines(bytes);
                    if (!IsWeaponDefinition(path, lines)) continue;
                    bytes = Utf8.GetBytes(string.Join("\n", lines));
                }
                size += bytes.Length + Utf8.GetByteCount(path) + 6;
                if (files.Count >= MaxFiles || size > MaxPack - 2) return null;
                files[path] = bytes;
            }
            if (!topOnly)
                foreach (var subdirectory in Directory.EnumerateDirectories(directory))
                {
                    if (++inspected > MaxFiles * 4) return null;
                    if (!IsLink(subdirectory)) pending.Push(subdirectory);
                }
        }
        if (!HasDefinitions(kind, name, files)) return null;
        using var streamOut = new MemoryStream(size + 2);
        using var writer = new BinaryWriter(streamOut);
        writer.Write((ushort)files.Count);
        foreach (var pair in files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            WriteText(writer, pair.Key);
            writer.Write(pair.Value.Length);
            writer.Write(pair.Value);
        }
        var body = streamOut.ToArray();
        return Decode(new PackInfo(kind, name, Hash(kind, name, body), body.Length), body);
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    private static bool IsDefinition(string path) => path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);
    private static int Limit(string path) => IsDefinition(path) || path.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase) ? 64 * 1024 : 2 * 1024 * 1024;

    private static bool HasDefinitions(PackKind kind, string name, IReadOnlyDictionary<string, byte[]> files) =>
        kind == PackKind.Character
            ? files.ContainsKey("char.png") && files.ContainsKey("ych.png")
            : name == SharedWeaponAssets ? files.Keys.Any(path => path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            : files.Keys.Any(path => !path.Contains('/') && IsDefinition(path) && !path.EndsWith(".proj.txt", StringComparison.OrdinalIgnoreCase));

    internal static Pack Decode(PackInfo info, byte[] bytes)
    {
        if (!ValidName(info.Kind, info.Name) || bytes.Length != info.Size || bytes.Length > MaxPack || Hash(info.Kind, info.Name, bytes) != info.Hash)
            throw new InvalidDataException("Pack hash or length");
        
        using var stream = new MemoryStream(bytes, false);
        using var reader = new BinaryReader(stream);
        var count = reader.ReadUInt16();
      
        if (count is 0 or > MaxFiles)
            throw new InvalidDataException("File count");
        
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        long pixels = 0;
        var pixelLimit = info.Name == SharedWeaponAssets && info.Kind == PackKind.Weapon ? 112 * 1024 * 1024 : 8 * 1024 * 1024;
        for (var i = 0; i < count; i++)
        {
            var path = ReadText(reader, 720);
            var length = reader.ReadInt32();
            if (!AllowedPath(info.Kind, path) || length < 1 || length > Limit(path) || length > stream.Length - stream.Position)
                throw new InvalidDataException("Asset type or size");
            var asset = ReadExact(reader, length);
            if (!Validate(info.Kind, path, asset, out var area) || files.ContainsKey(path) || (pixels += area) > pixelLimit)
                throw new InvalidDataException("Invalid asset " + path);
            if (info.Kind == PackKind.Weapon && IsDefinition(path))
            {
                var lines = WeaponLines(asset);
                if (!IsWeaponDefinition(path, lines) || Text(asset) != string.Join("\n", lines))
                    throw new InvalidDataException("Invalid weapon definition " + path);
            }
            files.Add(path, asset);
        }
        
        if (stream.Position != stream.Length || !HasDefinitions(info.Kind, info.Name, files))
            throw new InvalidDataException("Incomplete pack");
        
        return new Pack(info, bytes, files);
    }

    private static bool AllowedPath(PackKind kind, string path)
    {
        if (!SafePath(path)) return false;
        var leaf = Path.GetFileName(path).ToLowerInvariant();
        var extension = Path.GetExtension(leaf);
        if (kind == PackKind.Character)
            return leaf is "char.png" or "ych.png" or "char.cfg" or "name.txt" or "lore.txt" ? !path.Contains('/') : IsAudio(extension);
        
        return extension == ".png" || IsAudio(extension) || extension == ".txt" && !path.Contains('/');
    }

    private static bool IsAudio(string extension) => extension is ".wav" or ".mp3" or ".ogg";

    private static bool Validate(PackKind kind, string path, byte[] bytes, out long area)
    {
        area = 0;
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension == ".png")
        {
            if (bytes.Length < 45 || !PngSignature.SequenceEqual(bytes.Take(8)) || Word(bytes, 8) != 13 || Word(bytes, 12) != 0x49484452)
                return false;
            var w = Word(bytes, 16);
            var h = Word(bytes, 20);
            area = (long)w * h;
            if (w is 0 or > 2048 || h is 0 or > 2048 || area > 1024 * 1024) return false;
            if (kind == PackKind.Character && path.Equals("char.png", StringComparison.OrdinalIgnoreCase) && (w < 428 || h < 256))
                return false;
            var offset = 8;
            var hasData = false;
            while (offset <= bytes.Length - 12)
            {
                var length = Word(bytes, offset);
                if (length > bytes.Length - offset - 12) return false;
                var type = Word(bytes, offset + 4);
                offset += (int)length + 12;
                if (type == 0x49444154) hasData = true;
                if (type == 0x49454E44) return length == 0 && hasData && offset == bytes.Length;
            }
            return false;
        }
        if (extension == ".wav") return ValidateWave(bytes);
        if (extension == ".ogg") return ValidateVorbis(bytes);
        if (extension == ".mp3") return ValidateMp3(bytes);
        try { return Text(bytes).All(c => !char.IsControl(c) || c is '\n' or '\r' or '\t'); }
        catch (DecoderFallbackException) { return false; }
    }

    internal static long PngArea(byte[] bytes) => bytes.Length >= 24 ? (long)Word(bytes, 16) * Word(bytes, 20) : 0;

    private static bool ValidateWave(byte[] bytes)
    {
        if (bytes.Length < 44 || Word(bytes, 0) != 0x52494646 || Word(bytes, 8) != 0x57415645 ||
            LittleWord(bytes, 4) != bytes.Length - 8) return false;
        var offset = 12;
        uint bytesPerSecond = 0;
        var hasAudio = false;
        while (offset <= bytes.Length - 8)
        {
            var chunk = Word(bytes, offset);
            var length = LittleWord(bytes, offset + 4);
            offset += 8;
            if (length + (length & 1L) > bytes.Length - offset) return false;
            if (chunk == 0x666D7420)
            {
                if (length < 16 || bytesPerSecond != 0) return false;
                var format = bytes[offset] | bytes[offset + 1] << 8;
                var channels = bytes[offset + 2] | bytes[offset + 3] << 8;
                var rate = LittleWord(bytes, offset + 4);
                var align = bytes[offset + 12] | bytes[offset + 13] << 8;
                var bits = bytes[offset + 14] | bytes[offset + 15] << 8;
                if (format is not (1 or 3) || channels is < 1 or > 2 || rate is < 8000 or > 48000 ||
                    bits is not (8 or 16 or 24 or 32) || align != channels * bits / 8) return false;
                bytesPerSecond = rate * (uint)align;
            }
            else if (chunk == 0x64617461)
            {
                if (hasAudio || bytesPerSecond == 0 || length == 0 || length > bytesPerSecond * 30) return false;
                hasAudio = true;
            }
            offset += (int)(length + (length & 1));
        }
        return hasAudio && offset == bytes.Length;
    }

    private static bool ValidateVorbis(byte[] bytes)
    {
        if (bytes.Length < 60 || bytes[26] == 0) return false;
        var firstPacket = 27 + bytes[26];
        if (firstPacket + 30 > bytes.Length || bytes[27] < 30 ||
            bytes[firstPacket] != 1 || Word(bytes, firstPacket + 1) != 0x766F7262 ||
            bytes[firstPacket + 5] != 105 || bytes[firstPacket + 6] != 115 ||
            bytes[firstPacket + 11] is < 1 or > 2) return false;
        var rate = LittleWord(bytes, firstPacket + 12);
        if (rate is < 8000 or > 48000) return false;
        var serial = LittleWord(bytes, 14);
        var offset = 0;
        var ended = false;
        while (offset <= bytes.Length - 27 && !ended)
        {
            if (Word(bytes, offset) != 0x4F676753 || bytes[offset + 4] != 0 ||
                LittleWord(bytes, offset + 14) != serial) return false;
            var low = LittleWord(bytes, offset + 6);
            var high = LittleWord(bytes, offset + 10);
            if (high == 0 ? low > rate * 30 : high != uint.MaxValue || low != uint.MaxValue) return false;
            ended = (bytes[offset + 5] & 4) != 0;
            var segmentCount = bytes[offset + 26];
            offset += 27;
            if (segmentCount > bytes.Length - offset) return false;
            var size = 0;
            for (var i = 0; i < segmentCount; i++) size += bytes[offset + i];
            offset += segmentCount + size;
            if (offset > bytes.Length) return false;
        }
        return ended && offset == bytes.Length;
    }

    private static bool ValidateMp3(byte[] bytes)
    {
        if (bytes.Length < 32) return false;
        var offset = 0;
        if (Word(bytes, 0) >> 8 == 0x494433)
        {
            if (bytes[3] is < 2 or > 4 || (Word(bytes, 6) & 0x80808080u) != 0) return false;
            offset = 10 + (bytes[6] << 21 | bytes[7] << 14 | bytes[8] << 7 | bytes[9]);
            if (bytes[3] == 4 && (bytes[5] & 16) != 0) offset += 10;
        }
        if (offset > bytes.Length - 4) return false;
        var frame = Word(bytes, offset);
        return (frame & 0xFFE00000u) == 0xFFE00000u && (frame & 0x00180000u) != 0x00080000u &&
            (frame & 0x00060000u) == 0x00020000u && (frame & 0x0000F000u) is not (0 or 0x0000F000u) &&
            (frame & 0x00000C00u) != 0x00000C00u;
    }

    private static uint Word(byte[] bytes, int offset) =>
        (uint)bytes[offset] << 24 | (uint)bytes[offset + 1] << 16 | (uint)bytes[offset + 2] << 8 | bytes[offset + 3];

    private static uint LittleWord(byte[] bytes, int offset) =>
        bytes[offset] | (uint)bytes[offset + 1] << 8 | (uint)bytes[offset + 2] << 16 | (uint)bytes[offset + 3] << 24;

    internal static string Text(byte[] bytes) => Utf8.GetString(bytes).TrimStart('\ufeff');

    internal static Dictionary<string, string> CharacterConfig(Pack pack)
    {
        var config = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!pack.Files.TryGetValue("char.cfg", out var bytes)) return config;
        foreach (var line in Text(bytes).Split('\n'))
        {
            var separator = line.IndexOf('=');
            if (separator <= 0) continue;
            var key = line.Substring(0, separator).Trim();
            var value = line.Substring(separator + 1).Trim();
            if (!Regex.IsMatch(key, @"^[a-z0-9_]{1,64}$") || value.Length > 240) continue;
            switch (key)
            {
                case "extract_sheets":
                case "persistent_body":
                    continue;
                case "pain_sounds":
                case "down_sounds":
                case "headshot_sound":
                    var sounds = value.Split(',').Select(s => s.Trim()).Where(path => SafePath(path) && IsAudio(Path.GetExtension(path).ToLowerInvariant()) && pack.Files.ContainsKey(path)).Take(12);
                    config[key] = string.Join(",", sounds);
                    continue;
                case "starting_weapon":
                case "enemy_name_group":
                    if (SafePath(value) && !value.Contains('/')) config[key] = value;
                    continue;
            }
            var lower = value.ToLowerInvariant();
            
            if (lower is "yes" or "true" or "on" or "y") 
                value = "1";
            else if (lower is "no" or "false" or "off" or "n") 
                value = "0";
            
            if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || float.IsNaN(number) || float.IsInfinity(number) || Math.Abs(number) > 2000) 
                continue;
            
            if (key == "tails" && (!int.TryParse(value, out var tails) || tails is < 0 or > 4)) 
                continue;
            
            if (key == "character_scale" && (number < 0.1f || number > 4f)) 
                continue;
            
            if (key == "lung_capacity" && number <= 0) 
                continue;
            
            config[key] = value;
        }
        return config;
    }

    private static bool IsWeaponDefinition(string path, string[] lines) =>
        lines.Any(line => line.StartsWith("spritename:", StringComparison.Ordinal)) &&
        (path.EndsWith(".proj.txt", StringComparison.OrdinalIgnoreCase) ||
         lines.Any(line => line.StartsWith("name:", StringComparison.Ordinal)) &&
         lines.Any(line => line.StartsWith("baseweapon:", StringComparison.Ordinal)));

    internal static string[] WeaponLines(byte[] bytes)
    {
        var safe = new List<string>();
        foreach (var line in Text(bytes).Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon < 1 || line.Length > 2048) continue;
            var key = line.Substring(0, colon).Trim().ToLowerInvariant();
            var value = line.Substring(colon + 1).Trim();
            if (key.StartsWith("//") || !Regex.IsMatch(key, @"^[a-z0-9 _()]{1,64}$") || value.Contains("<") || value.Contains(">") || value.Contains('\\')) continue;
            if (key == "customscripts")
            {
                value = string.Join("; ", value.Split(';').Take(12).Select(s => s.Trim()).Where(ValidModifier));
                safe.Add(key + ": " + value);
                continue;
            }
            if (value.Contains(":") || value.Contains("../") || value.StartsWith("/") || !NumbersWithin(value, 20000)) continue;
            if (key.EndsWith("prefabpath") && !GamePrefabs.Contains(value)) continue;
            if (key.Contains("vfx") && value.Contains("/")) continue;
            if (key is "woundspritepaths" or "hitsoundpaths" && value.Split(',').Any(path => !SafePath(path.Trim()))) continue;
            if (key is "shoottype" or "slot" or "ammotype" or "bulletamount" or "burstshotcount" or "blooddropcount")
            {
                var max = key == "shoottype" ? 9 : key == "slot" ? 2 : key == "ammotype" ? 4 : 64;
                if (!int.TryParse(value, out var number) || number < 0 || number > max) continue;
            }
            safe.Add(key + ": " + value);
        }
        return safe.ToArray();
    }

    private static bool NumbersWithin(string value, float limit) => Number.Matches(value).Cast<Match>().All(match =>
        float.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) &&
        !float.IsNaN(n) && !float.IsInfinity(n) && Math.Abs(n) <= limit) &&
        !Regex.IsMatch(value, @"(?:^|[\s,])(?:nan|[+-]?infinity)(?:$|[\s,])", RegexOptions.IgnoreCase);

    private static bool ValidModifier(string value)
    {
        var parts = value.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is 0 or > 12 || !ProjectileModifiers.Contains(parts[0]) || !NumbersWithin(value, 300)) return false;
        var firstNumber = 1;
        if (parts[0].Equals("AddVFX", StringComparison.OrdinalIgnoreCase))
        {
            if (parts.Length < 2 || !SafePath(parts[1]) || parts[1].Contains('/')) return false;
            firstNumber = 2;
        }
        return parts.Skip(firstNumber).All(part => bool.TryParse(part, out _) ||
            float.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && Math.Abs(n) <= 300);
    }
}
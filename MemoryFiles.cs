using System.Collections;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using HarmonyLib;

namespace PackSync;

internal static class MemoryFiles
{
    internal static readonly string Root = Path.Combine(Path.GetPathRoot(AppContext.BaseDirectory), "__GunsawPackSync_RAM__");
    private static volatile Dictionary<string, byte[]> files = new(StringComparer.OrdinalIgnoreCase);
    private static volatile Dictionary<string, string[]> definitions = new(StringComparer.OrdinalIgnoreCase);
    private static volatile Dictionary<string, string[]> directoryFiles = new(StringComparer.OrdinalIgnoreCase);

    internal static string Mount(Pack pack) => Path.Combine(Root, pack.Info.Kind.ToString(), pack.Info.Hash);
    internal static bool IsVirtual(string? path) => path != null &&
        (path.Equals(Root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    internal static bool TryRead(string path, out byte[] bytes) => files.TryGetValue(Normalize(path), out bytes!);
    internal static string Normalize(string path) => path.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);

    internal static void AddPack(Pack pack)
    {
        var next = new Dictionary<string, byte[]>(files, StringComparer.OrdinalIgnoreCase);
        var text = new Dictionary<string, string[]>(definitions, StringComparer.OrdinalIgnoreCase);
        var directories = new Dictionary<string, string[]>(directoryFiles, StringComparer.OrdinalIgnoreCase);
        var root = Mount(pack);
        var mounted = new List<string>(pack.Files.Count);
        foreach (var pair in pack.Files)
        {
            var path = Path.Combine(root, Normalize(pair.Key));
            next.Add(path, pair.Value);
            mounted.Add(path);
            if (path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                text.Add(path, PackFormat.Text(pair.Value).Split('\n'));
        }
        foreach (var group in mounted.GroupBy(path => Path.GetDirectoryName(path), StringComparer.OrdinalIgnoreCase))
        {
            var directory = group.Key;
            directories[directory] = group.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
            for (var parent = Path.GetDirectoryName(directory); parent != null && IsVirtual(parent); parent = Path.GetDirectoryName(parent))
                if (!directories.ContainsKey(parent)) directories.Add(parent, []);
        }
        files = next;
        definitions = text;
        directoryFiles = directories;
    }

    internal static void Clear()
    {
        files = new(StringComparer.OrdinalIgnoreCase);
        definitions = new(StringComparer.OrdinalIgnoreCase);
        directoryFiles = new(StringComparer.OrdinalIgnoreCase);
    }

    internal static string? Resolve(string relative, string context, string? sharedRoot = null)
    {
        var normalized = relative.Replace('\\', '/');
        if (!PackFormat.SafePath(normalized)) return null;
        return Find(context, normalized) ?? (sharedRoot == null ? null : Find(sharedRoot, normalized));
    }

    private static string? Find(string context, string relative)
    {
        var path = Path.Combine(context, Normalize(relative));
        if (Exists(path) || DirectoryExists(path)) return path;
        var folder = Path.GetDirectoryName(path);
        if (folder == null) return null;
        var name = Path.GetFileNameWithoutExtension(path);
        var frames = Path.Combine(folder, name);
        if (DirectoryExists(frames)) return frames;
        return GetFiles(folder, name + "_*.png").Length == 0 ? null : Path.Combine(folder, name + ".png");
    }

    public static bool Exists(string path) => IsVirtual(path) ? files.ContainsKey(Normalize(path)) : File.Exists(path);
    public static bool DirectoryExists(string path) => IsVirtual(path)
        ? directoryFiles.ContainsKey(Normalize(path))
        : Directory.Exists(path);
    public static byte[] ReadBytes(string path) => IsVirtual(path) ? files[Normalize(path)] : File.ReadAllBytes(path);
    public static string[] ReadLines(string path) => IsVirtual(path) ? definitions[Normalize(path)] : File.ReadAllLines(path);
    public static string[] GetFiles(string path, string pattern) => GetFiles(path, pattern, SearchOption.TopDirectoryOnly);

    public static string[] GetFiles(string path, string pattern, SearchOption option)
    {
        if (!IsVirtual(path)) return Directory.GetFiles(path, pattern, option);
        var directory = Normalize(path);
        var directories = directoryFiles;
        if (!directories.TryGetValue(directory, out var direct)) return Array.Empty<string>();
        IEnumerable<string> candidates = direct;
        if (option == SearchOption.AllDirectories)
        {
            var prefix = directory + Path.DirectorySeparatorChar;
            candidates = direct.Concat(directories.Where(pair => pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .SelectMany(pair => pair.Value)).OrderBy(key => key, StringComparer.OrdinalIgnoreCase);
        }
        if (pattern == "*.*") return candidates.ToArray();
        var matcher = new Regex("^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return candidates.Where(key => matcher.IsMatch(Path.GetFileName(key))).ToArray();
    }

    internal static IEnumerable<CodeInstruction> RedirectReads(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var instruction in instructions)
        {
            if (instruction.operand is MethodInfo method)
            {
                var name = (method.DeclaringType, method.Name) switch
                {
                    var (type, member) when type == typeof(File) && member == nameof(File.Exists) => nameof(Exists),
                    var (type, member) when type == typeof(File) && member == nameof(File.ReadAllBytes) => nameof(ReadBytes),
                    var (type, member) when type == typeof(File) && member == nameof(File.ReadAllLines) => nameof(ReadLines),
                    var (type, member) when type == typeof(Directory) && member == nameof(Directory.Exists) => nameof(DirectoryExists),
                    var (type, member) when type == typeof(Directory) && member == nameof(Directory.GetFiles) => nameof(GetFiles),
                    _ => null
                };
                if (name != null)
                {
                    var replacement = typeof(MemoryFiles).GetMethod(name, method.GetParameters().Select(parameter => parameter.ParameterType).ToArray());
                    if (replacement != null)
                    {
                        instruction.opcode = OpCodes.Call;
                        instruction.operand = replacement;
                    }
                }
            }
            yield return instruction;
        }
    }
}
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Valheim.Testing.Game;

/// <summary>
/// The identity a world fixture's own metadata file states: its name, seed and UID, as the game reads them when it loads
/// the world and as <c>cli_world</c> and the session state report the UID (<c>m_uid</c>). Reading it before a run tells a
/// wrong fixture (a reused world name holding another snapshot) from a world that fails to load, without starting the game.
/// </summary>
/// <param name="File">The metadata file read, relative to the fixture directory.</param>
public sealed record WorldIdentity(string Name, string SeedName, int Seed, long Uid, int WorldVersion, string File)
{
    /// <summary>The UID as a plan pins it (<c>worlduid</c>, <see cref="HostWorldPlan.WorldUid"/>).</summary>
    public string UidText => Uid.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The world-generation mod that saved this world's metadata in its own shape (Worldhalla writes its generator's id, such as
    /// <c>dev.gurebu.riverheim</c>), or null for a world the game saved itself. Such a world loads only where that mod is installed.
    /// </summary>
    public string? Generator { get; init; }

    /// <summary>
    /// The one owner of a world fixture's structure, completeness and identity: the identity of the one world in
    /// <paramref name="fixture"/>, refusing incomplete layouts before anything is copied. This host-independent overload
    /// establishes no world-version compatibility; runtime admission separately checks the actual hosting installation.
    /// The fixture holds one Valheim 1.0 world folder <c>&lt;name&gt;/</c> exactly as the game saved it (the layout rules are
    /// <see cref="HostedWorld.NameOf"/>'s), and the files are checked as the game (1.0.17) reads them:
    /// <list type="bullet">
    /// <item>one save set <c>_main.&lt;n&gt;.fwl2</c>, <c>.db2</c>, <c>.chunks</c> and <c>.ok</c>; or a world never saved, a lone
    /// <c>_main.0.fwl2</c> whose metadata says it has no data yet (without its <c>.db2</c> the game silently makes a fresh world);</item>
    /// <item>every chunk file <c>_main.&lt;n&gt;.chunks</c> lists, and no other (the game fails on a missing one and deletes an unlisted one);</item>
    /// <item>optional backups the game made beside the world (<c>&lt;name&gt;_backup_auto-&lt;yyyyMMdd-HHmmss&gt;/</c> and every other
    /// kind the game names a backup, <see cref="BackupOf"/>), checked only for the same world name and UID.</item>
    /// </list>
    /// A pre-1.0 world (<c>&lt;name&gt;.fwl</c> and <c>&lt;name&gt;.db</c>) is refused, except inside <see cref="AdmitFlat"/>:
    /// <c>valheim-test convert-world</c> loads such a pair on a server and saves it as a chunked fixture.
    /// The metadata holds a length-prefixed package that starts with the world version, the name, the seed name, the seed and
    /// the UID; a world-generation mod's save (Worldhalla) puts a marker word and a length-prefixed block of its own before
    /// the name, which is skipped. Throws <see cref="ArgumentException"/> for a layout problem and <see cref="InvalidDataException"/> for a file
    /// that does not hold what the game needs; each names the file and what to do.
    /// </summary>
    public static WorldIdentity Read(string fixture) => ReadCore(fixture, null, false);

    internal static WorldIdentity Read(string fixture, GameBuild target) => ReadCore(fixture, target, true);

    internal static WorldIdentity ReadObserved(string fixture, IReadOnlyDictionary<string, string> observed, GameBuild? target = null, bool copied = false) =>
        ReadCore(fixture, target, target != null, observed, copied);

    private static WorldIdentity ReadCore(string fixture, GameBuild? target, bool admit, IReadOnlyDictionary<string, string>? observed = null, bool copied = false)
    {
        fixture = Path.GetFullPath(fixture);
        if (!Directory.Exists(fixture)) throw new DirectoryNotFoundException("The fixture world does not exist: " + fixture);
        // A copy's own record (WorldFixture.Copy) is not part of the world; a pinned manifest never lists it (NameOf refuses it there).
        var actualPaths = (observed == null ? Directory.EnumerateFiles(fixture, "*", SearchOption.AllDirectories) : FileHash.Files(fixture))
            .Select(path => Path.GetRelativePath(fixture, path)).ToList();
        // Hashing and parsing share one content observation, but names and links must still be exact at parse time.
        // Only a verified copy may add the generated record outside its pins.
        if (observed != null)
        {
            var live = actualPaths.Where(path => !(copied && !observed.ContainsKey(WorldFixture.ProvenanceFile) && path == WorldFixture.ProvenanceFile))
                .ToHashSet(StringComparer.Ordinal);
            var changed = observed.Keys.Where(path => !live.Contains(path)).Order(StringComparer.Ordinal).Select(path => path + " is missing")
                .Concat(live.Where(path => !observed.ContainsKey(path)).Order(StringComparer.Ordinal).Select(path => path + " was added")).ToList();
            if (changed.Count != 0)
                throw new InvalidOperationException($"The fixture files in {fixture} changed after their content was observed: {string.Join("; ", changed)}.");
        }
        var layout = Layout(actualPaths.Where(path => path != WorldFixture.ProvenanceFile));
        byte[] Bytes(string file)
        {
            string concretePath = Path.Combine(fixture, file);
            byte[] bytes = System.IO.File.ReadAllBytes(concretePath);
            if (observed != null && !FileHash.Sha256(bytes).Equals(observed[Path.GetRelativePath(fixture, concretePath)], StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The fixture metadata changed after its content was observed: " + file);
            return bytes;
        }
        var identity = ParseMetadata(Bytes(layout.Metadata), layout.Metadata, out bool? needsDb);
        if (admit) identity.Admit(target!);
        if (layout.Flat)
        {
            // The game names a flat world by its files (World.LoadWorld: m_worldName is the save's name) and saves it as that folder,
            // while a fixture is named by its metadata. The two must agree, or the server loads another world than the one named.
            if (identity.Name != layout.Name)
                throw new InvalidDataException($"{Slash(layout.Metadata)} names its world \"{identity.Name}\", but the pair is named {layout.Name}: the game would " +
                    $"save it as {layout.Name}/ while the run asks for {identity.Name}. Rename the copies to {identity.Name}.fwl and {identity.Name}.db and convert those.");
            if (needsDb == false && identity.WorldVersion >= 30)
                throw new InvalidDataException($"{Slash(layout.Metadata)} says the world has no saved data, so the game would generate it afresh instead of loading {layout.Name}.db.");
        }
        if (layout.Lone && needsDb != false)
            throw new InvalidDataException($"The fixture's world {layout.Name} is incomplete: {Slash(layout.Metadata)} does not say the world is new (never saved), but " +
                $"{layout.Name}/_main.0.db2, .chunks and .ok are missing, so the game would generate the world afresh with another UID. " +
                "Copy the world folder again, exactly as the game saved it, after the game has stopped.");
        if (layout.ChunkList is { } chunkList)
        {
            var listed = ChunkFiles(Bytes(chunkList), chunkList);
            var present = layout.Chunks.Select(path => Path.GetFileName(path.Replace('\\', '/'))).ToHashSet(StringComparer.Ordinal);
            var missing = listed.Where(name => !present.Contains(name)).Order(StringComparer.Ordinal).ToList();
            if (missing.Count != 0)
                throw new InvalidDataException($"The fixture's world {layout.Name} is incomplete: {Slash(chunkList)} lists {Few(missing)}, which " +
                    $"{(missing.Count == 1 ? "is" : "are")} not in {layout.Name}/; the game fails to load a world with a missing chunk. Copy the world folder again, exactly as the game saved it, after the game has stopped.");
            var unlisted = present.Where(name => !listed.Contains(name)).Order(StringComparer.Ordinal).ToList();
            if (unlisted.Count != 0)
                throw new InvalidDataException($"The fixture's world {layout.Name} holds {Few(unlisted)}, which {Slash(chunkList)} does not list: the game deletes " +
                    "unlisted chunk files when it loads the world, so the run would not load the pinned files. Copy the world folder again after the game has stopped, or remove those files.");
        }
        foreach (string backup in layout.BackupMetadata)
        {
            var other = Parse(Bytes(backup), backup);
            if (other.Uid != identity.Uid || other.Name != identity.Name)
                throw new InvalidDataException($"The fixture holds saves of different worlds: {Describe(identity)} and {Describe(other)}. " +
                    $"A {layout.Name}_backup_ folder holds the game's backup of the same world; remove the other world's copy.");
        }
        return identity;
    }

    // One content observation per boundary; parsed metadata is bound to that observation, never replacement pins.
    internal sealed record Admission(string Source, WorldIdentity Identity, IReadOnlyDictionary<string, string> Files, GameBuild Target, bool Copied = false)
    {
        internal void Verify(string? copy = null)
        {
            string source = copy ?? Source;
            var observed = WorldFixture.VerifyObserved(source, Files, copied: copy != null || Copied);
            RequireObservedIdentity(source, observed, copy != null || Copied);
        }

        internal void VerifySource(string source)
        {
            if (!Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)).Equals(Path.TrimEndingDirectorySeparator(Source),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException("Bind the fixture path retained by world-format admission.");
            Verify();
        }

        internal Admission ForVerifiedCopy(string copy)
        {
            Verify();
            Verify(copy);
            return this with { Source = Path.GetFullPath(copy), Copied = true };
        }

        // Only the copy owner calls this with its just-verified destination observation.
        internal Admission ForObservedCopy(string copy, IReadOnlyDictionary<string, string> observed)
        {
            WorldFixture.RequireHashes(copy, observed, Files);
            RequireObservedIdentity(copy, observed, copied: true);
            return this with { Source = Path.GetFullPath(copy), Copied = true };
        }

        private void RequireObservedIdentity(string source, IReadOnlyDictionary<string, string> observed, bool copied)
        {
            if (ReadObserved(source, observed, Target, copied) != Identity)
                throw new InvalidDataException("The fixture identity changed after admission.");
        }

        internal void VerifyTarget(GameBuild current) => RequireSameTarget(Target, current);
    }

    internal static Admission Capture(string source, GameBuild target, IReadOnlyDictionary<string, string>? pinned = null)
    {
        source = Path.GetFullPath(source);
        var files = pinned is { Count: > 0 } ? WorldFixture.VerifyObserved(source, pinned, copied: false) : WorldFixture.Manifest(source);
        var identity = ReadObserved(source, files, target);
        return new Admission(source, identity, new Dictionary<string, string>(files, StringComparer.Ordinal), target);
    }

    internal static void RequireSameTarget(GameBuild original, GameBuild current)
        => RequireSameTarget(original.WorldSupport?.AssemblySha256, current);

    internal static void RequireSameTarget(string? originalSha256, GameBuild current)
    {
        if (originalSha256 == null || current.WorldSupport?.AssemblySha256 != originalSha256)
            throw new InvalidOperationException("The hosting game assembly changed after world-format admission; inspect the selected host again.");
    }

    internal void Admit(GameBuild target)
    {
        if (target.WorldSupport is not { } support)
            throw new InvalidOperationException($"Cannot establish world-format support for {target} before placing fixture {File}: {target.WorldUnknown ?? target.Unknown ?? "the running host's build is unknown"}. " +
                "Use owned/install-backed fixture hosting, or load the world manually and attach without asking the toolkit to stage HostWorld.");
        // A flat pre-1.0 save (only inside AdmitFlat) is the other side of the same threshold: the game refuses a .fwl whose version says chunked.
        bool flat = IsFlatMetadata(File);
        if (WorldVersion < support.Minimum || WorldVersion > support.Maximum || (flat ? WorldVersion >= support.ChunkedSave : WorldVersion < support.ChunkedSave))
            throw new InvalidDataException($"Fixture {Slash(File)} has world version {WorldVersion}; host {support.Source} ({target}) accepts {support.Minimum} through {support.Maximum} inclusive, " +
                (flat ? $"and a flat .fwl save must be older than version {support.ChunkedSave}. " : $"and chunked .fwl2 saves require version {support.ChunkedSave} or later. ") +
                "Choose a compatible host or copy a fresh game-saved fixture; do not change version bytes.");
    }

    private static readonly AsyncLocal<bool> FlatAdmitted = new();

    /// <summary>
    /// While the returned scope is open, in this flow alone, <see cref="Layout"/> also accepts exactly one flat pre-1.0 pair
    /// <c>&lt;name&gt;.fwl</c> + <c>&lt;name&gt;.db</c> and nothing else (#1053). Only <c>convert-world</c> opens it, around the one
    /// server run that loads the pair and saves it as the chunked folder; every other path still refuses the pair.
    /// </summary>
    internal static IDisposable AdmitFlat()
    {
        bool previous = FlatAdmitted.Value;
        FlatAdmitted.Value = true;
        return new Restore(() => FlatAdmitted.Value = previous);
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        private Action? _restore = restore;
        public void Dispose() => Interlocked.Exchange(ref _restore, null)?.Invoke();
    }

    /// <summary>Whether a metadata path is a flat pair's <c>&lt;name&gt;.fwl</c> at the fixture's root.</summary>
    internal static bool IsFlatMetadata(string file) =>
        !file.Contains('/') && !file.Contains('\\') && file.EndsWith(".fwl", StringComparison.Ordinal);

    /// <summary>The identity in one metadata file's bytes; <paramref name="file"/> names it in messages and the result.</summary>
    public static WorldIdentity Parse(byte[] bytes, string file) => ParseMetadata(bytes, file, out _);

    // The world's files by name alone: what Read checks, and what a pinned manifest (HostedWorld.NameOf) must already hold.
    internal sealed record WorldFiles(string Name, string Metadata, bool Lone, string? ChunkList, IReadOnlyList<string> Chunks, IReadOnlyList<string> BackupMetadata)
    {
        /// <summary>A flat pre-1.0 pair, admitted only inside <see cref="AdmitFlat"/>: <see cref="Metadata"/> is its <c>&lt;name&gt;.fwl</c>.</summary>
        internal bool Flat { get; init; }
    }

    internal static readonly Regex SaveFile = new(@"^_main\.(0|[1-9][0-9]*)\.(fwl2|db2|chunks|ok)$", RegexOptions.CultureInvariant);
    private static readonly Regex Timestamp = new(@".+(\d{4})-*(\d{2})-*(\d{2})-*(\d{2})-*(\d{2})-*(\d{2})");

    /// <summary>
    /// The save a folder is a backup of, as the game classifies a save's name (SaveSystem.UpdateSaveNameAndReturnSaveFileType with
    /// GetTimestampFromPath, SaveSystem.cs:1100 in 1.0.17): a name holding a valid timestamp whose second-to-last <c>_</c> starts
    /// <c>_backup_</c> is a backup (automatic <c>_backup_auto-</c>, <c>_backup_cloud-</c>, <c>_backup_restore-</c> or a standard
    /// <c>_backup_</c>) of the save named before it. Null for any other name.
    /// </summary>
    internal static string? BackupOf(string folder)
    {
        if (!ReadsTimestamp(folder)) return null;
        int last = folder.LastIndexOf('_');
        int second = last > 0 ? folder.LastIndexOf('_', last - 1) : -1;
        return second > 0 && string.CompareOrdinal(folder, second, "_backup_", 0, "_backup_".Length) == 0 ? folder[..second] : null;
    }
    internal static readonly string[] SetParts = ["fwl2", "db2", "chunks", "ok"];
    // What a client writes beside a world it opens (Minimap.cs, 1.0.17): its minimap cache, which the game reads or rebuilds.
    private static readonly HashSet<string> MinimapCache = new(["cacheMinimapMask", "cacheMinimapBiome", "cacheMinimapHeight", "cacheMinimapMeta"], StringComparer.Ordinal);

    /// <summary>
    /// The layout rules of a world fixture, from its relative file paths: exactly one world folder <c>&lt;name&gt;/</c> at the root,
    /// holding one complete save set and its chunk files and nothing else; optionally the game's backup folders of that world;
    /// nothing else at the root. Refuses with an <see cref="ArgumentException"/> that names what is wrong and what to do.
    /// </summary>
    internal static WorldFiles Layout(IEnumerable<string> relativePaths)
    {
        var paths = relativePaths.Select(path => path.Replace('\\', '/')).ToList();
        var flat = paths.Where(path => !path.Contains('/') && Regex.IsMatch(path, @"\.(fwl|db)(\.old)?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)).ToList();
        if (flat.Count != 0)
        {
            if (paths.Any(path => path.Contains('/') && SaveFile.IsMatch(path[(path.LastIndexOf('/') + 1)..])))
                throw new ArgumentException($"The fixture holds conversion leftovers {Few(flat)} beside its chunked world folder. Omit the old flat .fwl/.db files and backups; copy only the chunked world folder after the game stops.");
            string stem = Regex.Replace(flat[0], @"\.(fwl|db)(\.old)?$", "", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
            if (FlatAdmitted.Value)
            {
                // Exactly the pair the game loads (World.GetMetaPath, GetDBPath): <name>.fwl and <name>.db, and nothing else.
                if (paths.Count == 2 && paths.Contains(stem + ".fwl", StringComparer.Ordinal) && paths.Contains(stem + ".db", StringComparer.Ordinal))
                    return new WorldFiles(RequireName(stem), stem + ".fwl", false, null, [], []) { Flat = true };
                throw new ArgumentException($"A pre-1.0 world to convert is exactly one <name>.fwl and <name>.db pair in a directory of its own, but it holds {Few(paths)}. " +
                    "Copy only the pair into a new empty directory.");
            }
            throw new ArgumentException($"The fixture holds {string.Join(" and ", flat.Take(2))}: a world saved before Valheim 1.0, as the flat <name>.fwl and <name>.db pair. " +
                $"The toolkit loads only Valheim 1.0's chunked saves. Convert it first: copy the pair into a new empty directory DIR and run " +
                $"valheim-test convert-world --flat DIR --output NEW_DIR, which loads {stem} on a server-only run, saves it as {stem}/ " +
                $"(_main.<n>.fwl2, .db2, .chunks, .ok and its chunk files) and copies that out as a fixture.");
        }
        var loose = paths.Where(path => !path.Contains('/')).ToList();
        if (loose.Count != 0)
            throw new ArgumentException($"The fixture holds {Few(loose)} beside the world folder; a fixture holds only one world folder <name>/ (and the game's <name>_backup_…<date> copies of it). Remove {(loose.Count == 1 ? "it" : "them")}.");
        var folders = paths.Select(path => path[..path.IndexOf('/')]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var worlds = folders.Where(folder => BackupOf(folder) == null).ToList();
        if (worlds.Count != 1)
            throw new ArgumentException(worlds.Count == 0
                ? $"The fixture holds no world folder{(folders.Count == 0 ? "" : " (only backups: " + Few(folders) + ")")}. A fixture holds one Valheim 1.0 world folder <name>/ with its _main.<n>.fwl2."
                : $"A fixture holds exactly one world, not {worlds.Count}: {Few(worlds.Select(world => world + "/").ToList())}. Copy only the world under test into a new empty directory.");
        string name = RequireName(worlds[0]);
        foreach (string folder in folders.Where(folder => folder != name))
            if (BackupOf(folder) != name)
                throw new ArgumentException($"The fixture holds {folder}/, a backup of another world than {name}; keep only {name}/ and the game's own {name}_backup_…<date> copies of it.");

        var files = paths.Where(path => path.StartsWith(name + "/", StringComparison.Ordinal)).Select(path => path[(name.Length + 1)..]).ToList();
        var stray = files.Where(file => file.Contains('/') || !(SaveFile.IsMatch(file) || file.EndsWith(".chunk", StringComparison.Ordinal) || MinimapCache.Contains(file))).ToList();
        if (stray.Count != 0)
            throw new ArgumentException($"The fixture's world {name}/ holds {Few(stray.Select(file => name + "/" + file).ToList())}, which the game does not write: a world folder holds " +
                "_main.<n>.fwl2, .db2, .chunks and .ok, its chunk files and a client's minimap cache. Remove those files, or copy the world folder again exactly as the game saved it.");
        var sets = files.Select(file => SaveFile.Match(file)).Where(match => match.Success)
            .GroupBy(match => match.Groups[1].Value, StringComparer.Ordinal).OrderBy(set => set.Key.Length).ThenBy(set => set.Key, StringComparer.Ordinal).ToList();
        if (sets.Count != 1)
            throw new ArgumentException(sets.Count == 0
                ? $"The fixture's world {name}/ holds no save (no _main.<n>.fwl2). Copy the world folder again, exactly as the game saved it, after the game has stopped."
                : $"The fixture's world {name}/ holds saves {string.Join(", ", sets.Select(set => set.Key))}: the game keeps only the newest complete save " +
                    "and deletes the others when it loads the world, so the run would not load the pinned files. Copy the world folder again after the game has stopped (a save leaves one set).");
        string n = sets[0].Key;
        var parts = sets[0].Select(match => match.Groups[2].Value).ToHashSet(StringComparer.Ordinal);
        bool lone = n == "0" && parts.SetEquals(["fwl2"]);
        if (!lone && !parts.SetEquals(SetParts))
        {
            var missing = SetParts.Where(part => !parts.Contains(part)).Select(part => $"{name}/_main.{n}.{part}").ToList();
            throw new ArgumentException($"The fixture's world {name} is incomplete: it has no {string.Join(", ", missing)}. A save is the four files " +
                $"_main.{n}.fwl2, .db2, .chunks and .ok; without them the game fails to load the world or generates it afresh. " +
                "Copy the world folder again, exactly as the game saved it, after the game has stopped.");
        }
        var chunks = files.Where(file => file.EndsWith(".chunk", StringComparison.Ordinal)).Select(file => name + "/" + file).ToList();
        if (lone && chunks.Count != 0)
            throw new ArgumentException($"The fixture's world {name} is incomplete: it holds chunk files ({Few(chunks)}) but no {name}/_main.0.chunks listing them. Copy the world folder again, exactly as the game saved it.");

        var backups = new List<string>();
        foreach (string folder in folders.Where(folder => folder != name))
        {
            var inside = paths.Where(path => path.StartsWith(folder + "/", StringComparison.Ordinal)).Select(path => path[(folder.Length + 1)..]).ToList();
            var odd = inside.Where(file => file.Contains('/') || !(SaveFile.IsMatch(file) || file.EndsWith(".chunk", StringComparison.Ordinal))).ToList();
            if (odd.Count != 0)
                throw new ArgumentException($"The fixture's backup {folder}/ holds {Few(odd.Select(file => folder + "/" + file).ToList())}, which the game does not write. Copy the backup again as the game made it, or leave it out.");
            var metadata = inside.Where(file => file.EndsWith(".fwl2", StringComparison.Ordinal)).Select(file => folder + "/" + file).ToList();
            if (metadata.Count == 0)
                throw new ArgumentException($"The fixture's backup {folder}/ holds no _main.<n>.fwl2, so it cannot be shown to be {name}'s. Copy the backup again as the game made it, or leave it out.");
            backups.AddRange(metadata);
        }
        return new WorldFiles(name, $"{name}/_main.{n}.fwl2", lone, lone ? null : $"{name}/_main.{n}.chunks", chunks, backups);
    }

    // GetTimestampFromPath (SaveSystem.cs, 1.0.17): whether the game reads a valid date in a save's name.
    private static bool ReadsTimestamp(string name)
    {
        var stamp = Timestamp.Match(name);
        if (!stamp.Success) return false;
        try
        {
            var parts = stamp.Groups.Values.Skip(1).Select(group => int.Parse(group.Value, CultureInfo.InvariantCulture)).ToArray();
            _ = new DateTime(parts[0], parts[1], parts[2], parts[3], parts[4], parts[5]);
            return true;
        }
        catch (Exception error) when (error is ArgumentOutOfRangeException or FormatException or OverflowException) { return false; }
    }

    /// <summary>
    /// A fixture world's name: at least 3 characters, one token and a valid file name on every platform, and no date the game reads
    /// in it (a name with a date and an <c>_</c> is to the game a backup or rolling save of another, SaveSystem.cs:1100).
    /// </summary>
    internal static string RequireName(string name)
    {
        if (name.Length < 3 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 || name.Any(char.IsWhiteSpace))
            throw new ArgumentException($"The fixture world's name \"{name}\" must be at least 3 characters, one token and a valid file name on every platform.");
        if (name.LastIndexOf('_') > 0 && ReadsTimestamp(name))
            throw new ArgumentException($"The fixture world's name \"{name}\" holds a date: the game reads such a name as a backup of another save, not as a world of its own. Rename the world.");
        return name;
    }

    // The chunk files a _main.<n>.chunks lists, named as the game names them (ChunkSaveMapping, 1.0.17): a short version, the
    // ZDO count and the chunk count, then per chunk its index (ushort), size (byte), version (uint) and ZDO count (int).
    internal static HashSet<string> ChunkFiles(byte[] bytes, string file) => ChunkList(bytes, file).Files;

    /// <summary>
    /// The ZDO (object) count a <c>_main.&lt;n&gt;.chunks</c> states: its total, refused unless it is the sum of every chunk's own count.
    /// </summary>
    internal static long ObjectCount(byte[] bytes, string file)
    {
        var list = ChunkList(bytes, file);
        if (list.Total != list.Sum)
            throw new InvalidDataException($"The chunk list {Slash(file)} states {list.Total:N0} objects, but its chunks hold {list.Sum:N0}.");
        return list.Total;
    }

    private static (HashSet<string> Files, int Total, long Sum) ChunkList(byte[] bytes, string file)
    {
        try
        {
            int total = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(2));
            int count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(6));
            if (count < 0 || count > (bytes.Length - 10) / 11) throw new InvalidDataException("its chunk count does not fit the file");
            var names = new HashSet<string>(StringComparer.Ordinal);
            long sum = 0;
            for (int i = 0, at = 10; i < count; i++, at += 11)
            {
                ushort chunk = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at));
                uint version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 3));
                names.Add(string.Create(CultureInfo.InvariantCulture, $"{chunk >> 8:x2}_{chunk & 0xFF:x2}__{bytes[at + 2]}_{version}.chunk"));
                sum += BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at + 7));
            }
            return (names, total, sum);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new InvalidDataException($"Cannot read the chunk list {Slash(file)}: it ends early. Copy the world folder again, exactly as the game saved it.");
        }
        catch (InvalidDataException error)
        {
            throw new InvalidDataException($"Cannot read the chunk list {Slash(file)}: {error.Message}. Copy the world folder again, exactly as the game saved it.", error);
        }
    }

    internal static int? ReadGenerationVersion(byte[] bytes, string file)
    {
        _ = ParseMetadata(bytes, file, out _, out int? generation);
        return generation;
    }

    private static WorldIdentity ParseMetadata(byte[] bytes, string file, out bool? needsDb) =>
        ParseMetadata(bytes, file, out needsDb, out _);

    // The first word of a world-generation mod's metadata in place of the world version (Worldhalla 1.0.1 writes it).
    private const int ExtendedHeader = unchecked((int)0x80000000);
    private const string UnnamedGenerator = "an unnamed world-generation mod";

    private static WorldIdentity ParseMetadata(byte[] bytes, string file, out bool? needsDb, out int? generation)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        generation = null;
        try
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(bytes);
            if (length < 0 || length > bytes.Length - 4) throw new InvalidDataException("its length prefix does not fit the file");
            var package = bytes.AsSpan(4, length);
            int at = 0;
            int version = BinaryPrimitives.ReadInt32LittleEndian(package[at..]); at += 4;
            string? generator = null;
            if (version == ExtendedHeader)
            {
                // A world-generation mod's save (Worldhalla 1.0.1, #988): the marker, the game's world version, then a
                // length-prefixed block of the mod's own (its generator id and settings) before the game's fields.
                version = BinaryPrimitives.ReadInt32LittleEndian(package[at..]); at += 4;
                int extension = BinaryPrimitives.ReadInt32LittleEndian(package[at..]); at += 4;
                if (version < 0) throw new InvalidDataException("its world version after a world-generation mod's marker is invalid");
                if (extension < 0 || extension > package.Length - at)
                    throw new InvalidDataException("its world-generation mod's header does not fit the file");
                // The block starts with the generator's id (Worldhalla: the generator mod's plugin GUID, such as dev.gurebu.riverheim).
                int inBlock = 0;
                try { generator = ReadString(package.Slice(at, extension), ref inBlock); }
                catch (Exception error) when (error is InvalidDataException or IndexOutOfRangeException or ArgumentOutOfRangeException or DecoderFallbackException) { }
                if (string.IsNullOrEmpty(generator)) generator = UnnamedGenerator;
                at += extension;
            }
            string name = ReadString(package, ref at), seedName = ReadString(package, ref at);
            int seed = BinaryPrimitives.ReadInt32LittleEndian(package[at..]); at += 4;
            long uid = BinaryPrimitives.ReadInt64LittleEndian(package[at..]); at += 8;
            if (name.Length == 0) throw new InvalidDataException("it names no world");
            // World.LoadWorld: the world-generation version from 26, then whether the world has saved data from 30 (null when
            // the package ends before it: only a never-saved world is read by it).
            if (version >= 26) { if (package.Length - at >= 4) generation = BinaryPrimitives.ReadInt32LittleEndian(package[at..]); at += 4; }
            needsDb = version < 30 ? false : at < package.Length ? package[at] != 0 : null;
            return new WorldIdentity(name, seedName, seed, uid, version, file) { Generator = generator };
        }
        catch (Exception error) when (error is ArgumentOutOfRangeException or IndexOutOfRangeException or DecoderFallbackException or InvalidDataException)
        {
            throw new InvalidDataException($"Cannot read the world's identity from {file}: {(error is InvalidDataException ? error.Message : "it ends early or is not world metadata")}. " +
                "A fixture holds the world as Valheim 1.0 saved it: a <name>/ folder with _main.<n>.fwl2, .db2, .chunks, .ok and its chunk files.", error);
        }
    }

    // A .NET BinaryWriter string, as the game's package writes one: a 7-bit encoded byte length, then UTF-8.
    private static string ReadString(ReadOnlySpan<byte> package, ref int at)
    {
        int length = 0;
        for (int shift = 0; ; shift += 7)
        {
            if (shift > 28) throw new InvalidDataException("a string length is malformed");
            byte part = package[at++];
            length |= (part & 0x7F) << shift;
            if (part < 0x80) break;
        }
        if (length < 0 || length > package.Length - at) throw new InvalidDataException("a string runs past the end");
        string text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(package.Slice(at, length));
        at += length;
        return text;
    }

    private static string Slash(string path) => path.Replace('\\', '/');
    private static string Few(IReadOnlyList<string> items) =>
        string.Join(", ", items.Take(5)) + (items.Count > 5 ? $" and {items.Count - 5} more" : "");
    private static string Describe(WorldIdentity identity) => $"{identity.Name} (UID {identity.UidText}, {Slash(identity.File)})";
}

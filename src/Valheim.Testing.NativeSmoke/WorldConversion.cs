using System.Buffers.Binary;
using System.Globalization;
using Valheim.Testing.Game;

/// <summary>
/// <c>valheim-test convert-world</c> (#1053): the one owned path from a world saved before Valheim 1.0 (the flat
/// <c>&lt;name&gt;.fwl</c> + <c>&lt;name&gt;.db</c> pair) to a chunked <c>--world-fixture</c>. The game is the only converter: it loads
/// the pair from the legacy paths and writes <c>&lt;name&gt;/</c> when it saves. So this is a <c>server-load --server-only</c> run with
/// no mod under test, whose fixture is the pair (placed, copied and moved out as every fixture is), one confirmed save, a clean stop,
/// and the saved folder exported as a baked fixture. The ZDO count is read from the pair's <c>.db</c> before and from the saved
/// <c>_main.&lt;n&gt;.chunks</c> after; a conversion that lost more objects than <c>--max-object-loss</c> allows publishes nothing.
/// </summary>
internal static class WorldConversion
{
    internal static readonly string Usage = "valheim-test convert-world --flat DIR --output NEW_DIR [--evidence NEW_DIR] [--max-object-loss PERCENT] " +
        "[--inventory FILE | --server DIR] [--server-env NAME] [--loader-package FILE] [--steam-runtime-package FILE] " +
        $"[--server-startup-seconds 1..{ServerRunPlan.MaximumStartupSeconds}] [--cli-manifest FILE --cli-files DIR] [--preflight-only]";

    /// <summary>The default share of objects a conversion may lose, in percent: the game drops obsolete data as it converts.</summary>
    internal const double DefaultMaximumLossPercent = 1;

    /// <summary>A world of millions of objects takes minutes to convert as it loads; the plain server-load default is 300 s.</summary>
    internal const int DefaultStartupSeconds = 1800;

    /// <summary>The first chunked save writes every object: the longest confirmed save the session allows.</summary>
    internal static readonly TimeSpan SaveTimeout = TimeSpan.FromSeconds(600);

    // What convert-world passes on to its server-load run unchanged.
    private static readonly string[] Forwarded = ["--inventory", "--server", "--server-env", "--loader-package", "--steam-runtime-package",
        "--server-startup-seconds", "--cli-manifest", "--cli-files"];

    /// <summary>One conversion's request and, once the copy is checked, its result.</summary>
    internal sealed class Run(string destination, WorldIdentity source, long objectsBefore, double maximumLossPercent)
    {
        internal string Destination { get; } = destination;
        internal WorldIdentity Source { get; } = source;
        internal long ObjectsBefore { get; } = objectsBefore;
        internal double MaximumLossPercent { get; } = maximumLossPercent;
        internal long? ObjectsAfter { get; private set; }

        /// <summary>The exported copy's <c>worlds_local</c>, before it is published: refused when it lost too many objects.</summary>
        internal void Verify(string worlds)
        {
            var identity = WorldIdentity.Read(worlds);
            string chunks = Path.Combine(worlds, Path.ChangeExtension(identity.File, ".chunks"));
            long after = WorldIdentity.ObjectCount(File.ReadAllBytes(chunks), identity.File);
            ObjectsAfter = after;
            if (Lost(ObjectsBefore, after, MaximumLossPercent))
                throw new InvalidDataException($"The converted world holds {after:N0} objects, {LossPercent(ObjectsBefore, after):F2} % fewer than the " +
                    $"{ObjectsBefore:N0} in {Source.Name}.db; more than --max-object-loss {MaximumLossPercent.ToString(CultureInfo.InvariantCulture)} % allows. " +
                    "No fixture was published. The server log in the evidence says what the game dropped.");
        }
    }

    internal static async Task<int> RunAsync(string[] args, Func<string[], Run, Task<int>>? serverLoad = null, TextWriter? output = null, TextWriter? error = null)
    {
        output ??= Console.Out; error ??= Console.Error;
        if (!TryRead(args, out var options, out var switches, out double maximumLoss, out string problem))
        {
            error.WriteLine(problem);
            error.WriteLine("Usage: " + Usage);
            return 2;
        }
        Run run;
        string flat;
        try
        {
            // The pair directly in DIR, or in its worlds_local/ (a save root), as server-load reads a --world-fixture.
            flat = FixtureBake.Paths(options["--flat"]).Worlds;
            string destination = ProtectedPaths.Resolve(Path.GetFullPath(options["--output"]));
            FixtureBake.RefuseOutput(destination, flat);
            if (options.TryGetValue("--evidence", out string? evidence))
                FixtureBake.RefuseOutput(destination, Path.GetFullPath(evidence));
            WorldIdentity source;
            using (WorldIdentity.AdmitFlat()) source = WorldIdentity.Read(flat);
            if (!WorldIdentity.IsFlatMetadata(source.File))
                throw new ArgumentException($"--flat {flat} holds the chunked world {source.Name}/ already: give it to --world-fixture as it is.");
            long before = FlatObjectCount(Path.Combine(flat, source.Name + ".db"));
            run = new Run(destination, source, before, maximumLoss);
            output.WriteLine($"flat world: {source.Name} (UID {source.UidText}, world version {source.WorldVersion}), {before:N0} objects in {source.Name}.db");
        }
        catch (Exception failure) when (failure is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            error.WriteLine("REFUSED: " + failure.Message);
            return 3;
        }

        var load = new List<string> { "--server-only", "--world-fixture", flat };
        foreach (string key in Forwarded)
            if (options.TryGetValue(key, out string? value)) load.AddRange([key, value]);
        if (!options.ContainsKey("--server-startup-seconds")) load.AddRange(["--server-startup-seconds", DefaultStartupSeconds.ToString(CultureInfo.InvariantCulture)]);
        if (options.TryGetValue("--evidence", out string? runOutput)) load.AddRange(["--output", runOutput]);
        if (switches.Contains("--preflight-only")) load.Add("--preflight-only");

        int result;
        // Only this run's flow admits the flat pair; every other path keeps refusing it.
        using (WorldIdentity.AdmitFlat())
            result = await (serverLoad ?? ((arguments, conversion) => ServerLoad.RunAsync(arguments, conversion: conversion)))([.. load], run).ConfigureAwait(false);
        if (switches.Contains("--preflight-only") && result == 0) return 0;
        if (result == 0 && run.ObjectsAfter is long after)
        {
            output.WriteLine($"CONVERT_WORLD_PASS: {run.Source.Name} objects before {run.ObjectsBefore:N0}, after {after:N0} " +
                $"({LossPercent(run.ObjectsBefore, after):F2} % lost; --max-object-loss {run.MaximumLossPercent.ToString(CultureInfo.InvariantCulture)} %). " +
                $"Fixture: {run.Destination}");
            output.WriteLine("Start a run from it: valheim-test start --world-fixture " + run.Destination + " [start options]");
            return 0;
        }
        // server-load's own code stands: 3 is a refusal, which may still follow a copy or launch (its evidence and env status say).
        output.WriteLine($"CONVERT_WORLD_FAIL: {run.Source.Name} objects before {run.ObjectsBefore:N0}, after " +
            (run.ObjectsAfter is long counted ? counted.ToString("N0", CultureInfo.InvariantCulture) : "not counted") + "; no fixture was published.");
        return result == 0 ? 1 : result;
    }

    internal static bool TryRead(string[] args, out Dictionary<string, string> options, out HashSet<string> switches, out double maximumLoss, out string error)
    {
        options = new(StringComparer.Ordinal);
        switches = new(StringComparer.Ordinal);
        maximumLoss = DefaultMaximumLossPercent;
        error = "";
        var singles = new HashSet<string>(["--flat", "--output", "--evidence", "--max-object-loss", .. Forwarded], StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            string key = args[i];
            if (key == "--preflight-only")
            {
                if (!switches.Add(key)) { error = "Repeated option: " + key; return false; }
                continue;
            }
            if (!singles.Contains(key)) { error = "Unknown option: " + key; return false; }
            if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            { error = "Option needs a value: " + key; return false; }
            if (!options.TryAdd(key, args[++i])) { error = "Repeated option: " + key; return false; }
        }
        if (!options.ContainsKey("--flat")) { error = "Give --flat DIR: a directory holding exactly one <name>.fwl and <name>.db."; return false; }
        if (!options.ContainsKey("--output")) { error = "Give --output NEW_DIR for the converted fixture."; return false; }
        if (options.TryGetValue("--max-object-loss", out string? loss) &&
            (!double.TryParse(loss, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out maximumLoss) ||
                !double.IsFinite(maximumLoss) || maximumLoss < 0 || maximumLoss > 100))
        { error = "--max-object-loss must be a percentage from 0 to 100."; return false; }
        if (options.TryGetValue("--server-startup-seconds", out string? startup) &&
            (!int.TryParse(startup, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) || seconds < 1 || seconds > ServerRunPlan.MaximumStartupSeconds))
        { error = $"--server-startup-seconds must be a whole number from 1 to {ServerRunPlan.MaximumStartupSeconds}."; return false; }
        if (options.ContainsKey("--server") && options.ContainsKey("--inventory"))
        { error = "Choose --inventory FILE or --server DIR, not both."; return false; }
        if (options.ContainsKey("--cli-manifest") != options.ContainsKey("--cli-files"))
        { error = "--cli-manifest and --cli-files must be given together."; return false; }
        return true;
    }

    internal static bool Lost(long before, long after, double maximumLossPercent) => LossPercent(before, after) > maximumLossPercent;

    internal static double LossPercent(long before, long after) => before <= 0 || after >= before ? 0 : (before - after) * 100.0 / before;

    /// <summary>
    /// The ZDO count a flat world's <c>.db</c> states, where the game reads it (ZNet.LoadOldWorld, ZDOMan.Load): the data version,
    /// the network time from version 4, the session ID, the next UID, then the count.
    /// </summary>
    internal static long FlatObjectCount(string db)
    {
        using var stream = File.OpenRead(db);
        Span<byte> header = stackalloc byte[28];
        int read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        int version = read >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(header) : -1;
        int at = 4 + (version >= 4 ? 8 : 0) + 8 + 4;
        if (version < 1 || read < at + 4)
            throw new InvalidDataException($"{db} is not a pre-1.0 world database: it ends before its object count.");
        int count = BinaryPrimitives.ReadInt32LittleEndian(header[at..]);
        // Each object is at least its 12-byte ID and a length.
        if (count < 0 || count > (stream.Length - at - 4) / 16)
            throw new InvalidDataException($"{db} states {count} objects, which its {stream.Length:N0} bytes cannot hold.");
        return count;
    }
}

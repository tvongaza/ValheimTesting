using System.Text.Json;
using Valheim.Testing.Game;
using Xunit;

// #1053: convert-world is the one path that admits a pre-1.0 flat world, for the one server run that saves it as a chunked fixture.
public sealed class WorldConversionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("vt-convert-world-").FullName;
    public void Dispose() => DirectoryLinks.DeleteTree(_root);

    // A flat pair as a pre-1.0 game saved it: <name>.fwl (version 37) and <name>.db with its header and objects.
    private string Flat(string name = "Campaign", int objects = 40, string? metadataName = null, string directory = "flat")
    {
        string flat = Path.Combine(_root, directory);
        Directory.CreateDirectory(flat);
        File.WriteAllBytes(Path.Combine(flat, name + ".fwl"), FakeInstalls.Metadata(metadataName ?? name, 4242, version: 37));
        File.WriteAllBytes(Path.Combine(flat, name + ".db"), Database(objects));
        return flat;
    }

    private static byte[] Database(int objects, int version = 37)
    {
        using var payload = new MemoryStream();
        using (var writer = new BinaryWriter(payload))
        {
            writer.Write(version);
            if (version >= 4) writer.Write(1234.5); // network time
            writer.Write(77L); writer.Write((uint)objects + 1); writer.Write(objects);
            writer.Write(new byte[objects * 16]);
        }
        return payload.ToArray();
    }

    [Fact] public void OnlyAnOpenScopeAdmitsTheFlatPair()
    {
        string flat = Flat();
        Assert.Contains("convert-world --flat DIR --output NEW_DIR", Assert.Throws<ArgumentException>(() => WorldIdentity.Read(flat)).Message);
        using (WorldIdentity.AdmitFlat())
        {
            var identity = WorldIdentity.Read(flat);
            Assert.Equal(("Campaign", 4242L, "Campaign.fwl", 37), (identity.Name, identity.Uid, identity.File, identity.WorldVersion));
        }
        Assert.Throws<ArgumentException>(() => WorldIdentity.Read(flat));
    }

    [Fact] public async Task TheScopeIsThisFlowsAlone()
    {
        string flat = Flat();
        using var entered = new SemaphoreSlim(0);
        using var done = new SemaphoreSlim(0);
        // Another flow started before the scope opened keeps refusing the pair while it is open.
        var other = Task.Run(async () =>
        {
            await entered.WaitAsync();
            try { return Assert.Throws<ArgumentException>(() => WorldIdentity.Read(flat)).Message; }
            finally { done.Release(); }
        });
        using (WorldIdentity.AdmitFlat())
        {
            entered.Release();
            await done.WaitAsync();
            Assert.Equal("Campaign", (await Task.Run(() => WorldIdentity.Read(flat))).Name); // work this flow starts inherits it
        }
        Assert.Contains("before Valheim 1.0", await other);
    }

    [Theory]
    [InlineData("extra")]
    [InlineData("old")]
    [InlineData("name")]
    [InlineData("nodb")]
    public void TheScopeAdmitsExactlyOneFlatPairWhoseMetadataNamesIt(string change)
    {
        string flat = Flat(metadataName: change == "name" ? "Other" : null);
        if (change == "extra") File.WriteAllText(Path.Combine(flat, "Instructions.txt"), "readme");
        if (change == "old") File.Copy(Path.Combine(flat, "Campaign.db"), Path.Combine(flat, "Campaign.db.old"));
        if (change == "nodb") File.WriteAllBytes(Path.Combine(flat, "Campaign.fwl"), FakeInstalls.Metadata("Campaign", 4242, needsDb: false, version: 37));
        using var scope = WorldIdentity.AdmitFlat();
        Exception error = change is "extra" or "old"
            ? Assert.Throws<ArgumentException>(() => WorldIdentity.Read(flat))
            : Assert.Throws<InvalidDataException>(() => WorldIdentity.Read(flat));
        Assert.Contains(change switch { "name" => "Rename the copies to Other.fwl and Other.db", "nodb" => "no saved data", _ => "exactly one <name>.fwl and <name>.db pair" },
            error.Message);
    }

    [Fact] public void AChunkedWorldAndItsConversionLeftoversKeepTheirRulesInsideTheScope()
    {
        using var scope = WorldIdentity.AdmitFlat();
        Assert.Equal("Campaign", WorldIdentity.Read(FakeInstalls.World(Path.Combine(_root, "chunked"))).Name);
        string mixed = FakeInstalls.World(Flat(directory: "mixed"));
        Assert.Contains("conversion leftovers", Assert.Throws<ArgumentException>(() => WorldIdentity.Read(mixed)).Message);
    }

    [Theory]
    [InlineData(37, true)]
    [InlineData(39, true)]
    [InlineData(40, false)] // the game refuses a flat .fwl whose version says chunked
    [InlineData(8, false)]
    public void AFlatWorldIsAdmittedBelowTheChunkedThreshold(int version, bool accepted)
    {
        string flat = Flat();
        File.WriteAllBytes(Path.Combine(flat, "Campaign.fwl"), FakeInstalls.Metadata("Campaign", 4242, version: version));
        var build = GameAssemblyVersion.Read(new MemoryStream(FakeInstalls.GameAssembly(minimum: 9, maximum: 42, chunked: 40)), "selected host");
        using var scope = WorldIdentity.AdmitFlat();
        if (accepted) Assert.Equal(version, WorldIdentity.Read(flat, build).WorldVersion);
        else Assert.Contains("world version " + version, Assert.Throws<InvalidDataException>(() => WorldIdentity.Read(flat, build)).Message);
    }

    [Theory]
    [InlineData(37)]
    [InlineData(3)] // before the network time
    public void TheFlatObjectCountIsReadWhereTheGameReadsIt(int version)
    {
        string db = Path.Combine(_root, "world.db");
        File.WriteAllBytes(db, Database(25, version));
        Assert.Equal(25, WorldConversion.FlatObjectCount(db));
        File.WriteAllBytes(db, Database(25)[..20]);
        Assert.Throws<InvalidDataException>(() => WorldConversion.FlatObjectCount(db));
        var lying = Database(25);
        BitConverter.GetBytes(1_000_000).CopyTo(lying, 24);
        File.WriteAllBytes(db, lying);
        Assert.Contains("cannot hold", Assert.Throws<InvalidDataException>(() => WorldConversion.FlatObjectCount(db)).Message);
    }

    [Fact] public void TheChunkedObjectCountIsTheListsTotalAndMustMatchItsChunks()
    {
        Assert.Equal(6, WorldIdentity.ObjectCount(FakeInstalls.ChunkList((0, 0, 1), (1, 0, 1)), "Campaign/_main.1.fwl2"));
        var list = FakeInstalls.ChunkList((0, 0, 1), (1, 0, 1));
        BitConverter.GetBytes(7).CopyTo(list, 2);
        Assert.Contains("its chunks hold 6", Assert.Throws<InvalidDataException>(() => WorldIdentity.ObjectCount(list, "Campaign/_main.1.fwl2")).Message);
        Assert.Throws<InvalidDataException>(() => WorldIdentity.ObjectCount(list[..8], "Campaign/_main.1.fwl2"));
    }

    [Theory]
    [InlineData(1000, 1000, 1, false)]
    [InlineData(1000, 1200, 0, false)] // the game may add objects
    [InlineData(1000, 990, 1, false)]
    [InlineData(1000, 989, 1, true)]
    [InlineData(1000, 0, 100, false)]
    [InlineData(1000, 999, 0, true)]
    public void ALossBeyondTheToleranceFails(long before, long after, double percent, bool lost) =>
        Assert.Equal(lost, WorldConversion.Lost(before, after, percent));

    [Theory]
    [InlineData(new[] { "--output", "out" }, "--flat")]
    [InlineData(new[] { "--flat", "dir" }, "--output")]
    [InlineData(new[] { "--flat", "dir", "--output", "out", "--max-object-loss", "101" }, "0 to 100")]
    [InlineData(new[] { "--flat", "dir", "--output", "out", "--max-object-loss", "-1" }, "0 to 100")]
    [InlineData(new[] { "--flat", "dir", "--output", "out", "--max-object-loss", "NaN" }, "0 to 100")]
    [InlineData(new[] { "--flat", "dir", "--output", "out", "--server-startup-seconds", "0" }, "from 1 to 3600")]
    [InlineData(new[] { "--flat", "dir", "--output", "out", "--cli-files", "x" }, "together")]
    [InlineData(new[] { "--flat", "dir", "--output", "out", "--mod", "x.dll" }, "Unknown option: --mod")]
    [InlineData(new[] { "--flat", "dir", "--output", "out", "--bake-fixture", "x" }, "Unknown option: --bake-fixture")]
    [InlineData(new[] { "--flat", "dir", "--output", "out", "--flat", "other" }, "Repeated option")]
    [InlineData(new[] { "--flat", "dir", "--output", "out", "--server", "a", "--inventory", "b" }, "not both")]
    public void TheCommandLineIsCheckedBeforeAnything(string[] args, string error)
    {
        Assert.False(WorldConversion.TryRead(args, out _, out _, out _, out string problem));
        Assert.Contains(error, problem);
    }

    [Fact] public async Task APairInASaveRootsWorldsLocalIsThePairServerLoadReads()
    {
        string root = Path.Combine(_root, "save-root");
        Directory.CreateDirectory(root);
        Directory.Move(Flat(), Path.Combine(root, "worlds_local"));
        string[]? seen = null;
        var output = new StringWriter();
        int result = await WorldConversion.RunAsync(["--flat", root, "--output", Path.Combine(_root, "converted")],
            (args, _) => { seen = args; return Task.FromResult(3); }, output, new StringWriter());
        Assert.Equal(3, result); // server-load's refusal code stands
        Assert.Equal(Path.Combine(root, "worlds_local"), seen![2]);
        Assert.Contains("flat world: Campaign", output.ToString());
        Assert.Contains("CONVERT_WORLD_FAIL", output.ToString());
    }

    [Fact] public async Task ARunLoadsThePairServerOnlyWithoutAModAndReportsTheObjects()
    {
        string flat = Flat(objects: 3), destination = Path.Combine(_root, "converted");
        string[]? seen = null;
        var output = new StringWriter();
        int result = await WorldConversion.RunAsync(["--flat", flat, "--output", destination, "--server-env", "local-server", "--evidence", Path.Combine(_root, "evidence")],
            (args, run) =>
            {
                seen = args;
                Assert.Equal("Campaign", WorldIdentity.Read(flat).Name); // admitted for the run's own flow
                Assert.Equal(3, run.ObjectsBefore);
                run.Verify(FakeInstalls.World(Path.Combine(_root, "saved"))); // what the export checks before it publishes
                return Task.FromResult(0);
            }, output, new StringWriter());
        Assert.Equal(0, result);
        Assert.Equal(new[] { "--server-only", "--world-fixture", flat, "--server-env", "local-server", "--server-startup-seconds", "1800",
            "--output", Path.Combine(_root, "evidence") }, seen);
        Assert.Contains("CONVERT_WORLD_PASS: Campaign objects before 3, after 3", output.ToString());
        Assert.Throws<ArgumentException>(() => WorldIdentity.Read(flat)); // and only for it
    }

    [Fact] public async Task ACopyThatLostObjectsIsRefusedBeforeItIsPublished()
    {
        string flat = Flat(objects: 100);
        var output = new StringWriter();
        int result = await WorldConversion.RunAsync(["--flat", flat, "--output", Path.Combine(_root, "converted")], (_, run) =>
        {
            var error = Assert.Throws<InvalidDataException>(() => run.Verify(FakeInstalls.World(Path.Combine(_root, "saved"))));
            Assert.Contains("97.00 % fewer", error.Message);
            return Task.FromResult(1); // server-load reports the failed export
        }, output, new StringWriter());
        Assert.Equal(1, result);
        Assert.Contains("CONVERT_WORLD_FAIL", output.ToString());
    }

    [Theory]
    [InlineData("existing")]
    [InlineData("inside")]
    [InlineData("chunked")]
    public async Task ABadRequestIsRefusedBeforeAnyRun(string problem)
    {
        string flat = problem == "chunked" ? FakeInstalls.World(Path.Combine(_root, "flat")) : Flat();
        string destination = problem == "inside" ? Path.Combine(flat, "converted") : Path.Combine(_root, "converted");
        if (problem == "existing") Directory.CreateDirectory(destination);
        var error = new StringWriter();
        bool ran = false;
        int result = await WorldConversion.RunAsync(["--flat", flat, "--output", destination], (_, _) => { ran = true; return Task.FromResult(0); },
            new StringWriter(), error);
        Assert.Equal(3, result);
        Assert.False(ran);
        Assert.StartsWith("REFUSED: ", error.ToString());
    }

    // The export's converted branch: the game saved <name>/ beside the untouched pair, and its own backup; only <name>/ is published.
    [Fact] public void TheExportPublishesOnlyTheSavedFolder()
    {
        string flat = Flat(objects: 3);
        FixtureBake.Input input;
        using (WorldIdentity.AdmitFlat()) input = FixtureBake.Prepare(flat, Path.Combine(_root, "run"));
        string evidence = Path.Combine(_root, "evidence"), worlds = Path.Combine(evidence, "host-world", "worlds_local");
        Directory.CreateDirectory(worlds);
        foreach (string file in Directory.EnumerateFiles(flat)) File.Copy(file, Path.Combine(worlds, Path.GetFileName(file)));
        FakeInstalls.Backup(FakeInstalls.World(worlds, save: 2));
        File.WriteAllText(Path.Combine(evidence, "result.json"), JsonSerializer.Serialize(new { Passed = true, CleanupVerified = true,
            Provenance = new Dictionary<string, string> { ["runId"] = "run-test", ["serverStopsClean"] = "true", ["bakeSaveNumber"] = "2" } }));
        string dependencyLock = Path.Combine(_root, "dependencies.lock.json");
        File.WriteAllText(dependencyLock, "pinned dependencies");
        var build = FixtureBake.CaptureBuild([], dependencyLock);

        string refused = Path.Combine(_root, "refused");
        var strict = new WorldConversion.Run(refused, input.Identity, 100, 1);
        Assert.Throws<InvalidDataException>(() => FixtureBake.Export(evidence, refused, input, build, CancellationToken.None, strict.Verify, []));
        Assert.False(Path.Exists(refused));

        string destination = Path.Combine(_root, "converted");
        var run = new WorldConversion.Run(destination, input.Identity, 3, 1);
        FixtureBake.Export(evidence, destination, input, build, CancellationToken.None, run.Verify, []);
        Assert.Equal(3, run.ObjectsAfter);
        string exported = Path.Combine(destination, "worlds_local");
        Assert.Equal(new[] { "Campaign" }, Directory.EnumerateFileSystemEntries(exported).Select(Path.GetFileName));
        var identity = WorldIdentity.Read(exported);
        Assert.Equal(("Campaign", 4242L, "Campaign/_main.2.fwl2"), (identity.Name, identity.Uid, identity.File));
        _ = FixtureBake.Check(destination); // a ready --world-fixture, with its manifest
    }
}

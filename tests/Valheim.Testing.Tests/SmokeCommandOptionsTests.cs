using Xunit;

public sealed class SmokeCommandOptionsTests
{
    public static IEnumerable<object[]> ClientRoleFlags()
    {
        foreach (string option in SmokeCommandOptions.ClientRoleOptions)
            yield return [option, option == "--client-dependency" ? "Private=private.dll" : "value"];
    }

    [Theory, MemberData(nameof(ClientRoleFlags))]
    public void ClientRoleOptionsAreForegroundJoinedServerLoadOnly(string option, string value)
    {
        foreach (var command in new[] { SmokeCommandOptions.Command.Start, SmokeCommandOptions.Command.Build, SmokeCommandOptions.Command.ServerLoadAb })
            Assert.False(SmokeCommandOptions.TryRead(["--mod", "server.dll", option, value], command, true, out _, out _));
        Assert.False(ServerLoad.TryRead(["--mod", "server.dll", "--server-only", option, value], out _, out _));
        Assert.False(DetachedSession.TryServerArgs(["--server-only", option, value], out _, out _));
    }

    [Fact] public void IndependentClientSelectionAndJoinedActorAssertionsPreserveTheirInputs()
    {
        Assert.True(ServerLoad.TryRead(["--mod", "server.dll", "--client-mod", "client.dll", "--client-mod", "another.dll",
            "--client-config", "same.cfg", "--client-search-root", "client-deps", "--client-optional-reference", "Optional",
            "--client-plugin-file", "data.json", "--client-plugin-dir", "assets", "--client-env", "named-environment",
            "--assert-command", "server_probe", "--assert-line", " SERVER prefix ",
            "--client-assert-command", "client_probe", "--client-assert-line", " CLIENT prefix "], out var args, out string error), error);
        Assert.Equal(["server.dll"], args!.Mods);
        Assert.Equal(["client.dll", "another.dll"], args.ClientSelection!.Mods);
        Assert.Equal(["same.cfg"], args.ClientSelection.RunInputs.Configs);
        Assert.Equal("named-environment", args.Options["--client-env"]);
        Assert.Equal(" CLIENT prefix ", args.Options["--client-assert-line"]);
        Assert.True(ServerLoad.TryRead(["--mod", "server.dll", "--client-assert-command", "probe", "--client-assert-line", "READY"], out var bare, out error), error);
        Assert.Null(bare!.ClientSelection);
        Assert.False(ServerLoad.TryRead(["--mod", "server.dll", "--bake-fixture", "new", "--assert-command", "probe", "--assert-line", "READY"], out _, out _));
    }

    [Fact] public void AMalformedClientDependencyNamesTheClientOption()
    {
        Assert.False(ServerLoad.TryRead(["--mod", "server.dll", "--client-project", "mod.csproj", "--client-dependency", "broken"], out _, out string error));
        Assert.Contains("--client-dependency must be", error);
    }

    public static IEnumerable<object[]> BadClientSelections()
    {
        yield return [new[] { "--client-project", "mod.csproj", "--client-mod", "mod.dll" }];
        yield return [new[] { "--client-project", "mod.csproj", "--client-build-inputs", "build.json" }];
        yield return [new[] { "--client-mod", "mod.dll", "--client-dependency", "Private=private.dll" }];
        yield return [new[] { "--client-project", "mod.csproj", "--client-dependency", "broken" }];
        foreach (string key in new[] { "--client-build-inputs", "--client-search-root", "--client-optional-reference", "--client-config", "--client-plugin-file", "--client-plugin-dir" })
            yield return [new[] { key, "unselected" }];
        yield return [new[] { "--client-project", "one.csproj", "--client-project", "two.csproj" }];
        yield return [new[] { "--scenario", "scenario.dll", "--client-assert-command", "probe", "--client-assert-line", "READY" }];
        yield return [new[] { "--scenario", "scenario.dll", "--assert-command", "probe", "--assert-line", "READY" }];
    }
    [Theory, MemberData(nameof(BadClientSelections))]
    public void ConflictingOrUnusedClientSelectionsRefuseBeforeAnyMachineChoice(string[] options) =>
        Assert.False(ServerLoad.TryRead(["--mod", "server.dll", .. options], out _, out _));

    [Theory]
    [InlineData("")] [InlineData(" ")] [InlineData("line\nnext")] [InlineData("line\rnext")] [InlineData("NUL\0value")]
    public void BothAssertionPairsRefuseEmptyOrControlledCommandAndPrefix(string bad)
    {
        foreach (string prefix in new[] { "--", "--client-" })
        {
            Assert.False(ServerLoad.TryRead(["--mod", "server.dll", prefix + "assert-command", bad, prefix + "assert-line", "READY"], out _, out _));
            Assert.False(ServerLoad.TryRead(["--mod", "server.dll", prefix + "assert-command", "probe", prefix + "assert-line", bad], out _, out _));
            Assert.False(ServerLoad.TryRead(["--mod", "server.dll", prefix + "assert-command", "probe"], out _, out _));
            Assert.False(ServerLoad.TryRead(["--mod", "server.dll", prefix + "assert-line", "READY"], out _, out _));
        }
    }

    [Fact] public void SeededStartRetainsTheExactRequestAndDoesNotImplyNoMod()
    {
        Assert.True(StartArguments.TryRead(["--mod", "candidate.dll", "--world-seed", "aBc123"], out var first, out string error), error);
        Assert.Equal("aBc123", first!.Create!.Seed);
        Assert.Equal(first.Create.Name, first.Options["--world-name"]);
        Assert.DoesNotContain("--no-mod", first.Switches);
        Assert.True(StartArguments.TryRead(["--no-mod", "--world-seed", "aBc123", "--world-name", "Fresh-World"], out var named, out error), error);
        Assert.Equal("Fresh-World", named!.Create!.Name);
    }

    public static IEnumerable<object[]> InvalidSeedOptions()
    {
        yield return [new[] { "--world-name", "Fresh" }];
        yield return [new[] { "--world-seed", "abc", "--world-fixture", "fixture" }];
        yield return [new[] { "--world-seed", "abc", "--compare-mod", "other", "--compare-source", "commit" }];
        yield return [new[] { "--world-seed", "a b" }];
        yield return [new[] { "--world-seed", "abc", "--world-name", "CON" }];
    }

    [Theory]
    [MemberData(nameof(InvalidSeedOptions))]
    public void InvalidSeedCombinationsRefuseBeforeMachineSelection(string[] options) =>
        Assert.False(StartArguments.TryRead(["--mod", "candidate.dll", .. options], out _, out _));

    [Theory]
    [InlineData("Build")]
    [InlineData("ServerLoad")]
    [InlineData("ServerLoadAb")]
    public void SeededCreationIsNotAnUnimplementedServerOrBuildOption(string command) =>
        Assert.False(SmokeCommandOptions.TryRead(["--mod", "candidate.dll", "--world-seed", "abc"], Enum.Parse<SmokeCommandOptions.Command>(command), true, out _, out _));

    [Fact]
    public void NoModIsExplicitStartOnlyAndRetainsTheExistingRunInputs()
    {
        Assert.True(StartArguments.TryRead(["--no-mod", "--hold", "--config", "example.cfg", "--env", "CONTROL=" + ExplicitRunInputsTests.Opaque],
            out var parsed, out string error), error);
        Assert.Contains("--no-mod", parsed!.Switches);
        Assert.Empty(parsed.List("--mod"));
        Assert.Equal(["example.cfg"], parsed.RunInputs.Configs);
        Assert.Equal(ExplicitRunInputsTests.Opaque, parsed.RunInputs.Environment["CONTROL"]);
        Assert.False(StartArguments.TryRead([], out _, out error));
        Assert.Equal("Missing: --mod", error);
        foreach (var command in new[] { SmokeCommandOptions.Command.Build, SmokeCommandOptions.Command.ServerLoad, SmokeCommandOptions.Command.ServerLoadAb })
        {
            Assert.False(SmokeCommandOptions.TryRead(["--no-mod"], command, true, out _, out error));
            Assert.Equal("Unknown option: --no-mod", error);
        }
        Assert.False(StartArguments.TryRead(["--no-mod", "--no-mod"], out _, out error));
        Assert.Equal("Repeated option: --no-mod", error);
        Assert.False(StartArguments.TryRead(["--no-mod", "value"], out _, out error));
        Assert.Equal("Unknown option: value", error);
        Assert.False(StartArguments.TryRead(["--no-mod", "--env", "DOORSTOP_CUSTOM=value"], out _, out _));
        Assert.False(StartArguments.TryRead(["--no-mod", "--config", "valheimCLI.valheimCLI.cfg"], out _, out _));
    }

    [Theory]
    [InlineData("--mod")]
    [InlineData("--project")]
    [InlineData("--build-inputs")]
    [InlineData("--source")]
    [InlineData("--compare-mod")]
    [InlineData("--compare-source")]
    [InlineData("--dependency")]
    [InlineData("--search-root")]
    [InlineData("--optional-reference")]
    [InlineData("--scenario")]
    [InlineData("--scenario-project")]
    public void NoModRefusesContradictorySelectionsBeforeMachineSelection(string option)
    {
        Assert.False(StartArguments.TryRead(["--no-mod", option, "missing-input"], out _, out string error));
        Assert.Contains("--no-mod", error);
        Assert.Contains(option, error);
    }

    public static IEnumerable<object[]> SharedBadOptions()
    {
        yield return [new[] { "--client-architecture", "native" }];
        yield return [new[] { "--join-seconds", "9" }];
        yield return [new[] { "--join-seconds", "43201" }];
        yield return [new[] { "--join-seconds", "1.5" }];
        yield return [new[] { "--expected-log-error", "error" }];
        yield return [new[] { "--expected-log-reason", "reason" }];
        yield return [new[] { "--client-loader-package", "one", "--client-loader-package", "two" }];
        yield return [new[] { "--hold", "--hold" }];
        yield return [new[] { "--client-env" }];
        yield return [new[] { "--does-not-exist", "value" }];
    }

    [Theory]
    [MemberData(nameof(SharedBadOptions))]
    public void SharedBadOptionsGiveTheSameRefusal(string[] extra)
    {
        string[] start = ["--mod", "mod.dll", "--output", "new-run", .. extra];
        string[] server = ["--mod", "mod.dll", "--output", "new-run", .. extra];
        Assert.False(StartArguments.TryRead(start, out _, out _, out _, out _, out string startError));
        Assert.False(ServerLoad.TryRead(server, out _, out string serverError));
        Assert.Equal(startError, serverError);
        string[] comparison = ["--mod", "mod.dll", "--mod", "other.dll", "--remove-mod", "other.dll", "--output", "new-run", .. extra];
        if (Array.IndexOf(extra, "--hold") < 0)
        {
            Assert.False(SmokeCommandOptions.TryRead(comparison, SmokeCommandOptions.Command.ServerLoadAb,
                allowImplicitMod: false, out _, out string comparisonError));
            Assert.Equal(startError, comparisonError);
        }
    }

    [Fact]
    public void SharedClientLoaderAndJoinBudgetHaveTheSameMeaning()
    {
        string[] options = ["--mod", "mod.dll", "--output", "new-run", "--client-loader-package", "client.json", "--join-seconds", "600"];
        Assert.True(StartArguments.TryRead(options, out var start, out _, out _, out _, out string startError), startError);
        Assert.True(ServerLoad.TryRead(options, out var server, out string serverError), serverError);
        Assert.Equal(start!["--client-loader-package"], server!.Options["--client-loader-package"]);
        Assert.Equal(start["--join-seconds"], server.Options["--join-seconds"]);
        Assert.False(StartArguments.TryRead([.. options, "--loader-package", "server.json"], out _, out _, out _, out _, out _));
        Assert.True(ServerLoad.TryRead([.. options, "--loader-package", "server.json"], out _, out _));
    }

    // Copy mode is gone (#641): --copy-game is an unknown option like any other, through the one parser, with no message of its own.
    [Fact]
    public void CopyGameIsAnUnknownOption()
    {
        Assert.False(StartArguments.TryRead(["--mod", "mod.dll", "--copy-game"], out _, out _, out _, out _, out string startError));
        Assert.Equal("Unknown option: --copy-game", startError);
        Assert.False(ServerLoad.TryRead(["--mod", "mod.dll", "--copy-game"], out _, out string serverError));
        Assert.Equal(startError, serverError);
        Assert.False(SmokeCommandOptions.TryRead(["--mod", "mod.dll", "--mod", "other.dll", "--remove-mod", "other.dll", "--output", "new-run",
            "--copy-game"], SmokeCommandOptions.Command.ServerLoadAb, allowImplicitMod: false, out _, out string comparisonError));
        Assert.Equal(startError, comparisonError);
    }

    [Fact]
    public void LongGenerationBudgetBelongsToDedicatedServerRuns()
    {
        Assert.True(ServerLoad.TryRead(["--mod", "mod.dll", "--server-only", "--server-startup-seconds", "900"],
            out var server, out string error), error);
        Assert.Equal("900", server!.Options["--server-startup-seconds"]);
        Assert.False(StartArguments.TryRead(["--mod", "mod.dll", "--server-startup-seconds", "900"],
            out _, out _, out _, out _, out error));
        Assert.Contains("--server-startup-seconds", error);
        Assert.True(ServerLoad.TryRead(["--mod", "mod.dll", "--server-startup-seconds", "3600"], out _, out error), error);
        Assert.False(ServerLoad.TryRead(["--mod", "mod.dll", "--server-startup-seconds", "3601"], out _, out error));
        Assert.Contains("1 to 3600", error);
        Assert.True(ServerLoad.TryRead(["--mod", "mod.dll", "--world-fixture", "fixture"], out _, out error), error);
        Assert.False(ServerLoad.TryRead(["--mod", "mod.dll", "--bake-fixture", "new-fixture",
            "--assert-command", "cli_world", "--assert-line", "WORLD"], out _, out error));
        Assert.Contains("--server-only", error);
    }

    [Fact]
    public void ImplicitModIsAcceptedOnlyByTheOneShotCommandPath()
    {
        Assert.True(StartArguments.TryRead(["--output", "new-run"], out _, out var startMods, out _, out _, out _, allowImplicitMod: true));
        Assert.Empty(startMods!);
        Assert.True(ServerLoad.TryRead(["--output", "new-run"], out var server, out _, allowImplicitMod: true));
        Assert.Empty(server!.Mods);
        Assert.False(StartArguments.TryRead(["--output", "new-run"], out _, out _, out _, out _, out _));
        Assert.False(ServerLoad.TryRead(["--output", "new-run"], out _, out _));
    }

    [Fact]
    public void BothOneShotCommandsAllowTheSameDefaultOutputRule()
    {
        Assert.True(StartArguments.TryRead(["--mod", "mod.dll"], out var start, out _, out _, out _, out _));
        Assert.True(ServerLoad.TryRead(["--mod", "mod.dll"], out var server, out _));
        Assert.False(start!.ContainsKey("--output"));
        Assert.False(server!.Options.ContainsKey("--output"));
        string automatic = SmokeCommandOptions.Output(start);
        Assert.StartsWith(Path.Combine(Valheim.Testing.Game.EnvironmentInventory.ThisMachine.DataRoot, "valheim-test-runs") +
            Path.DirectorySeparatorChar, automatic, StringComparison.Ordinal);
        string existing = Directory.CreateTempSubdirectory("smoke-output-").FullName;
        try
        {
            Assert.Contains("existing evidence", Assert.Throws<IOException>(() => SmokeCommandOptions.Output(
                new Dictionary<string, string> { ["--output"] = existing })).Message);
        }
        finally { Directory.Delete(existing); }
    }

    [Fact]
    public void OutputCannotLeaveGeneratedSourcesInsideTheModProject()
    {
        string project = Directory.CreateTempSubdirectory("smoke-output-project-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(project, "MyMod.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            string nested = Path.Combine(project, "valheim-test-runs", "one");
            Assert.Contains("outside the mod project", Assert.Throws<ArgumentException>(() =>
                SmokeCommandOptions.Output(new Dictionary<string, string> { ["--output"] = nested })).Message);
            string sibling = Path.Combine(Path.GetDirectoryName(project)!, "sibling-" + Guid.NewGuid().ToString("N"));
            Assert.Equal(sibling, SmokeCommandOptions.Output(new Dictionary<string, string> { ["--output"] = sibling }));
        }
        finally { Directory.Delete(project, recursive: true); }
    }

    [Fact]
    public void UnreadableOutputAncestorIsNamedBeforeAnyOutputIsCreated()
    {
        string root = Directory.CreateTempSubdirectory("smoke-output-unreadable-").FullName;
        try
        {
            string output = Path.Combine(root, "new", "run");
            var error = Assert.Throws<IOException>(() => SmokeCommandOptions.Output(
                new Dictionary<string, string> { ["--output"] = output },
                parent => parent == root ? throw new UnauthorizedAccessException("listing denied") : false));
            Assert.Contains(root, error.Message);
            Assert.Contains("omit --output", error.Message);
            Assert.IsType<UnauthorizedAccessException>(error.InnerException);
            Assert.False(Path.Exists(Path.Combine(root, "new")));
        }
        finally { Directory.Delete(root); }
    }

    [Fact]
    public void StartNamesTheRenamedClientLoaderOption()
    {
        Assert.False(StartArguments.TryRead(["--mod", "mod.dll", "--loader-package", "loader.json"],
            out _, out _, out _, out _, out string error));
        Assert.Contains("--client-loader-package", error);
    }

    [Fact]
    public void LoaderProvenanceUsesTheSameRoleKeysForEachCommand()
    {
        var provenance = new Dictionary<string, string>();
        SmokeInputResolver.RecordLoader(provenance, "client", null,
            new Valheim.Testing.GameSessions.ShippedLoader.Choice("unused.json", "mismatched source pair"));

        Assert.Equal("mismatched source pair", provenance["clientLoaderShipped"]);
        Assert.DoesNotContain("bepInExPackageShipped", provenance.Keys);
    }

    [Fact]
    public void ComparisonOnlyAcceptsOneExplicitRemovalAndOutput()
    {
        string[] mods = ["--mod", "a.dll", "--mod", "b.dll"];
        Assert.False(SmokeCommandOptions.TryRead(mods, SmokeCommandOptions.Command.ServerLoadAb,
            allowImplicitMod: false, out _, out string missing));
        Assert.Contains("--remove-mod", missing);
        Assert.False(SmokeCommandOptions.TryRead([.. mods, "--remove-mod", "b.dll"],
            SmokeCommandOptions.Command.ServerLoadAb, allowImplicitMod: false, out _, out string noOutput));
        Assert.Contains("--output", noOutput);
        Assert.False(SmokeCommandOptions.TryRead([.. mods, "--remove-mod", "b.dll", "--remove-mod", "a.dll", "--output", "run"],
            SmokeCommandOptions.Command.ServerLoadAb, allowImplicitMod: false, out _, out string duplicate));
        Assert.Contains("Repeated option", duplicate);
        Assert.True(SmokeCommandOptions.TryRead([.. mods, "--remove-mod", "b.dll", "--output", "run"],
            SmokeCommandOptions.Command.ServerLoadAb, allowImplicitMod: false, out var parsed, out _));
        Assert.Equal("b.dll", parsed!.Options["--remove-mod"]);
    }

    // #1009: start --menu-only holds a client at its main menu. It needs --hold, refuses every world, scenario and comparison
    // option by name, and is no option of any other command.
    [Fact] public void MenuOnlyIsAHeldStartWithoutAWorld()
    {
        Assert.True(StartArguments.TryRead(["--no-mod", "--menu-only", "--hold"], out var parsed, out string error), error);
        Assert.Contains("--menu-only", parsed!.Switches);
        Assert.Equal("true", parsed.Options["--menu-only"]);
        Assert.True(StartArguments.TryRead(["--mod", "mod.dll", "--hold", "--menu-only", "--env", "EXAMPLE=1"], out _, out error), error);

        Assert.False(StartArguments.TryRead(["--no-mod", "--menu-only"], out _, out error));
        Assert.Equal("--menu-only needs --hold: the run stops at the main menu and holds the client there for cli --phase menu commands until finish.", error);
        Assert.False(StartArguments.TryRead(["--no-mod", "--menu-only", "--hold", "--menu-only"], out _, out error));
        Assert.Equal("Repeated option: --menu-only", error);
        foreach (var command in new[] { SmokeCommandOptions.Command.ServerLoad, SmokeCommandOptions.Command.ServerLoadAb, SmokeCommandOptions.Command.Build })
        {
            Assert.False(SmokeCommandOptions.TryRead(["--menu-only", "--mod", "mod.dll", "--hold"], command, true, out _, out error));
            Assert.Equal("Unknown option: --menu-only", error);
        }
    }

    public static IEnumerable<object[]> MenuOnlyConflicts() =>
        SmokeCommandOptions.MenuOnlyConflicts.Select(option => new object[] { option, option switch
        {
            "--world-seed" => "AbCdEf1234",
            "--join-seconds" => "60",
            _ => "value",
        } });

    [Theory, MemberData(nameof(MenuOnlyConflicts))]
    public void MenuOnlyRefusesEveryWorldOptionByName(string option, string value)
    {
        string[] mod = option is "--compare-mod" or "--compare-source" or "--scenario" or "--scenario-project" ? ["--mod", "mod.dll"] : ["--no-mod"];
        Assert.False(StartArguments.TryRead([.. mod, "--menu-only", "--hold", option, value], out _, out string error));
        Assert.Equal($"--menu-only holds the client at its main menu and enters no world: leave out {option}.", error);
    }
}

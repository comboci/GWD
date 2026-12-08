using GenericWeb.DeploymentManager.Services;

internal static class InitialIisFeatureEvidenceTests
{
    internal static async Task<int> RunAsync()
    {
        int passed = 0;
        void Check(bool ok, string description)
        {
            if (!ok) throw new InvalidOperationException(description);
            Console.WriteLine("PASS " + description); passed++;
        }
        async Task Reject<T>(Func<Task> run, string description) where T : Exception
        {
            try { await run(); }
            catch (T) { Check(true, description); return; }
            throw new InvalidOperationException(description);
        }

        string[] modern = ["IIS-StaticContent", "IIS-DefaultDocument"];
        string[] classic = [..modern, "IIS-ASPNET45", "IIS-NetFxExtensibility45", "IIS-ISAPIExtensions", "IIS-ISAPIFilter"];
        var logs = new List<string>();
        int calls = 0;
        static CommandResult Enabled(string feature) =>
            new(0, $"Feature Information:\r\nFeature Name : {feature}\r\nState : Enabled\r\nThe operation completed successfully.\r\n", "");
        Task<CommandResult> Read(string feature, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            calls++;
            return Task.FromResult(Enabled(feature));
        }

        var scope = new InitialIisFeatureEvidence();
        Task<string?> Probe(bool reuse, CancellationToken ct = default) =>
            scope.CheckAsync(modern, Read, reuse, logs.Add, ct);
        Check(await Probe(false) is null && calls == 2, "IIS feature authorization reads both required features");
        for (int i = 0; i < 3; i++)
            Check(await Probe(true) is null && calls == 2, "IIS intermediate feature check reuses exact complete evidence");
        Check(await Probe(false) is null && calls == 4, "IIS final mutation boundary performs both fresh reads");
        Check(logs.Count(x => x.Contains("REUSED:")) == 3 && logs.Count(x => x.Contains("FRESH:")) == 2,
            "IIS feature log distinguishes fresh probes and preliminary reuse");
        Check(await new InitialIisFeatureEvidence().CheckAsync(modern, Read, true, logs.Add, default) is null && calls == 6,
            "IIS fresh attempt or standalone scope cannot reuse another attempt's evidence");
        Check(await scope.CheckAsync(classic, Read, true, logs.Add, default) is null && calls == 12,
            "IIS changed feature contract requires a complete fresh check");
        Check(await Probe(true) is null && calls == 14, "IIS returning to a different contract rechecks the full set");

        foreach (var bad in new[]
        {
            new CommandResult(1, Enabled(modern[0]).Output, ""),
            new CommandResult(0, Enabled(modern[0]).Output, "Access denied"),
            Enabled(modern[0]) with { Output = Enabled(modern[0]).Output.Replace("State : Enabled", "State : Disabled") },
            Enabled(modern[0]) with { Output = Enabled(modern[0]).Output.Replace("State : Enabled", "State : Enable Pending") },
            Enabled(modern[0]) with { Output = Enabled(modern[0]).Output.Replace("State : Enabled", "State : Enabled Pending") },
            Enabled(modern[0]) with { Output = Enabled(modern[0]).Output + "State : Disabled\r\n" },
            Enabled(modern[0]) with { Output = "[... earlier process output omitted\n" + Enabled(modern[0]).Output },
            Enabled("IIS-OtherFeature"),
            new CommandResult(0, "State : Enabled", "")
        })
        {
            Check(await scope.CheckAsync(modern, (_, _) => Task.FromResult(bad), false, logs.Add, default) == modern[0],
                "IIS failed, pending, truncated or ambiguous fresh evidence rejects feature");
            var before = calls;
            Check(await Probe(true) is null && calls == before + 2, "IIS failed refresh invalidates prior success");
        }

        var partial = await scope.CheckAsync(modern, (feature, _) => Task.FromResult(
            feature == modern[0] ? Enabled(feature) : new CommandResult(1, "", "")), false, logs.Add, default);
        Check(partial == modern[1], "IIS partially successful feature set is not admitted");
        var prior = calls;
        Check(await Probe(true) is null && calls == prior + 2, "IIS partial set cannot be reused");

        await Reject<TimeoutException>(() => scope.CheckAsync(modern,
            (_, _) => Task.FromException<CommandResult>(new TimeoutException("fixture")), false, logs.Add, default),
            "IIS feature timeout propagates");
        prior = calls;
        Check(await Probe(true) is null && calls == prior + 2, "IIS timeout invalidates positive evidence");

        using (var cts = new CancellationTokenSource())
        {
            await Reject<OperationCanceledException>(() => scope.CheckAsync(modern, (feature, _) =>
            {
                cts.Cancel();
                return Task.FromResult(Enabled(feature));
            }, false, logs.Add, cts.Token), "IIS cancelled fresh read does not publish evidence");
        }
        prior = calls;
        Check(await Probe(true) is null && calls == prior + 2, "IIS cancelled result is never reused");

        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            await Reject<OperationCanceledException>(() => Probe(true, cts.Token),
                "IIS cancelled preliminary read cannot consume cached evidence");
        }
        prior = calls;
        Check(await Probe(true) is null && calls == prior + 2, "IIS cancelled preliminary read invalidates cache");
        return passed;
    }
}

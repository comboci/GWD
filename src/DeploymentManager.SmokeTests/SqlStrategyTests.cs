using System.IO.Compression;
using System.Text.Json;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;
using Microsoft.Data.SqlClient;

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class SqlStrategyTests
{
    private static int _passed;
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Console.WriteLine("PASS: " + name);
        _passed++;
    }
    private static DeploymentProfile Profile(bool windows = true) => new()
    {
        SqlInstance = "test-instance", DatabaseName = "TestDatabase", UseWindowsAuthentication = windows,
        SqlUserName = "configured-user", SqlPassword = "Synthetic;quoted'\" secret-71!"
    };
    private static async Task<Exception> Fails(Func<Task> action)
    {
        try { await action(); } catch (Exception ex) { return ex; }
        throw new InvalidOperationException("Expected operation to fail");
    }
    // Pure connection-builder tests: synthetic values, no SQL service opens.
    private static void FullDeploySourceCredential()
    {
        var type = typeof(SqlConnectionStrategy).Assembly.GetType("GenericWeb.DeploymentManager.Services.SqlDatabaseAdvisoryProbe", true)!;
        var build = type.GetMethod("BuildConnection", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static,
            binder: null, types: [typeof(DeploymentProfile), typeof(string), typeof(bool)], modifiers: null)!;
        var p = new DeploymentProfile
        {
            BuildMode = "Full IIS Deploy", DatabaseMode = DatabaseContract.SqlServer, DatabaseProvider = "SqlServer",
            ConnectionStringName = "Fixture", SqlInstance = "fixture-instance", DatabaseName = "FixtureCatalog",
            UseWindowsAuthentication = false, SqlUserName = "sa"
        };
        var declared = new SqlConnectionStringBuilder
        {
            DataSource = p.SqlInstance, InitialCatalog = p.DatabaseName, UserID = "sa", Password = "Synthetic-source-only-71!"
        };
        SqlConnectionStringBuilder Effective() => (SqlConnectionStringBuilder)build.Invoke(null, [p, declared.ConnectionString, false])!;
        void Reject(string name)
        {
            try { _ = Effective(); }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is InvalidOperationException)
            { Check(true, name); return; }
            throw new InvalidOperationException(name);
        }
        Check(Effective().UserID == "sa" && Effective().Password == declared.Password && !p.SqlCredentialConfigured,
            "Full SQL uses exact declared SA password without promoting a displayed suggestion to an explicit override");
        p.SqlPassword = "Synthetic-explicit-candidate-72!";
        p.SqlCredentialConfigured = true;
        Check(Effective().Password == p.SqlPassword && Effective().Password != declared.Password,
            "Explicit Full SQL candidate supersedes the source credential");
        p.SqlPassword = "";
        p.SqlCredentialConfigured = true;
        Reject("Explicitly cleared password does not fall back to source");
        p.SqlCredentialConfigured = false;
        p.SqlInstance = "other-fixture-instance";
        Reject("Source credential is never reused on a different instance");
        p.SqlInstance = declared.DataSource;
        p.DatabaseName = "OtherCatalog";
        Reject("Source credential is never reused for a different selected catalog");
        p.DatabaseName = declared.InitialCatalog;
        p.SqlUserName = "other-login";
        Reject("Source credential is never reused for a different login");
        p.SqlUserName = "sa";
        Check(Effective().Password == declared.Password, "Returning to the exact declared selection restores the source suggestion");
        Check(!SqlConnectionStrategy.IsPasswordRejection(-2, 0), "SQL timeout is not a password rejection");
    }

    // Pure prefill fixtures: no SQL service, no operational password.
    private static void ProjectSqlUtilityDefaults()
    {
        var type = typeof(SqlConnectionStrategy).Assembly.GetType(
            "GenericWeb.DeploymentManager.Services.SqlUtilityProjectDefaults", true)!;
        var from = type.GetMethod("FromDeclared", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var p = new DeploymentProfile
        {
            ApplicationName = "Fixture", DatabaseMode = DatabaseContract.SqlServer,
            DatabaseProvider = "SqlServer", ConnectionStringName = "Fixture",
            SqlInstance = "fixture-instance", DatabaseName = "FixtureCatalog",
            UseWindowsAuthentication = false, SqlUserName = "fixture-login"
        };
        var declared = new SqlConnectionStringBuilder
        {
            DataSource = p.SqlInstance, InitialCatalog = p.DatabaseName,
            UserID = p.SqlUserName, Password = "Synthetic-utility;quoted-71!", TrustServerCertificate = true
        };
        object? Seed() => from.Invoke(null, [p, declared.ConnectionString]);
        object? Value(object seed, string property) => type.GetProperty(property,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(seed);
        declared.Encrypt = SqlConnectionEncryptOption.Strict;
        declared.HostNameInCertificate = "fixture.sql.test";
        declared.MultiSubnetFailover = true;
        var seed = Seed()!;
        Check((string)Value(seed, "Server")! == p.SqlInstance &&
            (string)Value(seed, "Database")! == p.DatabaseName &&
            !(bool)Value(seed, "Integrated")! &&
            (string)Value(seed, "User")! == p.SqlUserName &&
            (string)Value(seed, "Password")! == declared.Password &&
            (bool)Value(seed, "TrustCertificate")!, "SQL utility defaults preserve exact selected SQL credentials");
        Check(!p.SqlCredentialConfigured && p.SqlPassword == "", "prefill does not modify deployment credentials");
        Check(!seed.ToString()!.Contains(declared.Password, StringComparison.Ordinal), "prefill type does not render the secret in ToString");
        // Inspect the actual builder used for inventory, never open a network connection.
        var specType = type.Assembly.GetType("GenericWeb.DeploymentManager.Services.SqlUtilityConnectionSpec", true)!;
        var spec = Activator.CreateInstance(specType, [p.SqlInstance, false, p.SqlUserName, declared.Password, true])!;
        var members = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var template = (string)Value(seed, "ConnectionString")!;
        Check(new SqlConnectionStringBuilder(template).Password.Length == 0, "transport template excludes the project password");
        specType.GetProperty("DeclaredConnection", members)!.SetValue(spec, template);
        var built = (SqlConnectionStringBuilder)specType.GetMethod("BuildConnection", members)!.Invoke(spec, ["master"])!;
        Check(built.Encrypt.Equals(declared.Encrypt) && built.HostNameInCertificate == declared.HostNameInCertificate &&
            built.MultiSubnetFailover && built.InitialCatalog == "master" && built.Password == declared.Password,
            "Independent utility inventory preserves the selected TLS settings and exact login");
        p.SqlInstance = "different-instance";
        Check((string)Value(Seed()!, "Password")! == "", "utility does not borrow source password for another server");
        p.SqlInstance = declared.DataSource;
        p.SqlUserName = "different-user";
        Check((string)Value(Seed()!, "Password")! == "", "utility does not borrow source password for another login");
        p.SqlUserName = declared.UserID;
        p.SqlPassword = "Synthetic-explicit-72!";
        p.SqlCredentialConfigured = true;
        Check((string)Value(Seed()!, "Password")! == p.SqlPassword, "explicit project credential wins");
        p.SqlPassword = "";
        var missing = Seed()!;
        Check((string)Value(missing, "Password")! == "" && (string)Value(missing, "Server")! == declared.DataSource &&
            (string)Value(missing, "User")! == declared.UserID && !(bool)Value(missing, "Integrated")!,
            "missing password preserves the selected server, SQL login and catalog for manual completion");
        p.UseWindowsAuthentication = true;
        var integrated = Seed()!;
        Check((bool)Value(integrated, "Integrated")! &&
            (string)Value(integrated, "User")! == "" && (string)Value(integrated, "Password")! == "",
            "Windows authentication never seeds a SQL password");
        p.DatabaseMode = DatabaseContract.Local;
        Check(Seed() is null, "non-SQL project has no utility defaults");
    }

    // Pure gate interpretation only; does not open a SQL connection.
    private static void ActivationDatabaseEvidence()
    {
        var method = typeof(SqlServerService).GetMethod("InterpretActivationDatabaseEvidence",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        bool Verify(int? id,bool absent,bool files) => (bool)method.Invoke(null,[id,absent,files])!;
        void Reject(int? id,bool absent,bool files,string name)
        {
            try { _=Verify(id,absent,files); }
            catch(System.Reflection.TargetInvocationException ex) when(ex.InnerException is IOException)
            { Check(true,name);return; }
            throw new InvalidOperationException(name);
        }
        Check(Verify(7,false,true),"Activation accepts verified existing database without requiring creation privilege");
        Check(!Verify(null,true,false),"Activation reports genuinely proven absent database");
        Reject(null,false,false,"Activation rejects invisible/unproven absence");
        Reject(null,true,true,"Activation rejects inconsistent catalog/file evidence");
        Reject(7,true,false,"Activation rejects existing database without file inventory");
        Reject(0,true,true,"Activation rejects invalid database identity");
    }

    public static async Task RunAsync(string testRoot)
    {
        FullDeploySourceCredential();
        ProjectSqlUtilityDefaults();
        ActivationDatabaseEvidence();
        var attempts = new List<bool>();
        var messages = new List<string>();
        var p = Profile();
        var strategy = new SqlConnectionStrategy(messages.Add, s => [s, "alternate-endpoint"], (c, ct) =>
        {
            var cs = new SqlConnectionStringBuilder(c.ConnectionString);
            attempts.Add(cs.IntegratedSecurity);
            if (cs.IntegratedSecurity) throw new InvalidOperationException("Login is from an untrusted domain and cannot be used with Integrated authentication");
            return Task.CompletedTask;
        });
        using (await strategy.OpenAsync(p, "master")) { }
        Check(attempts.SequenceEqual(new[] { true, false }), "Untrusted-domain failure falls back once to configured SQL credential, before alternate endpoints");
        Check(strategy.State(p).Verified && !strategy.State(p).Integrated && !strategy.State(p).DatabaseVerified, "Fallback records effective SQL auth; master verification does not claim database verified");
        using (await strategy.OpenAsync(p, p.DatabaseName)) { }
        using (await strategy.OpenAsync(p, "master")) { }
        Check(attempts.SequenceEqual(new[] { true, false, false, false }), "Subsequent database and health connections never retry hidden Integrated authentication");
        Check(strategy.State(p).DatabaseVerified, "Database open records actual catalog verification");
        var built = new SqlConnectionStringBuilder(strategy.BuildConnectionString(p));
        Check(!built.IntegratedSecurity && built.UserID == p.SqlUserName && built.Password == p.SqlPassword && !built.PersistSecurityInfo,
            "Application connection string uses successful auth and exact configured credential");
        // The Full IIS Deploy candidate must never route through legacy
        // endpoint/authentication fallback or lose declared transport options.
        var full = Profile(false);
        full.BuildMode = "Full IIS Deploy";
        var exactBuilder = new SqlConnectionStringBuilder
        {
            DataSource = full.SqlInstance, InitialCatalog = full.DatabaseName,
            IntegratedSecurity = false, UserID = full.SqlUserName, Password = full.SqlPassword,
            TrustServerCertificate = false, ApplicationName = "ExactFullDeploy"
        };
        exactBuilder["Encrypt"] = "True";
        var exactProperty = typeof(DeploymentProfile).GetProperty("SqlFullDeployConnectionString",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        exactProperty.SetValue(full, exactBuilder.ConnectionString);
        var exactAttempts = new List<SqlConnectionStringBuilder>();
        var legacyCandidates = 0;
        var exactFailure = false;
        var fullStrategy = new SqlConnectionStrategy(messages.Add, instance =>
        {
            legacyCandidates++;
            return new[] { instance, "alternate-endpoint" };
        }, (c, _) =>
        {
            exactAttempts.Add(new SqlConnectionStringBuilder(c.ConnectionString));
            if (exactFailure) throw new InvalidOperationException("untrusted domain");
            return Task.CompletedTask;
        });
        using (await fullStrategy.OpenAsync(full, "master")) { }
        using (await fullStrategy.OpenAsync(full, full.DatabaseName)) { }
        Check(legacyCandidates == 0 && exactAttempts.Count == 2 &&
            exactAttempts[0].InitialCatalog == "master" && exactAttempts[1].InitialCatalog == full.DatabaseName &&
            exactAttempts.All(x => x.DataSource == full.SqlInstance && x.UserID == full.SqlUserName &&
                x.Password == full.SqlPassword && !x.TrustServerCertificate &&
                x["Encrypt"].ToString() == exactBuilder["Encrypt"].ToString() && !x.Pooling),
            "Full deployment SQL checks retain the verified transport and selected identity");
        exactFailure = true;
        await Fails(async () => { using var c = await fullStrategy.OpenAsync(full, "master"); });
        Check(legacyCandidates == 0 && exactAttempts.Count == 3 && !fullStrategy.State(full).Verified,
            "Full deployment exact connection failure cannot trigger fallback");
        full.DatabaseName = "DifferentCatalog";
        await Fails(async () => { using var c = await fullStrategy.OpenAsync(full, "master"); });
        Check(exactAttempts.Count == 3 && legacyCandidates == 0, "Stale Full deployment SQL candidate is rejected before connecting");
        var fingerprint = strategy.Fingerprint(p);
        p.SiteName = "Changed unrelated IIS site";
        Check(strategy.State(p).Verified && strategy.Fingerprint(p) == fingerprint, "Unrelated settings and state reads preserve verification");
        foreach (var change in new Action<DeploymentProfile>[] {
            x => x.SqlInstance += "2", x => x.DatabaseName += "2", x => x.UseWindowsAuthentication = !x.UseWindowsAuthentication,
            x => x.SqlUserName += "2", x => x.SqlPassword += "2" })
        {
            var profile = Profile(false);
            using (await strategy.OpenAsync(profile, "master")) { }
            var before = strategy.Fingerprint(profile);
            change(profile);
            Check(!strategy.State(profile).Verified && strategy.Fingerprint(profile) != before, "Configuration change invalidates verification: " + (_passed - 5));
        }
        var calls = 0;
        var failure = new SqlConnectionStrategy(messages.Add, s => [s], (_, _) => { calls++; throw new InvalidOperationException("untrusted domain"); });
        var absent = Profile(); absent.SqlPassword = "";
        await Fails(async () => { using var c = await failure.OpenAsync(absent, "master"); });
        Check(calls == 1 && !failure.State(absent).Verified, "Absent credentials never trigger guessed fallback");
        calls = 0;
        var suggested = Profile(); suggested.SqlCredentialConfigured = false;
        await Fails(async () => { using var c = await failure.OpenAsync(suggested, "master"); });
        Check(calls == 1, "Generated but unapplied password is ineligible for fallback");
        suggested.UseWindowsAuthentication = false; calls = 0;
        await Fails(async () => { using var c = await failure.OpenAsync(suggested, "master"); });
        Check(calls == 0, "Generated but unapplied password is ineligible for direct SQL authentication");
        calls = 0;
        var network = new SqlConnectionStrategy(messages.Add, s => [s], (_, _) => { calls++; throw new TimeoutException("network timed out"); });
        await Fails(async () => { using var c = await network.OpenAsync(Profile(), "master"); });
        Check(calls == 1, "Network failure does not switch authentication");
        calls = 0;
        var failBoth = new SqlConnectionStrategy(messages.Add, s => [s], (c, _) =>
        {
            calls++; throw new InvalidOperationException(new SqlConnectionStringBuilder(c.ConnectionString).IntegratedSecurity ? "untrusted domain" : "SQL login rejected");
        });
        var both = Profile();
        var bothError = await Fails(async () => { using var c = await failBoth.OpenAsync(both, "master"); });
        Check(calls == 2 && !failBoth.State(both).Verified && bothError.Message.Contains("SQL Authentication fallback"), "Failed fallback leaves unverified state and identifies both auth attempts");
        var cancel = false;
        var cancelled = new SqlConnectionStrategy(messages.Add, s => [s], (_, _) => cancel ? Task.FromCanceled(new CancellationToken(true)) : Task.CompletedTask);
        var cancelProfile = Profile(false);
        using (await cancelled.OpenAsync(cancelProfile, "master")) { }
        cancel = true;
        var cancelError = await Fails(async () => { using var c = await cancelled.OpenAsync(cancelProfile, "master"); });
        Check(cancelError is OperationCanceledException && cancelled.State(cancelProfile).Verified, "Cancellation does not invalidate a previously verified connection");
        strategy.Invalidate(p, "Real SQL operation failure");
        Check(!strategy.State(p).Verified && !strategy.State(p).DatabaseVerified && !strategy.State(p).Integrated, "Real operation failure invalidates verification while retaining successful auth selection");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new SqlConnectionStrategy(messages.Add, s => [s], async (_, _) => { entered.SetResult(); await release.Task; });
        var stale = Profile(false);
        var pending = delayed.OpenAsync(stale, "master");
        await entered.Task;
        stale.DatabaseName = "ChangedDuringOpen";
        release.SetResult();
        var staleError = await Fails(async () => { using var c = await pending; });
        Check(staleError is OperationCanceledException && !delayed.State(stale).Verified, "In-flight result cannot verify edited configuration");
        var concurrentAttempts = new List<bool>();
        var concurrent = new SqlConnectionStrategy(messages.Add, s => [s], async (c, ct) =>
        {
            var integrated = new SqlConnectionStringBuilder(c.ConnectionString).IntegratedSecurity;
            concurrentAttempts.Add(integrated); await Task.Delay(5, ct);
            if (integrated) throw new InvalidOperationException("untrusted domain");
        });
        var cp = Profile();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ => { using var c = await concurrent.OpenAsync(cp, "master"); }));
        Check(concurrentAttempts.Count(x => x) == 1 && concurrentAttempts.Count == 9, "Concurrent health and deployment opens share one serialized fallback decision");
        var serialized = JsonSerializer.Serialize(p);
        Check(!serialized.Contains("SqlPassword") && !serialized.Contains("RemotePassword") && !serialized.Contains("SqlCredentialConfigured"), "Profile serialization excludes credentials and session authorization state");
        var legacy = JsonSerializer.Deserialize<DeploymentProfile>("{\"SqlPassword\":\"legacy-plaintext\"}")!;
        Check(legacy.SqlPassword == "" && !legacy.SqlCredentialConfigured, "Legacy plaintext profile credentials are ignored");
        var secret = p.SqlPassword;
        var variants = new[] { secret, JsonSerializer.Serialize(secret)[1..^1], secret.Replace("'", "''"), Uri.EscapeDataString(secret) };
        foreach (var variant in variants) Check(!SecretRedactor.Redact("provider detail " + variant).Contains(variant), "Redacts registered raw/escaped secret variant");
        Check(!SecretRedactor.Redact("Password=\"unknown; quoted value\";Database=db").Contains("quoted value"), "Redacts legacy quoted semicolon password");
        Check(!SecretRedactor.Redact("{\"SqlPassword\":\"unknown\\\" json secret\"}").Contains("json secret"), "Redacts legacy JSON password with escaped quote");
        var data = new AppDataService();
        var log = new LogService(data);
        log.Write("bare secret " + secret);
        InternalDiagnostics.Record(new Exception("provider exposed " + secret), "SQL");
        var report = data.SaveErrorReport("failure " + secret);
        data.SaveProjectProfile(p);
        Check(!File.ReadAllText(log.LogFile).Contains(secret) && !File.ReadAllText(report).Contains(secret)
            && Directory.GetFiles(data.InternalDiagnosticsFolder).All(f => !File.ReadAllText(f).Contains(secret)), "Disk log, error report and internal diagnostics redact before writing");
        var rawLog = Path.Combine(testRoot, "legacy.log"); File.WriteAllText(rawLog, "Password=\"old; unregistered value\";\n" + secret);
        var bundle = new DiagnosticBundleService().ExportSectionToFile(Path.Combine(testRoot, "diagnostic.zip"), DiagnosticExportSection.CurrentLog,
            p, new DeploymentHistoryService(), rawLog, null, null);
        using (var zip = ZipFile.OpenRead(bundle))
        using (var reader = new StreamReader(zip.GetEntry("logs/current-session.log")!.Open()))
        {
            var content = reader.ReadToEnd();
            Check(!content.Contains(secret) && !content.Contains("unregistered value"), "Diagnostic ZIP sanitizes historical and current secrets");
        }
        Check(messages.Any(m => m.Contains("Windows Authentication failed")) && messages.Any(m => m.Contains("fallback")) && messages.All(m => !m.Contains(secret)),
            "Auth logs identify failed/used/fallback methods without secrets");
        var runner = new CommandRunner();
        var sql = new SqlServerService(runner, new PrerequisiteService(runner), strategy);
        await sql.TestConnectionWithSafeFallbackAsync(p);
        await sql.TestConnectionAsync(p);
        Check(!attempts[^1] && !attempts[^2] && strategy.State(p).Verified, "Manual/automatic and health service APIs reuse the successful auth strategy");
        var clone = JsonSerializer.Deserialize<DeploymentProfile>(JsonSerializer.Serialize(p))!;
        clone.SqlPassword = p.SqlPassword;
        typeof(SqlConnectionStrategy).GetMethod("ShareSession", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(strategy, [p, clone]);
        Check(ReferenceEquals(strategy.State(p), strategy.State(clone)), "Workspace profile clone shares exact verification session");
        var deploy = new DeploymentService(runner, sql, data);
        var output = Path.Combine(testRoot, "publish"); Directory.CreateDirectory(output);
        foreach (var file in new[] { "appsettings.json", "appsettings.Production.json" })
            File.WriteAllText(Path.Combine(output, file), "{\"Keep\":\"unchanged\",\"ConnectionStrings\":{\"DefaultConnection\":\"Server=old;Integrated Security=true\"}}");
        deploy.WriteConnectionString(output, p);
        foreach (var file in new[] { "appsettings.json", "appsettings.Production.json" })
        {
            using var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, file)));
            var cs = new SqlConnectionStringBuilder(settings.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString());
            Check(!cs.IntegratedSecurity && cs.Password == p.SqlPassword && settings.RootElement.GetProperty("Keep").GetString() == "unchanged",
                "Effective SQL auth written without altering unrelated application settings: " + file);
        }
        Check(ProductInfo.Version == "72.0.0", "Built assembly version is 72.0.0");
        Console.WriteLine($"SQL STRATEGY TESTS: {_passed} passed. Transport is simulated; no SQL Server/IIS runtime acceptance is claimed.");
    }
}

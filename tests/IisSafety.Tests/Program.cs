using GenericWeb.DeploymentManager.Services;
using System.Text.Json;

int passed = 0;
void Check(bool condition, string name) { if (!condition) throw new Exception(name); Console.WriteLine("PASS " + name); passed++; }
async Task Fails(Func<Task> operation, string name, string? expected = null)
{
    try { await operation(); }
    catch (IOException ex)
    {
        Check(expected is null || ex.Message.Contains(expected, StringComparison.Ordinal), name);
        return;
    }
    throw new Exception("Expected failure: " + name);
}
IisSafety Fake(Func<string, CommandResult> response, List<string> calls, List<string>? logs = null) =>
    new((c, _) => { calls.Add(c); return Task.FromResult(response(c)); }, x => logs?.Add(x));
CommandResult State(string s) => new(0, s, "");
foreach (var state in new[] { "Started", "Stopped" })
{
    var calls = new List<string>();
    var actual = await Fake(c => State(c.StartsWith("list app ") ? "pool" : state), calls).ValidateAsync("site", "pool", default);
    Check(actual.Site == state && actual.Pool == state && calls.Count == 3, "independent preflight " + state);
    Check(calls[1].StartsWith("list app ") && calls[2].StartsWith("list apppool "), "root pool identity before configured pool state " + state);
}
foreach (var state in new[] { "Unknown", "Starting", "Stopping", "", "Started\nUnknown", "ERROR" })
    await Fails(() => Fake(c => State(c.Contains("list site") ? state : "Started"), new()).ValidateAsync("site", "pool", default), "block site " + state);
await Fails(() => Fake(c => State(c.StartsWith("list app ") ? "pool" : c.Contains("list apppool") ? "Unknown" : "Started"), new()).ValidateAsync("site", "pool", default), "block unknown pool with healthy site", "apppool=Unknown");
await Fails(() => Fake(_ => new(5, "", "access denied"), new()).ValidateAsync("site", "pool", default), "access denied blocks", "IIS_ACCESS_DENIED");
{
    var calls = new List<string>();
    await Fails(() => Fake(c => State(c.StartsWith("list app ") ? "NSPOffice" : "Started"), calls)
        .ValidateAsync("NSPOffice", "NSPOfficePool", default), "profile pool mismatch identifies actual pool", "actual_pool='NSPOffice'");
    Check(calls.Count == 2 && calls.All(x => !x.StartsWith("list apppool ")), "stale configured pool never queried");
}
{
    var calls = new List<string>();
    await Fails(() => Fake(c => c == "list apppool /text:name" ? State("other") :
        c.StartsWith("list apppool ") ? new(1, "", "") :
        State(c.StartsWith("list app ") ? "pool" : "Started"), calls)
        .ValidateAsync("site", "pool", default), "silent exit one requires inventory proof of missing pool", "IIS_TARGET_NOT_FOUND");
    Check(calls.Count == 4 && calls.All(x => x.StartsWith("list ")), "missing pool classification is read-only");
}
await Fails(() => Fake(c => c == "list apppool /text:name" ? State("pool") : new(1, "", ""), new())
    .StateAsync("apppool", "pool", default), "silent command failure with existing pool is not absence", "IIS_COMMAND_FAILED");
await Fails(() => Fake(c => c == "list site /text:name" ? State("other") : new(1, "", ""), new())
    .StateAsync("site", "site", default), "missing site classified using inventory", "IIS_TARGET_NOT_FOUND");
await Fails(() => Fake(c => c == "list apppool /text:name" ? State("[... earlier process output omitted") : new(1, "", ""), new())
    .StateAsync("apppool", "pool", default), "incomplete inventory never proves absence", "IIS_INVENTORY_INCOMPLETE");
await Fails(() => Fake(c => State(c.StartsWith("list app ") ? "pool\nother" : "Started"), new())
    .ValidateAsync("site", "pool", default), "ambiguous root pool output rejected", "IIS_ROOT_POOL_UNVERIFIED");
foreach (var exit in new[] { 0, 1 })
{
    var logs = new List<string>();
    await Fails(() => Fake(_ => new(exit, "HRESULT 0x80010006", "bogus state"), new(), logs).ValidateAsync("site", "pool", default), "HRESULT blocks even zero exit " + exit, "IIS_MANAGEMENT_FAILURE");
    Check(logs.Any(x => x.Contains("management_failure=True") && x.Contains("stdout=") && x.Contains("stderr=")), "command diagnostics retained");
}
{
    var calls = new List<string>();
    await Fails(() => Fake(_ => State("Unknown"), calls).TransitionAsync("site", "site", "Stopped", default), "unknown stop blocked");
    Check(calls.Count == 1 && calls.All(x => x.StartsWith("list")), "unknown never mutates");
}
{
    var calls = new List<string>();
    await Fake(_ => State("Stopped"), calls).TransitionAsync("site", "site", "Stopped", default);
    Check(calls.Count == 1, "stopped stop idempotent");
}
foreach (var desired in new[] { "Stopped", "Started" })
{
    var calls = new List<string>(); int reads = 0;
    var fake = Fake(c => c.StartsWith("list") ? State(reads++ == 0 ? (desired == "Stopped" ? "Started" : "Stopped") : desired) : State(""), calls);
    await fake.TransitionAsync("site", "site", desired, default);
    Check(calls.Count == 3, "transition observed before and after " + desired);
}
{
    var calls = new List<string>();
    await Fails(() => Fake(c => c.StartsWith("list") ? State("Started") : new(1, "stop failed", ""), calls).TransitionAsync("site", "site", "Stopped", default), "failed stop propagates");
    Check(calls.Count == 2, "failed stop not retried");
}
{
    var root = Path.Combine(Path.GetTempPath(), "gwd-test-" + Guid.NewGuid().ToString("N"));
    var locks = Path.Combine(root, "locks"); var journals = Path.Combine(root, "attempts");
    try
    {
        using (var first = new IisDeploymentAttempt(locks, journals, new[] { "site:a", "pool:a", "path:a" }, "one", _ => { }))
        {
            await Fails(() => { using var other = new IisDeploymentAttempt(locks, journals, new[] { "site:a", "pool:b", "path:b" }, "two", _ => { }); return Task.CompletedTask; }, "same site rejects concurrent profile");
            first.Stage("PREFLIGHT", "RUNNING"); first.Stage("PREFLIGHT", "PASS");
            first.BeginMutation();
            first.Stage("STOP", "RUNNING");
            first.RecordRecovery("FILES_RESTORED / IIS_UNHEALTHY");
        }
        await Fails(() => { using var retry = new IisDeploymentAttempt(locks, journals, new[] { "site:b", "pool:a", "path:b" }, "retry", _ => { }); return Task.CompletedTask; }, "unresolved pool blocks changed site retry");
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(journals, "one.json")));
        Check(doc.RootElement.GetProperty("Stages").GetProperty("STOP").GetString() == "FAILED", "failed running stage persisted");
        Check(doc.RootElement.GetProperty("Stages").GetProperty("FILE_DEPLOY").GetString() == "SKIPPED", "failed STOP skips files");
        Check(doc.RootElement.GetProperty("Recovery").GetString() == "FILES_RESTORED / IIS_UNHEALTHY", "independent file/service recovery persisted");
        Check(doc.RootElement.GetProperty("DurationMs").TryGetProperty("STOP", out _), "stage duration persisted");
        using (var clean = new IisDeploymentAttempt(locks, journals, new[] { "site:c" }, "clean", _ => { })) { clean.BeginMutation(); clean.Resolve(); }
        using var again = new IisDeploymentAttempt(locks, journals, new[] { "site:c" }, "again", _ => { });
        Check(true, "resolved attempt allows new lease");
    }
    finally { Directory.Delete(root, true); }
}
{
    var calls = new List<string>(); var logs = new List<string>();
    await IisDiagnostics.CollectAsync(command => { calls.Add(command); if (command.Contains("apppool")) throw new IOException("access denied"); return Task.CompletedTask; },
        () => throw new IOException("Event Log denied"), "site", "pool", logs.Add);
    Check(calls.Count == 3, "one diagnostic failure preserves other IIS observations");
    Check(logs.Any(x => x.Contains("Event Log unavailable")) && logs.Any(x => x.Contains("access denied")), "Event Log failure nonfatal and explicit");
}
{
    var calls = new List<string>();
    await Fails(() => Fake(c => c.StartsWith("list") ? State("Stopped") : new(1, "HRESULT 0x80010006", ""), calls).TransitionAsync("site", "site", "Started", default), "start failure propagated for rollback");
    Check(calls.Count == 2, "start management failure never blindly retried");
}
{
    // Simulate the session writer's exact Windows file-sharing flags.
    var root = Path.Combine(Path.GetTempPath(), "gwd-log-sharing-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var file = Path.Combine(root, "active.log");
    try
    {
        using (var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read))
        using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false), 1024, leaveOpen: true))
        {
            writer.AutoFlush = true;
            writer.WriteLine("start");
            writer.WriteLine("original deployment error");
            Check(DeploymentLogTailReader.ReadLastLines(file, 1)
                .SequenceEqual(new[] { "original deployment error" }), "active writer permits diagnostic log-tail reader");
            writer.WriteLine("recovery failed");
            Check(DeploymentLogTailReader.ReadLastLines(file, 2)
                .SequenceEqual(new[] { "original deployment error", "recovery failed" }),
                "bounded log tail keeps the most recent lines while append writer remains open");
            Check(DeploymentLogTailReader.ReadLastLines(file, 0).Count == 0,
                "zero-line diagnostic request returns empty");
        }
        Check(DeploymentLogTailReader.ReadLastLines(Path.Combine(root, "missing.log"), 20).Count == 0,
            "missing active log does not prevent diagnostic recovery");
    }
    finally { Directory.Delete(root, true); }
}
// V352: reproduce an empty AppCmd inventory with native exit 1.
const string emptyInventory = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<appcmd>\r\n</appcmd>\r\n";
foreach (var kind in new[] { "site", "app", "vdir", "apppool" })
{
    var proofCalls = 0;
    var result = await IisInventoryReader.ReadAsync("list " + kind + " /xml",
        (_, _) => Task.FromResult(new CommandResult(1, emptyInventory, "")),
        (requested, _) => { Check(requested == kind, "independent proof collection " + kind); proofCalls++; return Task.FromResult(State("GWD_IIS_COUNT=0")); },
        _ => { }, default);
    Check(result.ExitCode == 0 && result.Output == emptyInventory && proofCalls == 1, "verified empty XML accepted " + kind);
}
foreach (var response in new[] {
    new CommandResult(1, "", ""), new CommandResult(1, "<appcmd>", ""),
    new CommandResult(1, "<appcmd><SITE /></appcmd>", ""),
    new CommandResult(1, "<appcmd>access denied</appcmd>", ""),
    new CommandResult(1, "<appcmd><!-- error --></appcmd>", ""),
    new CommandResult(1, "<!DOCTYPE appcmd [<!ENTITY x 'abc'>]><appcmd/>", ""),
    new CommandResult(1, "[... earlier process output omitted]<appcmd/>", ""),
    new CommandResult(1, emptyInventory, "access denied"),
    new CommandResult(5, emptyInventory, "")
})
{
    var result = await IisInventoryReader.ReadAsync("list site /xml", (_, _) => Task.FromResult(response),
        (_, _) => throw new Exception("Invalid inventory must not reach empty proof"), _ => { }, default);
    Check(result == response && result.ExitCode != 0, "invalid inventory remains failed: " + response.Output);
}
foreach (var proof in new[] { State("GWD_IIS_COUNT=1"), State(""), State("GWD_IIS_COUNT=0\nextra"),
    new CommandResult(1, "GWD_IIS_COUNT=0", ""), new CommandResult(0, "GWD_IIS_COUNT=0", "error") })
{
    var result = await IisInventoryReader.ReadAsync("list site /xml", (_, _) => Task.FromResult(new CommandResult(1, emptyInventory, "")),
        (_, _) => Task.FromResult(proof), _ => { }, default);
    Check(result.ExitCode == 1, "unconfirmed inventory remains failed");
}
foreach (var command in new[] { "list site /name:\"test\" /xml", "delete site /site.name:\"test\"", "list site /name:\"test\" /text:state" })
{
    var result = await IisInventoryReader.ReadAsync(command, (_, _) => Task.FromResult(new CommandResult(1, emptyInventory, "")),
        (_, _) => throw new Exception("Filtered or mutating commands must not use empty exception"), _ => { }, default);
    Check(result.ExitCode == 1, "no empty exception for " + command);
}
foreach (var kind in new[] { "site", "apppool" })
{
    var calls = new List<string>();
    var result = await IisInventoryReader.ReadAsync("list " + kind + " /text:name", (cmd, _) =>
    {
        calls.Add(cmd);
        return Task.FromResult(new CommandResult(1, cmd.EndsWith("/xml") ? emptyInventory : "", ""));
    }, (_, _) => Task.FromResult(State("GWD_IIS_COUNT=0")), _ => { }, default);
    Check(result.ExitCode == 0 && calls.SequenceEqual(new[] { "list " + kind + " /text:name", "list " + kind + " /xml" }),
        "empty text inventory requires XML and independent count " + kind);
}
{
    var result = await IisInventoryReader.ReadAsync("list site /text:name", (cmd, _) =>
        Task.FromResult(cmd.EndsWith("/xml") ? new CommandResult(0, "<appcmd><SITE /></appcmd>", "") : new CommandResult(1, "", "")),
        (_, _) => throw new Exception("Nonempty XML cannot confirm absent collection"), _ => { }, default);
    Check(result.ExitCode == 1, "empty text cannot override nonempty XML");
    var normal = State("<appcmd><SITE /></appcmd>");
    result = await IisInventoryReader.ReadAsync("list site /xml", (_, _) => Task.FromResult(normal),
        (_, _) => throw new Exception("Successful normal inventory must not spawn proof"), _ => { }, default);
    Check(result == normal, "nonempty successful inventory unchanged");
}

// V353: independent local configuration proof; no live IIS or PowerShell.
{
    var empty = System.Xml.Linq.XDocument.Parse("<configuration><system.applicationHost><sites><siteDefaults /></sites><applicationPools><applicationPoolDefaults /></applicationPools></system.applicationHost></configuration>");
    var local = System.Xml.Linq.XDocument.Parse("<configuration><configurationRedirection enabled='false' /></configuration>");
    foreach (var kind in new[] { "site", "app", "vdir", "apppool" })
        Check(IisInventoryReader.IsLocallyEmpty(kind, empty, local), "local empty configuration proof " + kind);
    foreach (var config in new[] {
        "<configuration><system.applicationHost><sites><site name='live' id='1'/></sites></system.applicationHost></configuration>",
        "<configuration><system.applicationHost><sites configSource='external.config'/></system.applicationHost></configuration>",
        "<configuration><system.applicationHost><sites><unexpected/></sites></system.applicationHost></configuration>",
        "<configuration><system.applicationHost><sites/><sites/></system.applicationHost></configuration>",
        "<configuration><system.applicationHost/><location path=''><system.applicationHost><sites/></system.applicationHost></location></configuration>",
        "<configuration><system.applicationHost/></configuration>"
    })
        Check(!IisInventoryReader.IsLocallyEmpty("site", System.Xml.Linq.XDocument.Parse(config), local), "ambiguous/nonempty local configuration blocked");
    Check(!IisInventoryReader.IsLocallyEmpty("site", empty, System.Xml.Linq.XDocument.Parse("<configuration><configurationRedirection enabled='true'/></configuration>")), "shared configuration blocked");
    Check(!IisInventoryReader.IsLocallyEmpty("site", empty, System.Xml.Linq.XDocument.Parse("<configuration/>")), "unknown redirection blocked");
    Check(!IisInventoryReader.IsLocallyEmpty("apppool", System.Xml.Linq.XDocument.Parse("<configuration><system.applicationHost><applicationPools><add name='live'/></applicationPools></system.applicationHost></configuration>"), local), "nonempty app pools blocked");

    // V354: realistic documented redirection.config shape, with shared configuration OFF.
    const string standardRedirection = "<configuration><configSections><section name='configurationRedirection'/></configSections><configProtectedData><providers><add name='IISRsaProvider' type='' keyContainerName='iisConfigurationKey'/></providers></configProtectedData><!-- shared configuration disabled --><configurationRedirection enabled='false'/></configuration>";
    var standard = System.Xml.Linq.XDocument.Parse(standardRedirection);
    foreach (var kind in new[] { "site", "app", "vdir", "apppool" })
    {
        Check(IisInventoryReader.IsLocallyEmpty(kind, empty, standard), "standard local IIS metadata accepted " + kind);
        var accepted = await IisInventoryReader.ReadAsync("list " + kind + " /xml",
            (_, _) => Task.FromResult(new CommandResult(1, emptyInventory, "")),
            (requested, _) => Task.FromResult(IisInventoryReader.IsLocallyEmpty(requested, empty, standard)
                ? State("GWD_IIS_COUNT=0") : new CommandResult(1, "", "local proof rejected")), _ => { }, default);
        Check(accepted.ExitCode == 0 && accepted.Output == emptyInventory, "standard local empty inventory verified end-to-end " + kind);
    }
    var defaultOff = System.Xml.Linq.XDocument.Parse(standardRedirection.Replace(" enabled='false'", ""));
    Check(IisInventoryReader.IsLocallyEmpty("site", empty, defaultOff), "schema default redirection disabled");
    var liveSites = System.Xml.Linq.XDocument.Parse("<configuration><system.applicationHost><sites><site name='existing' id='1'/></sites></system.applicationHost></configuration>");
    Check(!IisInventoryReader.IsLocallyEmpty("site", liveSites, standard), "standard metadata cannot hide existing site");
    Check(IisInventoryReader.LocalEmptyFailure("site", liveSites, standard) == "Local IIS collection is not empty.", "distinct nonempty diagnostic");
    foreach (var invalid in new[] {
        standardRedirection.Replace("enabled='false'", "enabled='true'"),
        standardRedirection.Replace("enabled='false'", "enabled='invalid'"),
        standardRedirection.Replace("enabled='false'", "enabled='false' configSource='external.config'"),
        standardRedirection.Replace("enabled='false'", "enabled='false' unknown='true'"),
        standardRedirection.Replace("<configSections>", "<configSections configSource='external.config'>"),
        standardRedirection.Replace("<configProtectedData>", "<configProtectedData file='external.config'>"),
        standardRedirection.Replace("</configuration>", "<configurationRedirection enabled='false'/></configuration>"),
        standardRedirection.Replace("</configuration>", "<configSections/></configuration>"),
        standardRedirection.Replace("</configuration>", "<location path=''/></configuration>"),
        standardRedirection.Replace("<configurationRedirection enabled='false'/>", "<configurationRedirection>unexpected</configurationRedirection>"),
        standardRedirection.Replace("<configurationRedirection enabled='false'/>", "")
    })
        Check(!IisInventoryReader.IsLocallyEmpty("site", empty, System.Xml.Linq.XDocument.Parse(invalid)), "unsupported/shared redirection remains blocked");
}

{
    // Pure path policy: no files created, no IIS or system folders inspected.
    var volume = Path.GetPathRoot(Path.GetTempPath())!;
    var inetpub = Path.Combine(volume, "inetpub");
    var shared = Path.Combine(inetpub, "wwwroot");
    var app = IisHostingPathPolicy.Suggest(shared, "NSPOffice");
    Check(app == Path.Combine(shared, "NSPOffice"), "new site gets named application child folder");
    Check(IisHostingPathPolicy.IsSharedContainer(shared) && IisHostingPathPolicy.IsSharedContainer(shared + Path.DirectorySeparatorChar), "shared web root rejected");
    Check(IisHostingPathPolicy.IsSharedContainer(inetpub) && IisHostingPathPolicy.IsSharedContainer(Path.Combine(inetpub, "history", "site")), "IIS infrastructure rejected");
    Check(!IisHostingPathPolicy.IsSharedContainer(app), "dedicated wwwroot child allowed");
    Check(!IisHostingPathPolicy.IsSharedContainer(Path.Combine(volume, "DedicatedSites", "NSPOffice")), "explicit dedicated external hosting path allowed");
    Check(IisHostingPathPolicy.Suggest(shared, "..") == Path.Combine(shared, "WebApplication"), "empty/dot folder cannot resolve to shared root");
    Check(Path.GetFileName(IisHostingPathPolicy.Suggest(shared, "CON")) == "_CON", "reserved Windows device name sanitized");
    Check(IisHostingPathPolicy.NeedsNewIdentity("Default Web Site") && !IisHostingPathPolicy.NeedsNewIdentity("NSPOffice"), "only missing/default site identities need replacement");
}
{
    var simple = SqlUtilityScriptBatches.Parse("SELECT 1;\r\nGO\r\nSELECT 2;");
    Check(simple.Length == 2 && simple[1].Contains("SELECT 2"), "SQL client separates actual GO batches");
    var quoted = SqlUtilityScriptBatches.Parse("SELECT 'line\nGO\nline';\nGO -- comment\nSELECT [a]]b] FROM [T];");
    Check(quoted.Length == 2 && quoted[0].Replace("\r\n", "\n").Contains("\nGO\n"), "GO inside quoted text is not a batch separator");
    var comments = SqlUtilityScriptBatches.Parse("/* outer\n/* inner */\nGO\n*/\nSELECT 1;\nGO\nSELECT 2;");
    Check(comments.Length == 2, "nested comments preserve embedded GO");
    foreach (var invalid in new[] { "GO 2\nSELECT 1", ":r file.sql\nSELECT 1", "!! echo hi", "SELECT 'unclosed", "/* unclosed" })
    {
        var rejected = false;
        try { SqlUtilityScriptBatches.Parse(invalid); } catch (ArgumentException) { rejected = true; }
        Check(rejected, "SQL script unsupported directive or malformed lexical state rejected");
    }
}
{
    const string header = "SSL Certificate bindings:\n-------------------------\n";
    const string hash = "312bbb70898b5ae10753998c67bceeeb97d49f79";
    string Entry(string key, string endpoint, string owner) =>
        $"{key} : {endpoint}\nCertificate Hash : {hash}\nApplication ID : {{{owner}}}\nCertificate Store Name : MY\nVerify Client Certificate Revocation : Enabled\n";
    var owner = IisHttpSslInventory.IisApplicationId.ToString();
    var external = Guid.Empty.ToString();
    var normal = header + Entry("IP:port", "0.0.0.0:443", owner) + Entry("Hostname:port", "demo.example:8443", external);
    var parsed = IisHttpSslInventory.Parse(normal);
    Check(parsed.Entries.Length == 2 && parsed.Entries[0].IisOwned && !parsed.Entries[1].IisOwned, "HTTP.sys mappings distinguish IIS application identity");
    Check(parsed.Entries[1].Port == 8443 && parsed.Entries[0].Thumbprint == hash.ToUpperInvariant(), "HTTP.sys endpoint and certificate identity parsed");
    Check(IisHttpSslInventory.Parse(header).Entries.Length == 0, "recognized empty SSL inventory");
    foreach (var invalid in new[] { "unknown output", header + "Central Certificate Store : 443",
        header + Entry("IP:port", "0.0.0.0:443", owner) + Entry("IP:port", "0.0.0.0:443", owner),
        header + Entry("IP:port", "0.0.0.0:443", "not-a-guid"), header + "IP:port : 0.0.0.0:443\n" })
    {
        var rejected = false;
        try { IisHttpSslInventory.Parse(invalid); } catch (IOException) { rejected = true; }
        Check(rejected, "SSL unknown, incomplete, duplicate, or CCS layout fails closed");
    }
}
{
    // Pure in-memory archive fixtures: never touch SQL, IIS or user files.
    var payload = System.Text.Encoding.UTF8.GetBytes("synthetic backup media");
    var manifest = new SqlUtilityBackupArchive.Manifest(1, "Sample", "LocalInstance", Guid.NewGuid(), payload.Length,
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)), DateTimeOffset.UtcNow);
    using var media = new MemoryStream(payload);
    using var archive = new MemoryStream();
    await SqlUtilityBackupArchive.WriteAsync(media, archive, manifest, default);
    archive.Position = 0;
    Check(await SqlUtilityBackupArchive.InspectAsync(archive, default) == manifest, "ZIP bounded manifest inspection round trips");
    archive.Position = 0;
    using var extracted = new MemoryStream();
    Check(await SqlUtilityBackupArchive.ReadAsync(archive, extracted, default) == manifest &&
        extracted.ToArray().SequenceEqual(payload), "ZIP verification and literal extraction preserve media bytes");

    MemoryStream Fixture(SqlUtilityBackupArchive.Manifest meta, string mediaName = "database.bak", bool extra = false, bool link = false)
    {
        var stream = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            var data = zip.CreateEntry(mediaName);
            if (link) data.ExternalAttributes = unchecked((int)0xA0000000);
            using (var output = data.Open()) output.Write(payload);
            using (var metadata = zip.CreateEntry("manifest.json").Open())
                System.Text.Json.JsonSerializer.Serialize(metadata, meta);
            if (extra) zip.CreateEntry("extra.txt");
        }
        stream.Position = 0;
        return stream;
    }
    foreach (var invalid in new[] {
        Fixture(manifest with { Sha256 = new string('0', 64) }),
        Fixture(manifest with { Length = payload.Length + 1 }),
        Fixture(manifest with { Length = SqlUtilityBackupArchive.MaxMediaBytes + 1 }),
        Fixture(manifest, "../database.bak"), Fixture(manifest, extra: true), Fixture(manifest, link: true)
    })
    {
        using (invalid)
        {
            var rejected = false;
            try { await SqlUtilityBackupArchive.ReadAsync(invalid, null, default); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected, "SQL ZIP rejects wrong hash/size, unsafe entries or links");
        }
    }
}
{
    // Pure restore layout fixtures. No SQL or filesystem access.
    var family = Guid.NewGuid();
    SqlUtilityRestoreLayout.MediaFile[] media = [new(1, "Data", "D", 2048), new(2, "Log", "L", 1024)];
    SqlUtilityRestoreLayout.CurrentFile[] current = [new(2, "Log", "LOG", @"D:\SQL\current.ldf", 1024), new(1, "Data", "ROWS", @"D:\SQL\current.mdf", 1024)];
    var plan = SqlUtilityRestoreLayout.Match("Database", family, "Database", family, media, current);
    Check(plan[0].Path == current[1].Path && plan[1].Path == current[0].Path, "existing restore maps exact file identities, not original media paths");
    async Task Reject(string name, Guid sourceFamily, SqlUtilityRestoreLayout.MediaFile[] source, SqlUtilityRestoreLayout.CurrentFile[] dest, string reason)
    {
        await Fails(() => { SqlUtilityRestoreLayout.Match("Database", family, name, sourceFamily, source, dest); return Task.CompletedTask; }, reason);
    }
    await Reject("OtherDatabase", family, media, current, "existing restore rejects another database name");
    await Reject("Database", Guid.NewGuid(), media, current, "existing restore rejects another database family");
    await Reject("Database", family, [media[0]], current, "existing restore rejects missing log file");
    await Reject("Database", family, [media[0], media[1] with { Logical = "OtherLog" }], current, "existing restore rejects changed logical file identity");
    await Reject("Database", family, [media[0], media[1] with { Kind = "D" }], current, "existing restore rejects changed file type");
    await Reject("Database", family, media, [current[0], current[1] with { Path = current[0].Path }], "existing restore rejects duplicate physical paths");
}
{
    Check(SqlUtilitySecurityPolicy.Roles("Connect only").Length == 0, "connect-only grants no database roles");
    Check(SqlUtilitySecurityPolicy.Roles("Reader + Writer").SequenceEqual(new[] { "db_datareader", "db_datawriter" }), "reader/writer preset exact");
    Check(SqlUtilitySecurityPolicy.ApplyRole(["db_datareader"], "db_datawriter", true).SequenceEqual(new[] { "db_datareader", "db_datawriter" }), "grant changes only selected role");
    Check(SqlUtilitySecurityPolicy.ApplyRole(["db_owner", "db_datareader"], "db_datareader", false).SequenceEqual(new[] { "db_owner" }), "revoke preserves unrelated membership");
    foreach (var role in new[] { "db_owner", "sysadmin", "db_ddladmin", "db_datareader]; DROP USER x;--" })
        await Fails(() => { SqlUtilitySecurityPolicy.RequireRole(role); return Task.CompletedTask; }, "admin or arbitrary role rejected: " + role);
    foreach (var name in new[] { "sa", "dbo", "guest", "public", "db_owner", "a]b", "##internal##", "" })
        await Fails(() => { SqlUtilitySecurityPolicy.RequireNewPrincipalName(name); return Task.CompletedTask; }, "reserved/unsafe principal rejected: " + name);
    SqlUtilitySecurityPolicy.RequireNewPrincipalName("NSP_AppUser");
    Check(SqlUtilitySecurityPolicy.IsOrdinarySqlLogin(10, "AppUser", "11223344", "SQL_LOGIN", false, ""), "ordinary SQL login qualifies");
    Check(!SqlUtilitySecurityPolicy.IsOrdinarySqlLogin(1, "sa", "01", "SQL_LOGIN", false, ""), "built-in sa separate");
    Check(!SqlUtilitySecurityPolicy.IsOrdinarySqlLogin(10, "AppUser", "11223344", "SQL_LOGIN", false, "sysadmin"), "server-role login excluded");
    Check(!SqlUtilitySecurityPolicy.IsOrdinarySqlLogin(10, "AppUser", "11223344", "WINDOWS_LOGIN", false, ""), "Windows password excluded");
}
{
    var preview = new LogUtilityPreview();
    preview.Append("INFO first\r\n[ERR");
    var partial = preview.Snapshot();
    Check(partial.Length == 2 && !partial[1].Complete, "log preview retains one bounded incomplete line");
    Check(!preview.ToggleBookmark(partial[1].Id), "incomplete log fragment is not bookmarkable");
    preview.Append("OR] failed\r\nWarning: retry\nBuild successful\n");
    var lines = preview.Snapshot();
    Check(lines.Length == 4 && lines[1].Complete && lines[1].Id == partial[1].Id &&
        lines[1].Level == "Error", "split lines retain stable preview identities");
    Check(preview.ToggleBookmark(lines[1].Id) && preview.Filter("Bookmarks", "", false).Length == 1,
        "log bookmark remains after filtering");
    Check(preview.Filter("Warnings", "", false).Length == 1 && preview.Filter("Success", "build", true).Length == 1,
        "log severity and text filters work");
    preview.Append(new string('x', 30_000) + "\n");
    Check(preview.Snapshot()[^1].Text.Contains("line preview truncated", StringComparison.Ordinal), "oversized preview line is bounded");
    preview.Append(string.Concat(Enumerable.Repeat("extra line\n", LogUtilityPreview.MaximumLines + 1)));
    Check(preview.Snapshot().Length <= LogUtilityPreview.MaximumLines && preview.BookmarkCount == 0 && preview.OlderLinesHidden,
        "preview pruning also removes expired bookmarks");
    preview.Reset(olderBytesHidden: true);
    preview.Append("old suffix"); preview.Append(" continued\nfresh complete\n");
    Check(preview.Snapshot().Single().Text == "fresh complete" && preview.OlderLinesHidden,
        "initial partial log tail is not misrepresented as a complete line");
}
{
    const string xml = "<appcmd><SITE SITE.NAME=\"site\" SITE.ID=\"42\" state=\"Stopped\" bindings=\"http/*:8080:\" /></appcmd>";
    var calls = new List<string>();
    var observed = await Fake(command => command switch
    {
        "list site /xml" => State(xml),
        "list app /apppool.name:\"pool\" /text:app.name" => State("site/"),
        "list apppool /name:\"pool\" /text:state" => State("Stopped"),
        _ => throw new InvalidOperationException(command)
    }, calls).ObserveExclusiveAsync("site", "pool", default);
    Check(observed.SiteId == 42 && observed.Site == "Stopped" && observed.Pool == "Stopped" &&
        observed.Bindings == "http/*:8080:" && calls.Count == 3, "portable grouped IIS observation");
    await Fails(() => Fake(_ => State(xml.Replace("SITE.ID=\"42\"", "SITE.ID=\"0\"")), new())
        .ObserveExclusiveAsync("site", "pool", default), "portable grouped observation refuses invalid ID");
    var payload = new string('A', 18000);
    var commandArgs = "-NoProfile -EncodedCommand " + payload;
    var display = CommandArgumentEvidence.ForDiagnostics("powershell.exe", commandArgs);
    Check(display.Length < 240 && !display.Contains(payload) && display.Contains("sha256=") &&
        display.Contains("chars=18000") && display.Contains("-NoProfile"), "encoded script is summarized, not logged");
    Check(display == CommandArgumentEvidence.ForDiagnostics("powershell.exe", commandArgs), "same payload has same evidence");
    Check(display != CommandArgumentEvidence.ForDiagnostics("powershell.exe", commandArgs + "B"), "different payload changes evidence");
    Check(CommandArgumentEvidence.ForDiagnostics("pwsh.exe", "-enc:\"synthetic-private-data\"").Contains("sha256=") &&
        !CommandArgumentEvidence.ForDiagnostics("pwsh.exe", "-enc:\"synthetic-private-data\"").Contains("synthetic-private-data"),
        "quoted abbreviated encoded command is hidden");
    Check(CommandArgumentEvidence.ForDiagnostics("dotnet.exe", "publish project -c Release") == "publish project -c Release",
        "ordinary SDK command evidence unchanged");
}
{
    // One fresh grouped read proves ID, stable states and exclusive root.
    const string siteXml = "<appcmd><SITE SITE.NAME=\"site\" SITE.ID=\"42\" state=\"Stopped\" bindings=\"http/*:8080:\" /></appcmd>";
    var calls = new List<string>();
    string currentXml = siteXml, currentPool = "Stopped", currentRoot = "site/";
    var grouped = Fake(command => command switch
    {
        "list site /xml" => State(currentXml),
        "list app /apppool.name:\"pool\" /text:app.name" => State(currentRoot),
        "list apppool /name:\"pool\" /text:state" => State(currentPool),
        _ => throw new InvalidOperationException(command)
    }, calls);
    var first = await grouped.ObserveExclusiveAsync("site", "pool", default, 42, "Stopped");
    Check(first.SiteId == 42 && first.Site == "Stopped" && first.Pool == "Stopped" &&
        first.Bindings == "http/*:8080:" && calls.Count == 3, "PERF-02 owned stopped observation uses three fresh reads");
    await grouped.ObserveExclusiveAsync("site", "pool", default, 42, "Stopped");
    Check(calls.Count == 6, "PERF-02 consecutive boundaries never reuse live IIS state");
    currentXml = siteXml.Replace("SITE.ID=\"42\"", "SITE.ID=\"43\"");
    var before = calls.Count;
    await Fails(() => grouped.ObserveExclusiveAsync("site", "pool", default, 42, "Stopped"),
        "PERF-02 changed site ID rejected even after earlier success", "IIS_SITE_ID_MISMATCH");
    Check(calls.Count == before + 1, "PERF-02 site ID mismatch cannot authorize pool reads or writes");
    currentXml = siteXml.Replace("state=\"Stopped\"", "state=\"Started\"");
    before = calls.Count;
    await Fails(() => grouped.ObserveExclusiveAsync("site", "pool", default, 42, "Stopped"),
        "PERF-02 unexpectedly started site blocks stopped boundary", "IIS_REQUIRED_STATE_MISMATCH");
    Check(calls.Count == before + 1, "PERF-02 wrong site state fails before pool query");
    currentXml = siteXml;
    currentRoot = "site/\nother/";
    before = calls.Count;
    await Fails(() => grouped.ObserveExclusiveAsync("site", "pool", default, 42, "Stopped"),
        "PERF-02 shared pool is not an exclusive root", "IIS_SHARED_APPPOOL_SAFETY_BLOCK");
    Check(calls.Count == before + 2, "PERF-02 shared pool blocks before pool state query");
    currentRoot = "site/";
    currentPool = "Started";
    before = calls.Count;
    await Fails(() => grouped.ObserveExclusiveAsync("site", "pool", default, 42, "Stopped"),
        "PERF-02 running pool blocks stopped boundary", "IIS_REQUIRED_STATE_MISMATCH");
    Check(calls.Count == before + 3, "PERF-02 both states independently required");
    currentXml = "[... earlier process output omitted\n" + siteXml;
    await Fails(() => grouped.ObserveExclusiveAsync("site", "pool", default, 42, "Stopped"),
        "PERF-02 truncated fresh evidence never reuses prior success", "IIS_INVENTORY_INCOMPLETE");
    currentXml = siteXml.Replace("state=\"Stopped\"", "state=\"Started\"");
    before = calls.Count;
    await grouped.ObserveExclusiveAsync("site", "pool", default, 42, "Started");
    Check(calls.Count == before + 3 && calls.All(x => x.StartsWith("list ")),
        "PERF-02 post-START fresh observation remains read-only");
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    before = calls.Count;
    try
    {
        await grouped.ObserveExclusiveAsync("site", "pool", cancelled.Token, 42, "Started");
        throw new Exception("Expected cancellation.");
    }
    catch (OperationCanceledException) { Check(calls.Count == before, "PERF-02 cancelled observation runs no command"); }
}
{
    // Same-boundary site XML consumer shares the read, not a cached snapshot.
    const string firstXml = "<appcmd><SITE SITE.NAME=\"site\" SITE.ID=\"42\" state=\"Stopped\" bindings=\"http/*:8080:\" /></appcmd>";
    string currentXml = firstXml;
    var calls = new List<string>();
    var inspected = new List<string>();
    var combined = Fake(command => command switch
    {
        "list site /xml" => State(currentXml),
        "list app /apppool.name:\"pool\" /text:app.name" => State("site/"),
        "list apppool /name:\"pool\" /text:state" => State("Stopped"),
        _ => throw new InvalidOperationException(command)
    }, calls);
    Task Inspect(string xml, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        inspected.Add(xml);
        if (xml.Contains("other", StringComparison.Ordinal)) throw new IOException("Synthetic port conflict");
        return Task.CompletedTask;
    }
    var first = await combined.ObserveExclusiveAsync("site", "pool", default, 42, "Stopped", Inspect);
    Check(first.SiteId == 42 && inspected.SequenceEqual(new[] { firstXml }) && calls.Count == 3,
        "PERF-11 fresh shared inventory with independent root and pool checks");
    currentXml = firstXml.Replace("8080", "8081");
    await combined.ObserveExclusiveAsync("site", "pool", default, 42, "Stopped", Inspect);
    Check(calls.Count == 6 && inspected.Count == 2 && inspected[1] == currentXml,
        "PERF-11 changed bindings are freshly observed on every boundary");
    currentXml = firstXml.Replace("</appcmd>", "<SITE SITE.NAME=\"other\" SITE.ID=\"43\" state=\"Started\" bindings=\"http/*:8080:\" /></appcmd>");
    var before = calls.Count;
    await Fails(() => combined.ObserveExclusiveAsync("site", "pool", default, 42, "Stopped", Inspect),
        "PERF-11 full inventory consumer can block other-site conflict", "Synthetic port conflict");
    Check(calls.Count == before + 1 && inspected[^1] == currentXml, "PERF-11 conflict never authorizes downstream queries");
    currentXml = "[... earlier process output omitted\n" + firstXml;
    before = inspected.Count;
    await Fails(() => combined.ObserveExclusiveAsync("site", "pool", default, 42, "Stopped", Inspect),
        "PERF-11 truncated inventory fails before consumer", "IIS_INVENTORY_INCOMPLETE");
    Check(inspected.Count == before, "PERF-11 rejected XML is not consumed");
    currentXml = firstXml;
    using var cancellation = new CancellationTokenSource();
    before = calls.Count;
    try
    {
        await combined.ObserveExclusiveAsync("site", "pool", cancellation.Token, 42, "Stopped",
            (_, _) => { cancellation.Cancel(); return Task.CompletedTask; });
        throw new Exception("Expected cancellation.");
    }
    catch (OperationCanceledException) { Check(calls.Count == before + 1, "PERF-11 cancellation at consumer stops pool queries"); }
}
passed += await UrlReservationInventoryTests.RunAsync();
passed += InitialIisCommandEvidenceTests.Run();
passed += await InitialIisFeatureEvidenceTests.RunAsync();
passed += InitialStagingPlanEvidenceTests.Run();
passed += MinimalPlanningPathsTests.Run();
passed += CapacitySingleWalkTests.Run();
passed += MinimalStagingSnapshotTests.Run();
passed += StagingInventoryDriftTests.Run();
passed += SourceMetadataSnapshotTests.Run();
passed += PublishObservationTests.Run();
passed += PortalRecoveryIsolationTests.Run();
Console.WriteLine($"{passed} checks passed; no IIS or production files accessed.");

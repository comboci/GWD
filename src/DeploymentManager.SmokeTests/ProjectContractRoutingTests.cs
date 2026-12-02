using System.Reflection;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class ProjectContractRoutingTests
{
    internal static void Run(string root)
    {
        var assembly = typeof(PortfolioDeployment).Assembly;
        var detect = assembly.GetType("GenericWeb.DeploymentManager.Services.ProjectDeploymentRouter")!
            .GetMethod("Detect", BindingFlags.Static | BindingFlags.NonPublic)!;
        object? Detect(string path) => detect.Invoke(null, new object?[] { path, CancellationToken.None });
        object? Property(object? route, string name) => route?.GetType().GetProperty(name)!.GetValue(route);
        void Check(bool ok, string detail)
        {
            if (!ok) throw new InvalidOperationException(detail);
            Console.WriteLine("PASS: " + detail);
        }
        void Write(string folder, string relative, string value)
        {
            var file = Path.Combine(folder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, value);
        }
        var ordinary = Path.Combine(root, "NSP-Portfolio-Builder-name-only");
        Write(ordinary, "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
        Check(Detect(ordinary) is null, "Folder name alone never selects the specialized adapter");
        Directory.CreateDirectory(Path.Combine(ordinary,"gwd-deployment.json"));
        Check(Property(Detect(ordinary),"Blocked") is true,"Malformed descriptor directory cannot bypass the adapter registry");
        Directory.Delete(Path.Combine(ordinary,"gwd-deployment.json"));
        var source = Path.Combine(root, "renamed-arbitrary-repository");
        const string project = "server/anything.csproj";
        Write(source, project, """
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings><AspNetCoreHostingModel>InProcess</AspNetCoreHostingModel><AssemblyName>NSP.Portfolio.Server</AssemblyName><Version>0.4.3</Version></PropertyGroup>
  <ItemGroup><PackageReference Include="Microsoft.Data.SqlClient" Version="6.1.8" /></ItemGroup>
  <ItemGroup>
    <EmbeddedResource Include="Editor/workspace-client.js" LogicalName="NSP.Portfolio.Server.workspace-client.js" />
    <EmbeddedResource Include="Editor/sha256-http.js" LogicalName="NSP.Portfolio.Server.sha256-http.js" />
    <EmbeddedResource Include="Editor/storage-bridge.js" LogicalName="NSP.Portfolio.Server.storage-bridge.js" />
    <EmbeddedResource Include="Editor/repository-bridge.js" LogicalName="NSP.Portfolio.Server.repository-bridge.js" />
    <Content Include="../index.html" Link="EditorSource/index.html" TargetPath="EditorSource/index.html" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
    <Content Include="../Portfolio Instruction/feature.js" Link="EditorSource/Portfolio Instruction/feature.js" TargetPath="EditorSource/Portfolio Instruction/feature.js" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
    <Content Include="../Portfolio Instruction/feature.json" Link="EditorSource/Portfolio Instruction/feature.json" TargetPath="EditorSource/Portfolio Instruction/feature.json" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
    <Content Include="../Portfolio Instruction/SECTIONS_STRUCTURE.json" Link="EditorSource/Portfolio Instruction/SECTIONS_STRUCTURE.json" TargetPath="EditorSource/Portfolio Instruction/SECTIONS_STRUCTURE.json" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
  </ItemGroup>
</Project>
""");
        foreach (var input in new[] { "index.html", "Portfolio Instruction/feature.js", "Portfolio Instruction/feature.json", "Portfolio Instruction/SECTIONS_STRUCTURE.json",
            "server/Editor/workspace-client.js", "server/Editor/sha256-http.js", "server/Editor/storage-bridge.js", "server/Editor/repository-bridge.js", "server/Program.cs" })
            Write(source, input, "synthetic detection fixture, not executable Portfolio source");
        Write(source, "server/PortfolioRelease.cs", """
// nsp-portfolio-release.json
// GetProperty("contract").GetInt32()!=2
// GetProperty("sqlSchema").GetInt32()!=3
// GetProperty("browserVersion").GetInt32()!=348
// ReadString("protocol")!="http"
""");
        var embedded = Path.Combine(root, "contract-embedded");
        PortfolioDeployment.WriteEmbeddedScripts(embedded);
        foreach (var name in new[] { "001_baseline.sql", "002_workspace_receipts.sql", "003_page_assets.sql" })
            Write(source, "server/Sql/" + name, File.ReadAllText(Path.Combine(embedded, "Sql", name)));
        var before = Directory.GetFiles(source, "*", SearchOption.AllDirectories).OrderBy(x => x).Select(x => (x, WorkspaceSynchronizer.Hash(x))).ToArray();
        var route = Detect(source);
        Check(Property(route,"AdapterId") as string == "portfolio-http-schema3" && Property(route,"Blocked") is false && Property(route,"Version") as string == "0.4.3", "Renamed root and project filename detected from manifest and structure");
        var router = assembly.GetType("GenericWeb.DeploymentManager.Services.ProjectDeploymentRouter")!;
        var defaults = router.GetMethod("ApplySourceDefaults", BindingFlags.Static | BindingFlags.NonPublic)!;
        var detectedProfile = new DeploymentProfile();
        defaults.Invoke(null, new object?[] { route, detectedProfile, source });
        Check(detectedProfile.DatabaseProvider == "SqlServer" && detectedProfile.ConnectionStringName == "Portfolio" &&
            detectedProfile.HttpPort == 5088 && detectedProfile.TargetFrameworkMajor == 10 && !detectedProfile.RequiresNode,
            "Common source contract applies detected SQL, framework, port and dependency requirements");
        Check(assembly.GetType("GenericWeb.DeploymentManager.PortfolioDeploymentForm") is null,
            "No dedicated Portfolio deployment Form remains");
        Check(router.GetMethod("CreateWorkflow",BindingFlags.Static|BindingFlags.NonPublic) is null,
            "Adapter registry no longer exposes a modal workflow factory");
        var describe=router.GetMethod("DescribeFields",BindingFlags.Static|BindingFlags.NonPublic)!;
        var listOps=router.GetMethod("Operations",BindingFlags.Static|BindingFlags.NonPublic)!;
        string[] Labels(int stage)=>((System.Collections.IEnumerable)describe.Invoke(null,new object?[]{route,detectedProfile,stage})!)
            .Cast<object>().Select(x=>(string)Property(x,"Label")!).ToArray();
        Check(Labels(5).Contains("Database provider")&&Labels(3).Contains("Manager groups (; separated)")&&
            Labels(6).Contains("Backup root")&&Labels(7).Contains("Verified publish folder"),
            "Contract fields are allocated to existing standard stages");
        var allOps=((System.Collections.IEnumerable)listOps.Invoke(null,new object?[]{route,detectedProfile})!).Cast<object>().ToArray();
        Check(allOps.Select(x=>(string)Property(x,"Name")!).SequenceEqual(PortfolioDeployment.Operations),
            "All ten prior SQL-capable operations retained in common Review");
        Check(allOps.All(x=>Property(x,"CanApply") is false),"Fast Local Test cannot Apply a deployment operation");
        var snapshot = router.GetMethod("CapturePackagePreparation", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, new object?[] { route, detectedProfile });
        var originalHosting = detectedProfile.HostingRoot;
        detectedProfile.HostingRoot = "changed";
        Check(Property(snapshot,"HostingRoot") as string == originalHosting &&
            Property(snapshot,"DatabaseProvider") as string == "SqlServer",
            "Package preparation captures an immutable profile snapshot");
        Check(before.SequenceEqual(Directory.GetFiles(source,"*",SearchOption.AllDirectories).OrderBy(x=>x).Select(x=>(x,WorkspaceSynchronizer.Hash(x)))), "Detection is read-only");
        Check(Property(Detect(Path.Combine(source,"server")),"Blocked") is true, "Selecting server subfolder cannot bypass adapter");
        var renamedProfile = new DeploymentProfile { SourceFolder = source, ApplicationName = "UnrelatedName", SiteName = "UnrelatedSite", DatabaseName = "UnrelatedDb" };
        bool blocked = false;
        try { PortfolioDeployment.RequireGenericTarget(renamedProfile); } catch (InvalidOperationException) { blocked = true; }
        Check(blocked, "Renamed profile cannot enter generic engine for a recognized contract");
        Write(source, "server/Sql/003_page_assets.sql", "altered migration");
        Check(Property(Detect(source),"Blocked") is true, "Changed SQL migration rejects the source contract");
        Write(source, "server/Sql/003_page_assets.sql", File.ReadAllText(Path.Combine(embedded,"Sql","003_page_assets.sql")));
        Write(source, "gwd-deployment.json", "{\"schemaVersion\":1,\"adapter\":\"unknown-adapter\"}");
        Check(Property(Detect(source),"Blocked") is true, "Unsupported declared adapter cannot fall through");
        Write(source, "gwd-deployment.json", "{\"schemaVersion\":1,\"adapter\":\"portfolio-http-schema3\"}");
        Check(Property(Detect(source),"Blocked") is false, "Explicit matching descriptor plus validated structure accepted");
        var dualProject=File.ReadAllText(Path.Combine(source,project))
            .Replace("<PackageReference Include=\"Microsoft.Data.SqlClient\" Version=\"6.1.8\" />","<PackageReference Include=\"Microsoft.Data.SqlClient\" Version=\"6.1.8\" /><PackageReference Include=\"Microsoft.Data.Sqlite\" Version=\"10.0.15\" />")
            .Replace("<Content Include=\"../index.html\"","<EmbeddedResource Include=\"Sqlite/schema3.sql\" LogicalName=\"NSP.Portfolio.Server.sqlite-schema3.sql\" /><Content Include=\"Editor/portfolio-editor.html.in\"");
        Write(source,project,dualProject);
        Write(source,"index.html","<!doctype html><title>Server Only</title>");
        Write(source,"server/Editor/portfolio-editor.html.in","<!doctype html><title>SERVER_TRANSPORT_REQUIRED</title>");
        Write(source,"server/Sqlite/schema3.sql","PRAGMA user_version=3;");
        Write(source,"server/PortfolioDatabase.cs","// InitializeSqliteAsync");
        Write(source,"server/Program.cs","// --initialize-sqlite");
        var dual=Detect(source);
        Check(Property(dual,"Blocked") is false && Property(dual,"SupportsSQLite") is true,"Dual-provider server-only source selects SQLite-capable adapter");
        var dualProfile = new DeploymentProfile();
        defaults.Invoke(null, new object?[] { dual, dualProfile, source });
        Check(dualProfile.DatabaseProvider == "SQLite" && dualProfile.DatabaseMode == DatabaseContract.Local,
            "Common source contract recognizes SQLite support");
        dualProfile.DatabaseProvider = "SqlServer";
        defaults.Invoke(null, new object?[] { dual, dualProfile, source });
        Check(dualProfile.DatabaseProvider == "SqlServer" && dualProfile.DatabaseMode == DatabaseContract.SqlServer,
            "Explicit SQL selection survives source recheck");
        var sqliteOps=((System.Collections.IEnumerable)listOps.Invoke(null,new object?[]{dual,new DeploymentProfile{DatabaseProvider="SQLite"}})!)
            .Cast<object>().Select(x=>(string)Property(x,"Name")!).ToArray();
        Check(sqliteOps.SequenceEqual(PortfolioDeployment.Operations.Where(x=>x!="InitializeSql"))&&
            sqliteOps.Contains("Backup")&&sqliteOps.Contains("RestoreDrill"),
            "SQLite retains native backup/restore and all release operations; only SQL provisioning is excluded");
        var blockedDefaults = false;
        try { defaults.Invoke(null, new object?[] { Detect(Path.Combine(source,"server")), dualProfile, source }); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { blockedDefaults = true; }
        Check(blockedDefaults, "Invalid source contract cannot apply profile defaults");
        Write(source,project,dualProject.Replace("Microsoft.Data.Sqlite","Unknown.Database"));
        Check(Property(Detect(source),"Blocked") is true,"Unexpected additional provider still rejected");
        Write(source,project,dualProject);
        Write(source,"index.html","<script>legacy()</script>");
        Check(Property(Detect(source),"Blocked") is true,"Executable root rejected for dual provider contract");
        Write(source,"index.html","<!doctype html><title>Server Only</title>");
        bool sqliteSqlBlocked=false;
        try{PortfolioDeployment.ValidateRequest(new(){Operation="InitializeSql",DatabaseProvider="SQLite"});}catch(ArgumentException){sqliteSqlBlocked=true;}
        Check(sqliteSqlBlocked,"SQLite cannot execute SQL provisioning");
        File.Delete(Path.Combine(source,"index.html"));
        Check(Property(Detect(source),"Blocked") is false && Property(Detect(source),"SupportsSQLite") is true, "Server-only repository requires no root index.html");
        File.Delete(Path.Combine(source,"server","Editor","portfolio-editor.html.in"));
        Check(Property(Detect(source),"Blocked") is true, "Explicit descriptor alone cannot authorize an incomplete source");
        var badPackage = Path.Combine(root,"invalid-package");
        Write(badPackage,"nsp-portfolio-release.json","{\"protocol\":\"https\"}");
        Check(Property(Detect(badPackage),"Blocked") is true, "Malformed or non-HTTP package never routes generically");
        bool healthApplyBlocked=false;
        try { PortfolioDeployment.ValidateRequest(new(){Operation="Health",Apply=true}); } catch(ArgumentException) {healthApplyBlocked=true;}
        Check(healthApplyBlocked,"Health cannot be applied as a mutation");
        Console.WriteLine("PROJECT CONTRACT ROUTING TESTS COMPLETE (source fixture only; real publish/IIS/SQL NOT_RUN)");
    }
}
